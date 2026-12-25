using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using HB.Chat.Desktop;

namespace HB.Chat.Desktop.Tests;

/// <summary>"새 판 받고 다시 켜기": 임시 폴더의 진짜 git 저장소 둘(원격 노릇 · 이 PC)로 확인 · 받기 · 남은 일을 본다.</summary>
public sealed class RepoUpdateTests : IDisposable
{
    private const string Server = "src/HB.Orchestration.Agents/Run.cs", Modes = "src/HB.Orchestration.Mcp/modes.json",
        Page = "src/HB.Orchestration.Dashboard/Page.cs", App = "../HB_Chat/src/HB.Chat/App.cs";

    private readonly string _dir = Directory.CreateTempSubdirectory("hbchat-update-").FullName;
    private readonly string _remote, _mine, _publish;

    // 앱이 띄우는 git도 이 PC의 git 설정(줄바꿈 · 서명 · 훅)을 읽지 않게
    static RepoUpdateTests()
    {
        Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", "NUL");
    }

    public RepoUpdateTests()
    {
        (_remote, _mine) = (Path.Combine(_dir, "remote"), Path.Combine(_dir, "mine"));
        _publish = Path.Combine(_mine, "Orchestration", "Publish_Output"); // 설정이 없을 때 배치가 게시하는 곳
        Directory.CreateDirectory(_remote);
        Git(_remote, "init", "-q", "-b", "main");
        Commit("처음", (Server, "1\n"), (Modes, "{}\n"), ("project-files/a.md", "1\n"), (Page, "1\n"), (App, "1\n"));
        Git(_dir, "clone", "-q", "remote", "mine");
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal); // git 객체는 읽기 전용
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Check_CountsNewCommits_AndMergeMoves()
    {
        var update = Update();
        var before = Head(_mine);
        var none = await update.CheckAsync(before, default);
        Assert.Equal((null, before, 0, false, false), (none.Error, none.From, none.Commits, none.Publish, none.Stale));
        Assert.Null(none.Question(new RunningWork(1, 1), ["대시보드"]));

        for (var i = 1; i <= 9; i++) Commit($"커밋 {i}", (Server, $"새 {i}\n"));
        var found = await update.CheckAsync(before, default);
        Assert.Equal((null, before, 9), (found.Error, found.From, found.Commits));
        Assert.Equal(["커밋 9", "커밋 8", "커밋 7", "커밋 6", "커밋 5", "커밋 4", "커밋 3", "커밋 2"], found.Titles);
        Assert.Contains("외 1개", found.Question(new RunningWork(0, 0), []));
        Assert.Equal(before, Head(_mine)); // 보기만 했다

        Write(_mine, "project-files/a.md", "내가 고침\n"); // 겹치지 않는 변경은 그대로 남는다
        Assert.Null(await update.MergeAsync());
        Assert.Equal(Head(_remote), Head(_mine));
        Assert.Equal(("새 9\n", "내가 고침\n"), (Read(_mine, Server), Read(_mine, "project-files/a.md")));
    }

    [Fact]
    public async Task Merge_StopsOnMyFiles_AndChangesNothing()
    {
        Commit("서버 고침", (Server, "2\n"), ("새 파일.txt", "원격\n"));
        Write(_mine, Server, "내가 고침\n");
        Write(_mine, "새 파일.txt", "내 것\n"); // git에 없는 같은 이름
        var before = Head(_mine);
        var update = Update();
        Assert.Equal(1, (await update.CheckAsync(null, default)).Commits);

        var failed = await update.MergeAsync();
        Assert.Contains("고친 파일과 겹쳐서", failed);
        Assert.Contains("· Orchestration/HB_Orchestration/" + Server, failed);
        Assert.Contains("· Orchestration/HB_Orchestration/새 파일.txt", failed);
        Assert.Equal((before, "내가 고침\n", "내 것\n"), (Head(_mine), Read(_mine, Server), Read(_mine, "새 파일.txt")));

        // 이 설정이면 git이 고친 파일에 충돌 표시를 써 넣고도 성공이라고 한다
        File.Delete(At(_mine, "새 파일.txt"));
        Git(_mine, "config", "merge.autoStash", "true");
        Assert.Contains("· Orchestration/HB_Orchestration/" + Server, await update.MergeAsync());
        Assert.Equal((before, "내가 고침\n"), (Head(_mine), Read(_mine, Server)));
    }

    [Fact]
    public async Task Check_CatchesCodeThatWasPulledButNeverBuilt()
    {
        var update = Update();
        var built = Head(_mine);
        Commit("문서 · 모드만", ("project-files/a.md", "2\n"), (Modes, "{ }\n"));
        Assert.Null(await PullAsync());
        Assert.False((await update.CheckAsync(built, default)).Stale);

        foreach (var path in (string[])[App, Page])
        {
            built = Head(_mine);
            Commit("앱", (path, "2\n"));
            Assert.Null(await PullAsync()); // 받은 뒤 앱이 꺼졌거나 손으로 받았다
            var found = await update.CheckAsync(built, default);
            Assert.Equal((0, true, built), (found.Commits, found.Stale, found.From)); // 앞 앱의 커밋부터 알려야 할 일을 놓치지 않는다
            Assert.Contains("지금 켜진 앱이 받아 둔 코드보다 옛 판", found.Question(new RunningWork(0, 0), []));
            Assert.False((await update.CheckAsync(Head(_mine), default)).Stale);
        }
        var unknown = await update.CheckAsync(null, default); // 커밋이 적히지 않은 빌드
        Assert.Equal((true, Head(_mine)), (unknown.Stale, unknown.From));

        async Task<string?> PullAsync()
        {
            await update.CheckAsync(built, default);
            return await update.MergeAsync();
        }
    }

    [Fact]
    public async Task Check_TellsWhyItCannotGet()
    {
        // 이 PC에만 있는 커밋: 원격에 새것이 없으면 최신, 있으면 직접 합치라고 한다
        Write(_mine, "mine.txt", "1\n");
        Git(_mine, "add", "-A");
        Git(_mine, "commit", "-q", "-m", "내 커밋");
        Assert.Equal((null, 0), ((await Update().CheckAsync(null, default)).Error, (await Update().CheckAsync(null, default)).Commits));
        Commit("원격 커밋", (Server, "2\n"));
        Assert.Contains("이 PC에만 있는 커밋이 1개", (await Update().CheckAsync(null, default)).Error);

        Git(_mine, "checkout", "-q", "-b", "alone");
        Assert.Contains("따라가는 원격 브랜치가 없어서", (await Update().CheckAsync(null, default)).Error);

        Assert.Contains("git을 띄우지 못했어요", (await Update(git: Path.Combine(_dir, "no-git.exe")).CheckAsync(null, default)).Error);
    }

    [Fact]
    public async Task Check_SilentServer_StopsAtTheTimeLimit()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0); // 이어지기만 하고 답이 없다
        silent.Start();
        Git(_mine, "remote", "set-url", "origin", $"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}/x.git");
        var update = new RepoUpdate(Layout) { FetchTimeout = TimeSpan.FromSeconds(1) };
        Assert.Contains("시간 안에 끝나지 않았어요", (await update.CheckAsync(null, default)).Error);

        using var closing = new CancellationTokenSource(TimeSpan.FromMilliseconds(500)); // 앱을 끄면 기다리지 않는다
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Update().CheckAsync(null, closing.Token));
    }

    [Fact]
    public async Task Publish_OnlyWhenTheServerSourceMoved()
    {
        var update = Update();
        var first = Head(_mine);
        Assert.False((await update.CheckAsync(first, default)).Publish); // 게시한 적이 없는 PC

        Published(first);
        Commit("대시보드 · 모드만", (Page, "2\n"), (Modes, "{ }\n"));
        var found = await update.CheckAsync(first, default);
        Assert.Equal((1, false), (found.Commits, found.Publish));

        Commit("서버", (Server, "2\n"));
        found = await update.CheckAsync(first, default);
        Assert.Equal((2, true), (found.Commits, found.Publish));
        Assert.Contains("새로 publish해요", found.Question(new RunningWork(0, 0), []));

        // 받았지만 게시는 못 했다: 다음에 눌러도 잡힌다
        Assert.Null(await update.MergeAsync());
        found = await update.CheckAsync(Head(_mine), default);
        Assert.Equal((0, true, false), (found.Commits, found.Publish, found.Stale));
        Assert.Contains("서버가 지금 코드보다 옛 판", found.Question(new RunningWork(0, 0), []));

        Published(Head(_mine));
        Assert.False((await update.CheckAsync(first, default)).Publish);
        Published(new string('a', 40)); // 이 저장소에 없는 커밋
        Assert.True((await update.CheckAsync(first, default)).Publish);

        // 배치가 읽는 설정의 폴더를 본다 — 거기에 게시한 적이 없으면 할 것이 없다
        File.WriteAllText(At(_mine, "HB_Orchestration.config"), $"PUBLISH_DIR={Path.Combine(_dir, "elsewhere")}\r\n");
        Assert.False((await update.CheckAsync(first, default)).Publish);
    }

    [Fact]
    public async Task Result_ListsWhatIsLeftToDo()
    {
        var update = Update();
        var from = Head(_mine);
        Published(from);
        Commit("대시보드", (Page, "2\n"));
        Git(_mine, "pull", "-q", "--ff-only");
        var result = await update.ResultAsync(from, Head(_mine), [], false, default);
        Assert.False(result.NeedsAttention);
        Assert.Equal("새 판으로 바꿨어요 (커밋 1개).", result.Text);

        result = await update.ResultAsync(from, Head(_mine), ["채팅 서버", "대시보드"], true, default); // 앱만 새로 빌드됐다
        Assert.True(result.NeedsAttention);
        Assert.Equal(2, result.Todo.Count);
        Assert.StartsWith("채팅 서버 · 대시보드는 따로 켠 것이라", result.Todo[0]);
        Assert.StartsWith("화면을 빌드하지 못해서", result.Todo[1]);

        result = await update.ResultAsync(from, from, [], false, default); // 빌드가 실패해 전에 빌드한 앱으로 켜졌다
        Assert.True(result.NeedsAttention);
        Assert.Contains("빌드하지 못해서", result.Text);

        from = Head(_mine);
        Commit("셋 다", (Server, "2\n"), (Modes, "{ }\n"), ("project-files/a.md", "2\n"));
        Git(_mine, "pull", "-q", "--ff-only");
        result = await update.ResultAsync(from, Head(_mine), [], false, default);
        Assert.Equal(3, result.Todo.Count);
        Assert.EndsWith("HB_Orchestration.bat publish", result.Todo[0]);
        Assert.EndsWith("HB_Orchestration.bat modes", result.Todo[1]);
        Assert.Contains("Sync-ProjectFiles.ps1", result.Todo[2]);
    }

    [Fact]
    public void Question_TellsWhatStops()
    {
        var found = new UpdateCheck(null, "", 1, ["제목"], false, false);
        Assert.DoesNotContain("멈춰요", found.Question(new RunningWork(0, 0), []));
        Assert.Contains("지금 도는 턴 1개 · 백그라운드 작업 2개가 있어요. 앱을 끄면 멈춰요.", found.Question(new RunningWork(1, 2), []));
        Assert.Contains("확인하지 못했어요", found.Question(null, []));
        Assert.DoesNotContain("publish", found.Question(null, []));
        Assert.DoesNotContain("따로 켠", found.Question(null, []));
        Assert.Contains("채팅 서버는 따로 켠 것이라 새로 빌드하지 못해요", found.Question(null, ["채팅 서버"]));
    }

    [Fact]
    public void Grew_OnlyWhenThereIsMoreToStopThanWasAsked()
    {
        var asked = new RunningWork(1, 1);
        Assert.False(RunningWork.Grew(asked, asked));
        Assert.False(RunningWork.Grew(asked, new RunningWork(0, 1)));
        Assert.True(RunningWork.Grew(asked, new RunningWork(2, 0)));
        Assert.True(RunningWork.Grew(asked, new RunningWork(0, 2)));
        Assert.True(RunningWork.Grew(asked, null)); // 이제는 모른다
        Assert.False(RunningWork.Grew(null, null)); // 모르는 채로 하겠다고 했다 — 되풀이해 묻지 않는다
        Assert.False(RunningWork.Grew(null, new RunningWork(3, 0)));
    }

    [Fact]
    public void Batch_GetsPublishMark_AndOneUpdatedFrom()
    {
        var (old, now) = (new string('1', 40), new string('2', 40));
        var info = RebuildCommand.Create(@"C:\x\HB_Chat_Desktop.bat", ["--updated-from=" + old, "--chat-url=http://localhost:5299"], new DesktopSettings(), true, now);
        Assert.Equal("1", info.Environment["HB_PUBLISH"]);
        Assert.Contains("--updated-from=" + now, info.Arguments);
        Assert.DoesNotContain(old, info.Arguments);

        info = RebuildCommand.Create(@"C:\x\HB_Chat_Desktop.bat", ["--updated-from=" + old], new DesktopSettings());
        Assert.False(info.Environment.ContainsKey("HB_PUBLISH"));
        Assert.DoesNotContain("--updated-from", info.Arguments); // 새 판을 받지 않은 다시 켜기는 다시 알리지 않는다

        Assert.Equal(now, RebuildCommand.UpdatedFrom(["--rebuild", "--updated-from=" + now]));
        Assert.Null(RebuildCommand.UpdatedFrom(["--updated-from=--upload-pack=x"]));
        Assert.Null(RebuildCommand.UpdatedFrom([]));
    }

    [Fact]
    public void RealBatch_PublishesAfterTheBuilds_AndDropsTheMark()
    {
        var batch = RebuildCommand.Batch(RepoLayout.Find(AppContext.BaseDirectory));
        Assert.NotNull(batch);
        var text = File.ReadAllText(batch);
        int[] order =
        [
            text.IndexOf("set \"PUBLISH=%HB_PUBLISH%\"", StringComparison.Ordinal),
            text.IndexOf("set \"HB_PUBLISH=\"", StringComparison.Ordinal), // 다시 켠 앱이 물려받으면 다음 다시 빌드 때마다 게시한다
            text.IndexOf("dotnet build \"%DESK_PROJ%\"", StringComparison.Ordinal),
            text.IndexOf("if defined PUBLISH call", StringComparison.Ordinal),
            text.IndexOf("start \"\" \"%DESK_EXE%\" %*", StringComparison.Ordinal),
        ];
        Assert.DoesNotContain(-1, order);
        Assert.Equal(order.Order(), order);

        // 화면 빌드 실패를 켜지는 앱에 알린다. 앞 실패의 표시는 먼저 비운다. 서버가 먼저 — 서버 빌드가 실패했는데 새 화면만 남지 않게
        int[] screen =
        [
            text.IndexOf("set \"HB_SCREEN_FAILED=\"", StringComparison.Ordinal),
            text.IndexOf("dotnet build \"%~2\"", StringComparison.Ordinal),
            text.IndexOf("call \"%~4\"", StringComparison.Ordinal),
            text.IndexOf("set \"HB_SCREEN_FAILED=1\"", StringComparison.Ordinal),
        ];
        Assert.DoesNotContain(-1, screen);
        Assert.Equal(screen.Order(), screen);
    }

    private RepoLayout Layout => new("", "", Path.Combine(_mine, "Orchestration", "HB_Orchestration"), "");

    private RepoUpdate Update(string? git = null) => new(Layout, git);

    /// <summary>원격에 커밋 하나 (경로는 HB_Orchestration 폴더 기준).</summary>
    private void Commit(string title, params (string Path, string Text)[] files)
    {
        foreach (var (path, text) in files) Write(_remote, path, text);
        Git(_remote, "add", "-A");
        Git(_remote, "commit", "-q", "-m", title);
    }

    /// <summary>게시된 서버 흉내: 이 시험 dll의 제품 버전에서 커밋만 바꾼다.</summary>
    private void Published(string commit)
    {
        var source = typeof(RepoUpdateTests).Assembly.Location;
        var built = RepoUpdate.BuiltCommit(source);
        Assert.NotNull(built);
        var (bytes, from, to) = (File.ReadAllBytes(source), Encoding.Unicode.GetBytes(built), Encoding.Unicode.GetBytes(commit));
        for (var at = bytes.AsSpan().IndexOf(from); at >= 0; at = bytes.AsSpan().IndexOf(from)) to.CopyTo(bytes, at);
        Directory.CreateDirectory(_publish);
        File.WriteAllBytes(Path.Combine(_publish, "HB.Orchestration.Mcp.dll"), bytes);
        Assert.Equal(commit, RepoUpdate.BuiltCommit(Path.Combine(_publish, "HB.Orchestration.Mcp.dll")));
    }

    private static string At(string repo, string path) => Path.Combine(repo, "Orchestration", "HB_Orchestration", path);
    private static string Read(string repo, string path) => File.ReadAllText(At(repo, path));

    private static void Write(string repo, string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(repo, path))!);
        File.WriteAllText(At(repo, path), text);
    }

    private static string Head(string repo) => Git(repo, "rev-parse", "HEAD");

    private static string Git(string dir, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in (string[])["-c", "user.name=t", "-c", "user.email=t@example.com", .. args]) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error.Result);
        return output;
    }
}
