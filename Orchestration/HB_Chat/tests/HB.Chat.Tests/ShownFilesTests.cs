using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using HB.Chat;
using HB.Orchestration.Shared;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace HB.Chat.Tests;

/// <summary>file_show: 보여 줘도 되는 파일인지 · 카드를 거칠 자리인지 · 허용한 목록만 한 번 · 사본과 상한 · 방 기록 줄.</summary>
public sealed class ShownFilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-shown-" + Guid.NewGuid().ToString("N")[..12]);
    private readonly string _ws;
    private readonly ChatOptions _options;
    private readonly RoomStore _store;
    private readonly RoomHub _hub;
    private readonly Terminals _terminals = new();
    private readonly Room _room;
    private readonly List<string> _temp = [];

    public ShownFilesTests()
    {
        _ws = Path.Combine(_dir, "ws");
        Directory.CreateDirectory(_ws);
        _options = new ChatOptions { DataDir = Path.Combine(_dir, "data"), Workspaces = new(StringComparer.OrdinalIgnoreCase) { ["ws"] = _ws } };
        _store = new RoomStore(Path.Combine(_dir, "data", "rooms.json"));
        _hub = new RoomHub(_store, new ChatTranscripts(() => Path.Combine(_dir, "projects")), Options.Create(_options))
        {
            Log = new ApprovalLog(() => _options.DataFolder), Terminals = _terminals,
        };
        _room = _store.Create("ws", PermissionLevel.Read, "opus", "보여주기");
    }

    public void Dispose()
    {
        _hub.Dispose();
        _terminals.Dispose();
        foreach (var dir in (string[])[.. _temp, _dir])
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Put(string path, string text = "x")
    {
        path = Path.Combine(_dir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>이 PC 임시 폴더의 claude/&lt;해시&gt;/&lt;세션&gt; 안 파일 (진짜 CLI가 쓰는 자리 모양).</summary>
    private string PutTemp(string sessionId, string name)
    {
        var folder = Path.Combine(Path.GetTempPath(), "claude", "hbtest" + Guid.NewGuid().ToString("N")[..10]);
        _temp.Add(folder);
        return Put(Path.Combine(folder, sessionId, name));
    }

    private (IReadOnlyList<ShownFiles.Source> Files, string? Error) Check(params string[] paths) => ShownFiles.Check(paths, null, _ws, _room.SessionId, _options.DataFolder);

    private bool Outside(string path)
    {
        var (files, error) = Check(path);
        Assert.Null(error);
        return Assert.Single(files).Ask;
    }

    private FileTools Tools(string? token = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[TerminalMcp.TokenHeader] = token ?? _terminals.Tokens.Issue(_room.Id);
        return new FileTools(_terminals.Tokens, _store, _hub, Options.Create(_options), new FixedContext(context));
    }

    private sealed class FixedContext(HttpContext context) : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get => context; set { } }
    }

    private static bool Junction(string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target]) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.WaitForExit();
        return Directory.Exists(link);
    }

    // ── 보여 줘도 되는 파일인지 ──

    [Theory]
    [InlineData(".env")]
    [InlineData(".env.local")]
    [InlineData("prod.env")]
    [InlineData(".mcp.json")]
    [InlineData(".mcp.json.bak-20261020")]
    [InlineData("appsettings.local.json")]
    [InlineData("server.pem.old")]
    [InlineData("id_rsa")]
    [InlineData("credentials.json")]
    [InlineData(".git/config")]
    [InlineData("sub/.claude/settings.json")]
    [InlineData(".ssh/known_hosts")]
    [InlineData(".git")] // 워크트리에서는 폴더가 아니라 파일이다
    public void Secret_Refused_InsideAndOutside(string name)
    {
        Put(Path.Combine("ws", name));
        var outside = Put(Path.Combine("other", name));
        Assert.Contains("보여 주지 않습니다", Check(name).Error);
        Assert.Equal(ShownFiles.OutsideRefused, Check(outside).Error);
        Assert.Contains("보여 주지 않습니다", Check(PutTemp(_room.SessionId, name)).Error);
    }

    [Fact]
    public void Shape_MissingFolderStreamNetworkTooMany()
    {
        Put("ws/a.txt");
        Directory.CreateDirectory(Path.Combine(_ws, "folder"));
        Assert.Contains("없는 파일", Check("nope.txt").Error);
        Assert.Contains("폴더입니다", Check("folder").Error);
        Assert.Contains("빈 경로", Check(" ").Error);
        Assert.Contains("보이지 않는 글자", Check("a.txt\nC:\\b.txt").Error);
        Assert.Contains("보이지 않는 글자", Check("a\u202Etxt.png").Error);
        Assert.Contains("대체 데이터 스트림", Check(Path.Combine(_ws, "a.txt") + ":x").Error);
        Assert.Contains("1~10개", Check().Error);
        Assert.Contains("1~10개", Check([.. Enumerable.Repeat("a.txt", 11)]).Error);
        Assert.Contains("300자", ShownFiles.Check(["a.txt"], new string('가', 301), _ws, _room.SessionId, _options.DataFolder).Error);
        // 걸린 것마다 까닭을 주고, 하나라도 걸리면 모두 보이지 않는다
        Put("ws/.env");
        var (files, error) = Check("a.txt", "nope.txt", ".env");
        Assert.Empty(files);
        Assert.Equal(["nope.txt", ".env"], error!.Split('\n').Select(l => l[..l.IndexOf(':')]));
        // 밖 파일은 몇 개가 걸려도 이름 없이 한 줄
        Assert.Equal(["nope.txt: 없는 파일입니다.", ShownFiles.OutsideRefused], Check(@"..\x", "nope.txt", @"..\y").Error!.Split('\n'));
        // 같은 파일은 한 번만 (대소문자 · '..')
        Assert.Single(Check("a.txt", "A.TXT", @"folder\..\a.txt", Path.Combine(_ws, "a.txt").Replace('\\', '/')).Files);
    }

    [Fact]
    public void Size_LimitIsInclusive()
    {
        var path = Put("ws/big.bin");
        using (var f = File.OpenWrite(path)) f.SetLength(ShownFiles.MaxBytes);
        Assert.Null(Check(path).Error);
        using (var f = File.OpenWrite(path)) f.SetLength(ShownFiles.MaxBytes + 1);
        Assert.Contains("너무 큽니다", Check(path).Error);
    }

    [Fact]
    public void Links_RefusedBeforeFollowing()
    {
        var file = Put("other/a.txt");
        if (!Junction(Path.Combine(_ws, "link"), Path.GetDirectoryName(file)!)) return; // junction을 못 만드는 환경
        try
        {
            Assert.Contains("링크", Check(@"link\a.txt").Error);
            Assert.Contains("링크", Check("link").Error);
            // 링크 너머에 무엇이 있는지는 보지 않는다 (네트워크로 이어지는 링크면 보는 것만으로 접속한다)
            Assert.Contains("링크", Check(@"link\sub\nope.txt").Error);
        }
        finally { Directory.Delete(Path.Combine(_ws, "link")); } // 대상까지 지우지 않게 먼저 뗀다
    }

    /// <summary>밖 파일은 까닭을 가르지 않는다 — 있는지 · 얼마나 큰지 카드 없이 알아보지 못하게.</summary>
    [Fact]
    public void OutsideRefusals_AllTheSame()
    {
        var big = Put("other/big.bin");
        using (var f = File.OpenWrite(big)) f.SetLength(ShownFiles.MaxBytes + 1);
        foreach (var path in new[] { big, Path.Combine(_dir, "other"), Path.Combine(_dir, "other", "nope.txt"), Path.Combine(_dir, "no-folder", "a.txt"), Put("other/a.pem"),
                     Put("data/rooms.json"), Put("data/attachments/a.png"), @"\\server\share\a.txt", "C:a.txt", "nul" })
            Assert.Equal((path, ShownFiles.OutsideRefused), (path, Check(path).Error));
        if (!Junction(Path.Combine(_dir, "link"), Path.Combine(_dir, "other"))) return;
        try { Assert.Equal(ShownFiles.OutsideRefused, Check(Path.Combine(_dir, "link", "big.bin")).Error); }
        finally { Directory.Delete(Path.Combine(_dir, "link")); }
    }

    /// <summary>앱 데이터 폴더 안에 둔 작업 폴더(자가 시험)는 그 폴더의 파일을 보일 수 있다.</summary>
    [Fact]
    public void WorkspaceInsideDataFolder_StillShows()
    {
        var file = Put("data/selftest/ws/a.txt");
        var (files, error) = ShownFiles.Check([file], null, Path.GetDirectoryName(file)!, _room.SessionId, _options.DataFolder);
        Assert.Null(error);
        Assert.False(Assert.Single(files).Ask);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetShortPathNameW(string path, StringBuilder buffer, uint length);

    /// <summary>보이지 않는 글자가 든 이름을 짧은 이름(8.3)으로 넘겨도 풀린 이름으로 본다 — 카드에 다른 확장자로 보이지 않게.</summary>
    [Fact]
    public void HiddenLetters_BehindShortName_Refused()
    {
        var file = Put("ws/a\u202Egnp.exe");
        var buffer = new StringBuilder(1024);
        GetShortPathNameW(file, buffer, (uint)buffer.Capacity);
        if (!buffer.ToString().Contains('~') || buffer.ToString().Contains('\u202E')) return; // 짧은 이름을 만들지 않는 드라이브
        Assert.Contains("보이지 않는 글자", Check(Path.Combine(_ws, Path.GetFileName(buffer.ToString()))).Error);
    }

    // ── 카드를 거칠 자리인지 ──

    [Fact]
    public void Outside_ByFinalPath()
    {
        Assert.False(Outside(Put("ws/a.txt")));
        Assert.False(Outside(PutTemp(_room.SessionId, "scratchpad/a.txt")));
        Assert.True(Outside(PutTemp(Guid.NewGuid().ToString("D"), "a.txt"))); // 다른 방 임시 폴더
        Assert.True(Outside(Put("ws2/a.txt"))); // 앞부분만 같은 옆 폴더
        Assert.True(Outside(Path.Combine(_ws, "..", "ws2", "a.txt")));
        Put("loose.txt");
        Assert.True(Outside(@"..\loose.txt"));
    }

    /// <summary>그림과 늘 허용 폴더의 파일은 밖에 있어도 묻지 않는다. 보일 수 없는 파일은 거기서도 까닭 없이 거절한다.</summary>
    [Fact]
    public void ImagesAndAllowedFolders_NoCard()
    {
        Assert.False(Outside(Put("other/a.PNG")));
        Assert.False(Outside(PutTemp(Guid.NewGuid().ToString("D"), "a.webp"))); // 다른 방 임시 폴더
        Assert.True(Outside(Put("other/a.svg"))); // 화면에 그리지 않는 그림은 파일로
        Assert.Equal(ShownFiles.OutsideRefused, Check(Put("other/.ssh/a.png")).Error);

        var allowed = WorkspaceStore.FinalFolder(Path.GetDirectoryName(Put("always/a.txt"))!)!;
        (IReadOnlyList<ShownFiles.Source> Files, string? Error) With(string path) =>
            ShownFiles.Check([path], null, _ws, _room.SessionId, _options.DataFolder, [allowed]);
        Assert.False(Assert.Single(With(Put("always/sub/a.md")).Files).Ask);
        Assert.True(Assert.Single(With(Put("always2/a.txt")).Files).Ask); // 앞부분만 같은 옆 폴더
        Assert.Equal(ShownFiles.OutsideRefused, With(Put("always/.env")).Error);

        // 도구도 같은 목록을 본다 (승인 표 없이)
        Assert.StartsWith("[거절]", Tools().Show([Path.Combine(allowed, "a.txt")]));
        _options.AppWrites = new AppWriteStore(Path.Combine(_dir, "data", "app-writes.json"), _ => null);
        Assert.Null(_options.AppWrites.AddFolder(allowed));
        Assert.StartsWith("사용자 화면에", Tools().Show([Path.Combine(allowed, "a.txt"), Path.Combine(_dir, "other", "a.PNG")]));
    }

    /// <summary>워크트리 방은 원래 작업 폴더의 파일도 묻지 않는다 (git 밖 문서는 워크트리에 없다). 비밀 파일 · 다른 폴더는 그대로.</summary>
    [Fact]
    public void WorktreeRoom_OriginalWorkspace_NoCard()
    {
        var tree = Path.GetDirectoryName(Put("tree/b.txt"))!;
        var plan = Put("ws/docs/plan.md");
        Assert.Empty(ShownFiles.AllowedFolders(_options, _room));
        var room = _store.Update(_room.Id, r => r with { Worktree = new WorktreeRef("w", tree, null, "hbchat/w", "c", _ws, Path.Combine(_ws, ".git")) });
        Assert.Equal([WorkspaceStore.FinalFolder(_ws)!], ShownFiles.AllowedFolders(_options, room));
        Assert.StartsWith("사용자 화면에", Tools().Show([plan, "b.txt"]));
        Assert.Contains("허용되지 않은", Tools().Show([Put("other/c.txt")]));
        Assert.Equal("[거절] " + ShownFiles.OutsideRefused, Tools().Show([Put("ws/.env")]));
    }

    [Fact]
    public void WorkspaceThroughLink_IsInside()
    {
        Put("ws/a.txt");
        var link = Path.Combine(_dir, "linked");
        if (!Junction(link, _ws)) return;
        try
        {
            foreach (var path in new[] { "a.txt", Path.Combine(link, "a.txt") })
            {
                var (files, error) = ShownFiles.Check([path], null, link, _room.SessionId, _options.DataFolder);
                Assert.Null(error);
                Assert.False(Assert.Single(files).Ask);
            }
        }
        finally { Directory.Delete(link); }
    }

    // ── 도구 ──

    [Fact]
    public void Tool_InsideShown_OutsideNeedsApprovedListOnce()
    {
        var inside = Put("ws/그림.png");
        var (one, two) = (Put("other/one.txt"), Put("other/two.txt"));
        var tools = Tools();
        Assert.StartsWith("[거절]", Tools("bad-token").Show(["그림.png"]));
        Assert.Equal("사용자 화면에 보였습니다: 그림.png (1B)", tools.Show(["그림.png"], "시안"));
        Assert.Contains("허용되지 않은", tools.Show([one]));

        FileTools.Approve(_terminals.Tokens, _room.Id, Check(one).Files);
        Assert.Contains("허용되지 않은", tools.Show([two]));
        Assert.Contains("허용되지 않은", tools.Show([one, two])); // 허용한 목록에 더 끼우지 못한다
        Assert.StartsWith("사용자 화면에", tools.Show([one, inside])); // 물어볼 것은 밖 파일뿐
        Assert.Contains("허용되지 않은", tools.Show([one])); // 한 번만
        // 다른 방의 허용은 쓰지 못한다
        var other = _store.Create("ws", PermissionLevel.Read, "opus", "다른 방");
        FileTools.Approve(_terminals.Tokens, other.Id, Check(one).Files);
        Assert.Contains("허용되지 않은", tools.Show([one]));
        Assert.Equal(2, Directory.GetDirectories(ShownFiles.Folder(_options.DataFolder, _room.Id)).Length); // 거절은 사본을 남기지 않는다
    }

    [Fact]
    public void Tool_NotesOnceAndTellsOpenScreens()
    {
        Put("ws/a.txt");
        var ch = _hub.Subscribe(_room.Id);
        Tools().Show(["a.txt"], " 결과 표 ");
        LiveEvent? files = null;
        while (ch.Reader.TryRead(out var ev))
            if (ev.Kind == "files") files = Assert.IsType<LiveEvent>(files is null ? ev : null);
        var shown = files!.Files!;
        Assert.Equal(("결과 표", "a.txt", false), (shown.Note, shown.Files[0].Name, shown.Files[0].Image));
        var note = Assert.Single(new RoomNotes(() => _options.DataFolder).Notes(_room.Id));
        Assert.Equal((shown.Id, "파일 1개를 보임", false), (note.Files, note.Text, note.Denied));
        Assert.Equal(shown.Id, ShownFiles.Find(_options.DataFolder, _room.Id, note.Files)!.Id);
    }

    [Theory]
    [InlineData("""{"paths":["a"],"note":"n"}""", true)]
    [InlineData("""{"paths":["a"],"note":null}""", true)]
    [InlineData("""{"paths":[]}""", true)] // 개수는 검사가 본다
    [InlineData("""{"paths":"a"}""", false)]
    [InlineData("""{"paths":[1]}""", false)]
    [InlineData("""{"paths":[null]}""", false)]
    [InlineData("""{"paths":["a"],"note":3}""", false)]
    [InlineData("[]", false)]
    [InlineData("{", false)]
    public void Parse_Shapes(string json, bool ok) => Assert.Equal(ok, FileTools.Parse(json) is not null);

    // ── 사본 ──

    private ShownBatch Save(DateTimeOffset at, long max = ShownFiles.MaxRoomBytes, params string[] paths) =>
        ShownFiles.Save(_options.DataFolder, _room.Id, Check(paths).Files, null, at, max);

    [Fact]
    public void Copy_KeepsWhatWasSent()
    {
        var (a, b) = (Put("ws/one/같은 이름.txt", "처음"), Put("ws/two/같은 이름.txt", "둘째"));
        var at = DateTimeOffset.Now;
        var batch = Save(at, paths: [a, b]);
        File.WriteAllText(a, "고침");
        File.Delete(b);
        string Text(int i)
        {
            var (path, name) = ShownFiles.Copied(_options.DataFolder, _room.Id, batch.Id, i)!.Value;
            Assert.Equal("같은 이름.txt", name);
            return File.ReadAllText(path);
        }
        Assert.Equal(("처음", "둘째"), (Text(0), Text(1)));
        Assert.Equal(6, batch.Files[0].Bytes); // UTF-8
        // 같은 밀리초여도 덮지 않는다
        var again = Save(at, paths: [a]);
        Assert.NotEqual(batch.Id, again.Id);
        Assert.Equal("처음", Text(0));
    }

    [Fact]
    public void Copied_OnlyByShapeRoomAndIndex()
    {
        var batch = Save(DateTimeOffset.Now, paths: [Put("ws/a.txt")]);
        string data = _options.DataFolder, room = _room.Id;
        Assert.NotNull(ShownFiles.Copied(data, room, batch.Id, 0));
        Assert.Null(ShownFiles.Copied(data, room, batch.Id, 1));
        Assert.Null(ShownFiles.Copied(data, room, batch.Id, -1));
        Assert.Null(ShownFiles.Copied(data, RoomStore.NewId(), batch.Id, 0));
        Assert.Null(ShownFiles.Copied(data, "..", batch.Id, 0));
        foreach (var id in new[] { null, "", "..", $@"..\{room}\{batch.Id}", "20261225-000000-000" }) Assert.Null(ShownFiles.Copied(data, room, id, 0));
        Assert.Throws<InvalidOperationException>(() => ShownFiles.Save(data, "../x", [], null, DateTimeOffset.Now));
        // 쓰다 만 묶음(목록 파일 없음)은 없는 것으로
        File.Delete(Path.Combine(ShownFiles.Folder(data, room), batch.Id, "list.json"));
        Assert.Null(ShownFiles.Copied(data, room, batch.Id, 0));
    }

    [Fact]
    public void Copy_FailureLeavesNothing()
    {
        var (a, b) = (Put("ws/a.txt"), Put("ws/b.txt"));
        var files = Check(a, b).Files;
        using var hold = new FileStream(b, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<IOException>(() => ShownFiles.Save(_options.DataFolder, _room.Id, files, null, DateTimeOffset.Now));
        Assert.Empty(Directory.GetDirectories(ShownFiles.Folder(_options.DataFolder, _room.Id)));
    }

    /// <summary>오래된 사본을 치우지 못해도 방금 보인 것은 남는다.</summary>
    [Fact]
    public void RoomLimit_CleanupFailure_KeepsNewCopy()
    {
        var file = Put("ws/a.txt");
        Save(DateTimeOffset.Now, paths: [file]);
        var gone = Directory.CreateDirectory(Path.Combine(_dir, "gone")).FullName;
        var broken = Path.Combine(ShownFiles.Folder(_options.DataFolder, _room.Id), "20200101-000000-000");
        if (!Junction(broken, gone)) return;
        try
        {
            Directory.Delete(gone);
            var batch = Save(DateTimeOffset.Now.AddSeconds(1), paths: [file]);
            Assert.NotNull(ShownFiles.Copied(_options.DataFolder, _room.Id, batch.Id, 0));
        }
        finally { Directory.Delete(broken); }
    }

    [Fact]
    public void Folder_IsAbsolute_EvenWithRelativeData() => Assert.True(Path.IsPathFullyQualified(ShownFiles.Folder("data", _room.Id))); // 내려받기 응답은 절대 경로만 받는다

    /// <summary>방 상한을 넘으면 오래된 묶음의 사본만 지운다 — 이름은 남고, 방금 보인 것은 상한보다 커도 남는다.</summary>
    [Fact]
    public void RoomLimit_DropsOldestCopies_KeepsNames()
    {
        var at = DateTimeOffset.Now;
        var file = Put("ws/a.txt", "0123456789");
        var batches = Enumerable.Range(0, 3).Select(i => Save(at.AddSeconds(i), 20, file)).ToList();
        bool[] Left() => [.. batches.Select(b => ShownFiles.View(_options.DataFolder, _room.Id, ShownFiles.Find(_options.DataFolder, _room.Id, b.Id)!).Files[0].Url is not null)];
        Assert.Equal([false, true, true], Left());
        batches.Add(Save(at.AddSeconds(3), 5, file));
        Assert.Equal([false, false, false, true], Left());
        Assert.All(batches, b => Assert.Equal("a.txt", ShownFiles.Find(_options.DataFolder, _room.Id, b.Id)!.Files[0].Name));
    }

    [Theory]
    [InlineData(0, "0B")]
    [InlineData(1023, "1023B")]
    [InlineData(1536, "1.5KB")]
    [InlineData(20 * 1024 * 1024, "20MB")]
    public void Size_Text(long bytes, string text) => Assert.Equal(text, ShownFiles.Size(bytes));

    // ── 내보내기 ──

    [Fact]
    public void Export_HasNamesAndNote_NotContent()
    {
        var at = new DateTimeOffset(2026, 12, 25, 3, 0, 0, TimeSpan.Zero);
        var batch = new ShownBatch("20261225-120000-000", at, "두\n줄", [new("a.png", 1), new("b.zip", 2)]);
        var entries = new[] { new ChatEntry(1, at.AddSeconds(-5), ChatSpeaker.User, "보여 줘", 0) };
        RoomNote note = new(at, "파일 2개를 보임", false) { Files = batch.Id };
        string Markdown(Func<string, ShownBatch?>? shown) => ChatExport.Markdown(_room, new ChatTranscript { FilePath = "x.jsonl", Entries = entries }, at,
            notes: NotePlacement.Place(entries, [note]), shown: shown);
        Assert.Contains("> 파일 2개를 보임 (a.png, b.zip) — 두 줄 · ", Markdown(id => id == batch.Id ? batch : null));
        Assert.Contains("> 파일 2개를 보임 · ", Markdown(_ => null)); // 사본 목록이 없어도 (백업에서 되살린 방)
    }
}
