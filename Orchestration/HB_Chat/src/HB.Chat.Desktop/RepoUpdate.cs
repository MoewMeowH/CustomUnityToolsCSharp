using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace HB.Chat.Desktop;

/// <summary>
/// "새 판 받고 다시 켜기"의 git 쪽: 새 커밋이 있는지 보고, 받고, 다시 켜진 뒤 남은 일을 찾는다. git CLI를 인자 목록으로(셸 없이) 부른다.
/// 받기는 배치(<see cref="RebuildCommand"/>)를 띄우기 전에 앱이 한다 — 도는 배치 파일이 바뀌면 cmd가 새 파일의 중간 줄부터 이어 돌린다 (실측).
/// 받는 곳은 지금 브랜치가 따라가는 원격 브랜치이고, 앞으로 감기(--ff-only)만 한다 — 내 PC에서 고친 파일과 겹치면 git이 아무것도 바꾸지 않고 멈춘다.
/// </summary>
/// <param name="git">시험용 git 실행 파일.</param>
public sealed class RepoUpdate(RepoLayout layout, string? git = null)
{
    private const int MaxTitles = 8;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(15);

    /// <summary>원격을 기다리는 시간 (시험에서 줄인다).</summary>
    internal TimeSpan FetchTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 게시되는 서버의 소스 (HB_Orchestration 폴더 기준). 설정 둘은 게시가 덮지 않으므로 뺀다 — 그것만 바뀌면 게시할 것이 없다.
    /// </summary>
    private static readonly string[] ServerSource =
    [
        "src/HB.Orchestration.Mcp", "src/HB.Orchestration.Agents", "src/HB.Orchestration.Shared", "Directory.Build.props",
        ":(exclude)src/HB.Orchestration.Mcp/modes.json", ":(exclude)src/HB.Orchestration.Mcp/appsettings.json",
    ];

    /// <summary>배치가 빌드하는 앱 · 서버 둘의 소스 (HB_Orchestration 폴더 기준). 게시만 하는 MCP 서버 프로젝트는 뺀다.</summary>
    private static readonly string[] AppSource =
        ["../HB_Chat/src", "../HB_Chat/Directory.Build.props", "src", "Directory.Build.props", ":(exclude)src/HB.Orchestration.Mcp"];

    /// <summary>
    /// 새 판이 있는지 (원격을 읽는다). 볼 수 없으면 Error에 보여 줄 글.
    /// builtCommit은 지금 도는 앱을 빌드한 커밋 — 받아 두고 빌드가 끊겼거나 손으로 받았으면 새 커밋이 없어도 옛 판이다.
    /// </summary>
    public async Task<UpdateCheck> CheckAsync(string? builtCommit, CancellationToken ct)
    {
        var head = await RunAsync(["rev-parse", "--verify", "HEAD"], ReadTimeout, ct);
        if (!head.Ok) return UpdateCheck.Failed("저장소를 읽지 못했어요.\n\n" + head.Error);
        var upstream = await RunAsync(["rev-parse", "--abbrev-ref", "@{u}"], ReadTimeout, ct);
        if (!upstream.Ok) return UpdateCheck.Failed("지금 브랜치가 따라가는 원격 브랜치가 없어서 받을 수 없어요.\n\n" + upstream.Error);
        var fetch = await RunAsync(["fetch", "--quiet"], FetchTimeout, ct);
        if (!fetch.Ok) return UpdateCheck.Failed("새 판이 있는지 보지 못했어요. 인터넷 연결을 확인해 주세요.\n\n" + fetch.Error);
        var count = await RunAsync(["rev-list", "--left-right", "--count", "HEAD...@{u}"], ReadTimeout, ct);
        if (!count.Ok || count.Output.Split('\t') is not [var a, var b] || !int.TryParse(a, out var mine) || !int.TryParse(b, out var commits))
            return UpdateCheck.Failed("새 판이 몇 개인지 읽지 못했어요.\n\n" + count.Error);
        if (mine > 0 && commits > 0)
            return UpdateCheck.Failed($"이 PC에만 있는 커밋이 {mine}개 있어서 그대로 받을 수 없어요. 새 커밋 {commits}개와 직접 합쳐 주세요.");
        var titles = commits == 0 ? [] : (await RunAsync(["log", "--format=%s", $"--max-count={MaxTitles}", "HEAD..@{u}"], ReadTimeout, ct)).Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return new(null, builtCommit ?? head.Output, commits, titles, await PublishNeededAsync(commits > 0 ? "@{u}" : "HEAD", ct),
            Stale: await MovedAsync(builtCommit, "HEAD", AppSource, ct));
    }

    /// <summary>
    /// 받아 둔 새 판으로 옮긴다. 못 옮기면 보여 줄 글 (그때는 아무것도 바뀌지 않는다), 옮겼으면 null.
    /// 시간 제한 · 취소가 없다 — 파일을 바꾸는 중에 끊으면 반만 새 판이 된다. 앱을 꺼도 git은 끝까지 간다.
    /// --no-autostash: 사용자 git 설정(merge.autoStash)이 켜져 있으면 겹쳐도 멈추지 않고 고친 파일에 충돌 표시를 써 넣는다 (실측).
    /// </summary>
    public async Task<string?> MergeAsync()
    {
        var merge = await RunAsync(["merge", "--ff-only", "--no-autostash", "--quiet", "@{u}"], Timeout.InfiniteTimeSpan, CancellationToken.None);
        if (merge.Ok) return null;
        // git은 겹친 파일을 탭으로 들여 적는다
        var files = merge.Error.Split('\n').Where(l => l.StartsWith('\t')).Select(l => "· " + l.Trim()).ToList();
        return files.Count == 0 ? "새 판을 받지 못했어요.\n\n" + merge.Error
            : "이 PC에서 고친 파일과 겹쳐서 받지 않았어요. 바뀐 것은 없어요.\n\n" + string.Join('\n', files)
              + "\n\n파일을 되돌리거나 다른 곳으로 옮긴 뒤 다시 눌러 주세요.";
    }

    /// <summary>
    /// 다시 켜진 뒤 알릴 것. from은 앞 앱을 빌드한 커밋, builtCommit은 지금 도는 앱을 빌드한 커밋 —
    /// 지금 커밋과 다르면 빌드가 실패해 전에 빌드한 앱으로 켜진 것이다. attached · screenFailed: 새로 빌드하지 못한 서버 · 화면.
    /// </summary>
    public async Task<UpdateResult> ResultAsync(string from, string? builtCommit, IReadOnlyList<string> attached, bool screenFailed, CancellationToken ct)
    {
        var head = (await RunAsync(["rev-parse", "HEAD"], ReadTimeout, ct)).Output;
        int.TryParse((await RunAsync(["rev-list", "--count", from + "..HEAD"], ReadTimeout, ct)).Output, out var commits);
        var changed = (await RunAsync(["diff", "--name-only", "--relative", from, "HEAD", "--", "src/HB.Orchestration.Mcp/modes.json", "project-files"], ReadTimeout, ct))
            .Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var batch = Quote(Path.Combine(layout.OrchestrationDir, "HB_Orchestration.bat"));
        var todo = new List<string>();
        if (attached.Count > 0) todo.Add($"{string.Join(" · ", attached)}는 따로 켠 것이라 아직 옛 판이에요. 그쪽을 껐다 켜 주세요.");
        if (screenFailed) todo.Add("새 화면을 빌드하지 못해서 전에 빌드한 화면(없으면 옛 화면)을 써요. \"다시 빌드하고 켜기\"를 눌러 까닭을 볼 수 있어요.");
        if (await PublishNeededAsync("HEAD", ct))
            todo.Add($"오케스트레이션 서버가 아직 옛 판이에요.\n{batch} publish");
        if (changed.Any(f => f.EndsWith("/modes.json", StringComparison.Ordinal)))
            todo.Add($"모드 설정의 원본이 바뀌었어요. 이 PC에서 고친 모드가 있으면 먼저 비교해 보세요.\n{batch} modes");
        if (changed.Any(f => f.StartsWith("project-files/", StringComparison.Ordinal)))
            todo.Add("규칙 · 훅의 원본이 바뀌었어요. 다른 프로젝트와 비교하려면:\npowershell -ExecutionPolicy Bypass -File "
                + Quote(Path.Combine(layout.OrchestrationDir, "tools", "Sync-ProjectFiles.ps1")) + " -All");
        return new(commits, builtCommit == head, todo);
    }

    /// <summary>
    /// 게시된 MCP 서버가 target보다 옛 소스인지. 받은 것만 보지 않고 게시된 dll에 적힌 커밋과 비교한다 — 게시가 한 번 실패했거나 손으로 받았어도 잡힌다.
    /// 게시한 적이 없으면 false(아직 안 쓰는 PC), 적힌 커밋을 모르면 true. 폴더는 배치가 게시하는 곳 — desktop.json의 PublishDir(대시보드용)이 아니다.
    /// </summary>
    private async Task<bool> PublishNeededAsync(string target, CancellationToken ct)
    {
        var dll = Path.Combine(layout.PublishDir(), "HB.Orchestration.Mcp.dll");
        return File.Exists(dll) && await MovedAsync(BuiltCommit(dll), target, ServerSource, ct);
    }

    /// <summary>빌드한 커밋과 target 사이에 그 소스가 바뀌었는지. 커밋을 모르면 true.</summary>
    private async Task<bool> MovedAsync(string? built, string target, string[] source, CancellationToken ct) =>
        built is null || !(await RunAsync(["diff", "--quiet", built, target, "--", .. source], ReadTimeout, ct)).Ok;

    /// <summary>빌드한 파일에 .NET SDK가 적어 둔 커밋 (제품 버전 "1.0.0+커밋"). 없으면 null.</summary>
    public static string? BuiltCommit(string path) =>
        FileVersionInfo.GetVersionInfo(path).ProductVersion?.Split('+') is [_, var commit] && IsCommit(commit) ? commit : null;

    public static bool IsCommit(string text) => Regex.IsMatch(text, "^[0-9a-f]{40}$");

    private static string Quote(string path) => path.Contains(' ') ? $"\"{path}\"" : path;

    private sealed record Result(int Exit, string Output, string Error)
    {
        public bool Ok => Exit == 0;
    }

    /// <summary>git 한 번 (HB_Orchestration 폴더에서). ct가 취소되면 OperationCanceledException, 시간 넘김 · git 없음은 Exit -1.</summary>
    private async Task<Result> RunAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(git ?? "git")
        {
            WorkingDirectory = layout.OrchestrationDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in (string[])["-c", "core.quotepath=false", "-c", "advice.diverging=false", .. args]) psi.ArgumentList.Add(a);
        // 로그인 창 · 물음에 붙잡히지 않게, 답 없는 서버는 20초에 끊게 (실측)
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GCM_INTERACTIVE"] = "never";
        psi.Environment["GIT_HTTP_LOW_SPEED_LIMIT"] = "1";
        psi.Environment["GIT_HTTP_LOW_SPEED_TIME"] = "20";
        Process process;
        try { process = Process.Start(psi)!; }
        catch (Win32Exception ex) { return new(-1, "", "git을 띄우지 못했어요: " + ex.Message); }
        using (process)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(limit.Token);
                var error = process.StandardError.ReadToEndAsync(limit.Token);
                await process.WaitForExitAsync(limit.Token);
                return new(process.ExitCode, (await output).Trim(), (await error).TrimEnd());
            }
            catch (OperationCanceledException)
            {
                // AggregateException: 그 사이 스스로 끝나는 자식(git-remote-https)이 있으면 난다
                try { process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException) { }
                ct.ThrowIfCancellationRequested();
                return new(-1, "", "git이 시간 안에 끝나지 않았어요.");
            }
        }
    }
}

/// <summary>
/// 새 판 확인 결과. Error가 있으면 나머지는 비어 있다. From: 지금 도는 앱을 빌드한 커밋(모르면 받기 전 커밋), Titles: 새 커밋 제목 (새것부터, 몇 개만),
/// Stale: 지금 도는 앱이 받아 둔 코드보다 옛 판.
/// </summary>
public sealed record UpdateCheck(string? Error, string From, int Commits, IReadOnlyList<string> Titles, bool Publish, bool Stale)
{
    public static UpdateCheck Failed(string error) => new(error, "", 0, [], false, false);

    /// <summary>할지 물을 글. 할 것이 없으면 null. running: 끄면 멈출 일 (모르면 null), attached: 이 앱이 켜지 않아 새로 빌드하지 못하는 서버.</summary>
    public string? Question(RunningWork? running, IReadOnlyList<string> attached)
    {
        if (Commits == 0 && !Publish && !Stale) return null;
        var text = new StringBuilder();
        if (Commits > 0)
        {
            text.Append($"새 판이 있어요 (커밋 {Commits}개).\n\n");
            foreach (var title in Titles) text.Append("· ").Append(title).Append('\n');
            if (Commits > Titles.Count) text.Append($"외 {Commits - Titles.Count}개\n");
            text.Append("\n받아서 빌드한 뒤 앱을 다시 켜요.\n");
        }
        else text.Append($"새 판은 없지만, {(Stale ? "지금 켜진 앱이 받아 둔" : "오케스트레이션 서버가 지금")} 코드보다 옛 판이에요.\n\n앱을 끄고 다시 빌드한 뒤 켜요.\n");
        if (Publish) text.Append("오케스트레이션 서버도 새로 publish해요. 열려 있는 다른 Claude 세션은 /mcp에서 다시 이어야 해요.\n");
        if (attached.Count > 0) text.Append($"{string.Join(" · ", attached)}는 따로 켠 것이라 새로 빌드하지 못해요. 나중에 껐다 켜 주세요.\n");
        if (running is not { } work) text.Append("도는 턴이 있는지 확인하지 못했어요. 있으면 멈춰요.\n");
        else if (work.Describe() is { } what) text.Append($"지금 {what}가 있어요. 앱을 끄면 멈춰요.\n");
        return text.Append("\n지금 할까요?").ToString();
    }
}

/// <summary>다시 켜진 뒤 알릴 것. Built: 새 판으로 빌드됐는지, Todo: 사람이 할 일(까닭과 명령).</summary>
public sealed record UpdateResult(int Commits, bool Built, IReadOnlyList<string> Todo)
{
    public string Text => string.Join("\n\n", new[]
    {
        Built ? Commits > 0 ? $"새 판으로 바꿨어요 (커밋 {Commits}개)." : "다시 빌드하고 켰어요."
            : "새 판은 받았지만 빌드하지 못해서 전에 빌드한 앱으로 켰어요. \"다시 빌드하고 켜기\"를 눌러 까닭을 볼 수 있어요.",
    }.Concat(Todo));

    /// <summary>사람이 볼 것이 있으면 창으로, 아니면 풍선으로 알린다.</summary>
    public bool NeedsAttention => !Built || Todo.Count > 0;
}
