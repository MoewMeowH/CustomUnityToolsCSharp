using HB.Chat;
using Microsoft.Extensions.Options;

namespace HB.Chat.Tests;

/// <summary>
/// 이어 쓰기 열쇠: 프로세스 인자 · 붙는 자원을 바꾸는 설정이면 달라지고(다음 말에 새로 띄움), 일부러 뺀 값이면 그대로다.
/// 열쇠가 다르면 실제로 새로 띄우는 것은 <see cref="RoomRestTests"/>가 본다.
/// </summary>
public sealed class RunSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-settings-" + Guid.NewGuid().ToString("N"));
    private readonly RoomStore _store;
    private readonly RoomHub _hub;
    private readonly ChatOptions _options;

    public RunSettingsTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "ws"));
        File.WriteAllText(McpJson, """{"mcpServers":{"hb-orchestration":{"command":"dotnet"}}}""");
        _options = new ChatOptions
        {
            DataDir = Path.Combine(_dir, "data"),
            ClaudeProjectsDir = Path.Combine(_dir, "projects"),
            Workspaces = new(StringComparer.OrdinalIgnoreCase) { ["ws"] = Path.Combine(_dir, "ws") },
            WorktreeRoot = Path.Combine(_dir, "worktrees"),
        };
        _store = new RoomStore(Path.Combine(_dir, "data", "rooms.json"));
        _hub = new RoomHub(_store, new ChatTranscripts(() => Path.Combine(_dir, "projects")), Options.Create(_options));
    }

    private string McpJson => Path.Combine(_dir, "ws", ".mcp.json");

    public void Dispose()
    {
        _hub.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Key(Room room) => _hub.SettingsOf(_store.Get(room.Id)!).Key;

    private static WorktreeRef Worktree(string root) => new("id", root, null, "b", "c", @"C:\repo", @"C:\repo\.git");

    private static readonly Dictionary<string, Func<Room, Room>> RoomChanges = new()
    {
        ["세션"] = r => r with { SessionId = Guid.NewGuid().ToString("D") },
        ["단계"] = r => r with { Level = PermissionLevel.Command },
        ["Unity 연결"] = r => r with { UnityProject = "U" },
        ["끈 서버"] = r => r with { McpOff = ["hb-chat"] },
        ["더한 서버"] = r => r with { McpExtra = ["notion"] },
        ["외부 요청 전에 묻기"] = r => r with { AskRunMode = !r.AskRunMode },
        ["Chrome 쓰기"] = r => r with { Chrome = !r.Chrome },
        ["다른 세션과 대화"] = r => r with { Peers = !r.Peers },
        ["이어받은 첨부"] = r => r with { AttachFrom = ["aaaaaaaaaaaa"] },
        ["워크트리"] = r => r with { Worktree = Worktree(@"C:\wt\one") },
        ["하위 방으로 넣기"] = r => r with { IsSub = true, Lead = "aaaaaaaaaaaa" },
    };

    public static TheoryData<string> RoomChangeNames => [.. RoomChanges.Keys];

    [Theory]
    [MemberData(nameof(RoomChangeNames))]
    public void RoomSetting_ChangesKey(string name)
    {
        var room = _store.Create("ws", PermissionLevel.App, "opus", null);
        var before = Key(room);
        Assert.Equal(before, Key(room));
        _store.Update(room.Id, RoomChanges[name]);
        Assert.NotEqual(before, Key(room));
    }

    private static readonly Dictionary<string, Action<RunSettingsTests>> AppChanges = new()
    {
        ["폴더 밖 쓰기 묻기"] = t => Assert.Null(t._options.AppWrites!.SetAsk(false)),
        ["서브에이전트 강도"] = t => t._options.SubagentEffort = "low",
        ["작업 폴더 목록"] = t => t._options.Workspaces["other"] = Path.Combine(t._dir, "other"),
        ["워크트리 폴더"] = t => t._options.WorktreeRoot = Path.Combine(t._dir, "worktrees2"),
        ["다른 방의 워크트리 폴더"] = t => t._store.Update(t._store.Create("ws", PermissionLevel.Read, "opus", null).Id, r => r with { Worktree = Worktree(@"D:\old\one") }),
    };

    public static TheoryData<string> AppChangeNames => [.. AppChanges.Keys];

    /// <summary>앱 설정: 앱 단계 방은 달라지고, 그 값을 쓰지 않는 명령 방은 그대로 — 상관없는 설정으로 도는 작업이 끝나지 않게.</summary>
    [Theory]
    [MemberData(nameof(AppChangeNames))]
    public void AppSetting_ChangesKey_OnlyWhereUsed(string name)
    {
        _options.AppWrites = new AppWriteStore(Path.Combine(_dir, "data", "app-writes.json"), _ => null);
        var app = _store.Create("ws", PermissionLevel.App, "opus", null);
        var command = _store.Create("ws", PermissionLevel.Command, "opus", null);
        var (appBefore, commandBefore) = (Key(app), Key(command));
        AppChanges[name](this);
        Assert.NotEqual(appBefore, Key(app));
        Assert.Equal(commandBefore, Key(command));
    }

    /// <summary>연결한 Unity 프로젝트: 이름은 그대로여도 경로를 바꾸면 달라진다.</summary>
    [Fact]
    public void UnityPath_ChangesKey_OnlyForTheConnectedProject()
    {
        _options.UnityProjects["U"] = @"C:\one";
        var room = _store.Create("ws", PermissionLevel.Command, "opus", null);
        var other = _store.Create("ws", PermissionLevel.Command, "opus", null);
        _store.Update(room.Id, r => r with { UnityProject = "U" });
        var (before, otherBefore) = (Key(room), Key(other));
        _options.UnityProjects["U"] = @"C:\two";
        Assert.NotEqual(before, Key(room));
        Assert.Equal(otherBefore, Key(other));
        before = Key(room);
        _options.UnityCliPath = @"C:\other\unity.exe"; // 띄울 CLI를 바꿔도
        Assert.NotEqual(before, Key(room));
        Assert.Equal(otherBefore, Key(other));
    }

    /// <summary>앱 서버를 같은 이름으로 다시 등록해 내용이 바뀌면, 그 서버를 쓰는 방만 달라진다. 열쇠에 내용(키 값)은 들어가지 않는다.</summary>
    [Fact]
    public void AppServerContent_ChangesKey_OnlyWhereUsed()
    {
        var app = _options.AppMcp = new AppMcpStore(Path.Combine(_dir, "data", "mcp-servers.json"), ["hb-orchestration", "hb-chat", "unity"]);
        void Register(string token)
        {
            app.Remove("Rider");
            Assert.Null(app.Add("Rider", new() { ["type"] = "http", ["url"] = "http://127.0.0.1:1/s", ["headers"] = new System.Text.Json.Nodes.JsonObject { ["Authorization"] = token } }));
        }
        Register("token-one");
        var user = _store.Create("ws", PermissionLevel.Read, "opus", null);
        var other = _store.Create("ws", PermissionLevel.Read, "opus", null);
        _store.Update(user.Id, r => r with { McpExtra = ["Rider"] });
        var (before, otherBefore) = (Key(user), Key(other));
        Assert.DoesNotContain("token-one", before);
        Register("token-one");
        Assert.Equal(before, Key(user));
        Register("token-two");
        Assert.NotEqual(before, Key(user));
        Assert.Equal(otherBefore, Key(other));

        // 모든 방 기본 켬이면 끈 방만 그대로
        Assert.Null(app.SetAlwaysOn("Rider", true));
        _store.Update(user.Id, r => r with { McpExtra = [], McpOff = ["Rider"] });
        var (offBefore, onBefore) = (Key(user), Key(other));
        Register("token-three");
        Assert.Null(app.SetAlwaysOn("Rider", true));
        Assert.Equal(offBefore, Key(user));
        Assert.NotEqual(onBefore, Key(other));
    }

    /// <summary>agy를 켜고 끄거나, 켠 채 실행 파일 · 중계 폴더를 바꾸면 명령 이상 방이 달라진다. agy.json을 잠깐 읽지 못하면 앞 값 그대로.</summary>
    [Fact]
    public void AgySwitch_ChangesKey_ButUnreadableFileDoesNot()
    {
        var state = Path.Combine(_dir, "data", "agy.json");
        void Write(bool on) => File.WriteAllText(state, $$"""{"enabled":{{(on ? "true" : "false")}},"telemetryOffAt":"2026-01-01T00:00:00+09:00"}""");
        var agy = new AgyRelay(() => _options, () => Path.Combine(_dir, "agy-settings.json"), _ => Task.FromResult<string?>(null), () => _dir, () => []);
        using var hub = new RoomHub(_store, new ChatTranscripts(() => Path.Combine(_dir, "projects")), Options.Create(_options)) { Agy = agy };
        string Of(Room r) => hub.SettingsOf(_store.Get(r.Id)!).Key;
        var command = _store.Create("ws", PermissionLevel.Command, "opus", null);
        var read = _store.Create("ws", PermissionLevel.Read, "opus", null);
        Write(false);
        var (off, readOff) = (Of(command), Of(read));
        Write(true);
        var on = Of(command);
        Assert.NotEqual(off, on);
        Assert.Equal(readOff, Of(read));
        using (new FileStream(state, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(on, Of(command));
        _options.AgyRelayDir = @"C:\other_relay";
        var moved = Of(command);
        _options.AgyPath = @"C:\other\agy.exe";
        Assert.Equal(3, new[] { on, moved, Of(command) }.Distinct().Count());
        Assert.Equal(readOff, Of(read));
        Write(false);
        Assert.Equal(off, Of(command));
    }

    /// <summary>일부러 뺀 값은 바꿔도 그대로 — 백그라운드 작업이 끝나지 않는다.</summary>
    [Fact]
    public void LeftOutValues_KeepKey()
    {
        var room = _store.Create("ws", PermissionLevel.App, "opus", null);
        var before = Key(room);
        _store.Update(room.Id, r => r with { Model = "sonnet", Effort = "low", Title = "새 제목", PlanNext = true, StickerPack = "x" });
        _options.AutoCompactWindow += 1000;
        File.WriteAllText(McpJson, """{"mcpServers":{"hb-orchestration":{"command":"other"}}}""");
        Assert.Equal(before, Key(room));
        File.Delete(McpJson);
        Assert.Equal(before, Key(room));
    }
}
