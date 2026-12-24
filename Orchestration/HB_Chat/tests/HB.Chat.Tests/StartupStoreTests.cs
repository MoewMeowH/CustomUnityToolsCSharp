using System.Text.Json.Nodes;
using HB.Chat;

namespace HB.Chat.Tests;

/// <summary>
/// 켤 때 한 번 읽는 저장소 여섯(방 · 작업 폴더 · 폴더 밖 쓰기 · MCP 서버 · 프로필 · 워크트리 상태)이 같은 규칙을 지키는지:
/// 못 읽은 파일 · 더 새 앱이 쓴 파일은 덮지 않고, 켤 때 잠깐 잠긴 것은 기다리고, 저장에 실패하면 메모리도 되돌린다.
/// </summary>
public sealed class StartupStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-startup-" + Guid.NewGuid().ToString("N"));

    public StartupStoreTests() => Directory.CreateDirectory(Path.Combine(_dir, "worktrees"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    public static TheoryData<string> Stores => ["rooms.json", "workspaces.json", "app-writes.json", "mcp-servers.json", "profiles.json", "worktrees/state.json"];

    /// <summary>저장소 하나를 열어 (읽기 오류, 저장해 보기, 지금 메모리 내용)으로. 저장해 보기는 오류 문구 또는 null.</summary>
    private (string? LoadError, Func<string?> Save, Func<string> Memory) Open(string name)
    {
        var path = Path.Combine(_dir, name);
        switch (name)
        {
            case "rooms.json":
                var rooms = new RoomStore(path);
                return (rooms.LoadError, () => Try(() => rooms.Create("w", PermissionLevel.Read, "opus", null)), () => string.Join(",", rooms.All().Select(r => r.Id)));
            case "workspaces.json":
                var folders = new WorkspaceStore(path, new Dictionary<string, string>(), []);
                var real = Directory.CreateDirectory(Path.Combine(_dir, "real")).FullName;
                return (folders.LoadError, () => folders.Add("real", real, []), () => string.Join(",", folders.All().Select(w => w.Name)));
            case "app-writes.json":
                var writes = new AppWriteStore(path, _ => null);
                return (writes.LoadError, () => writes.SetAsk(false), () => writes.Ask.ToString());
            case "mcp-servers.json":
                var servers = new AppMcpStore(path, []);
                return (servers.LoadError, () => servers.Add("memory", new JsonObject { ["command"] = "x" }), () => string.Join(",", servers.All().Select(s => s.Name)));
            case "profiles.json":
                var profiles = new ProfileStore(_dir);
                return (profiles.LoadError, () => profiles.SetTheme("light"), profiles.Theme);
            default:
                var state = new WorktreeStateStore(_dir);
                return (state.LoadError, () => Try(() => state.AddNotice("a", "p", "t")), () => state.Notices().Count.ToString());
        }
    }

    private static string? Try(Action act)
    {
        try { act(); return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return ex.Message; }
    }

    private static FileStream Lock(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.None);

    [Theory, MemberData(nameof(Stores))]
    public void BrokenOrNewerFile_IsRefused_AndKept(string name)
    {
        var path = Path.Combine(_dir, name);
        foreach (var text in new[] { "{ broken", "", """{"version":2,"rooms":[],"added":1}""" })
        {
            File.WriteAllText(path, text);
            var store = Open(name);
            Assert.NotNull(store.LoadError);
            Assert.Contains("쓰지 않습니다", store.Save());
            Assert.Equal(text, File.ReadAllText(path));
        }
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task FileLockedAtStartup_IsWaitedFor(string name)
    {
        Assert.Null(Open(name).Save());
        var saved = Open(name).Memory();
        var held = Lock(Path.Combine(_dir, name));
        var release = Task.Run(() => { Thread.Sleep(700); held.Dispose(); });
        var store = Open(name);
        await release;
        Assert.Null(store.LoadError);
        Assert.Equal(saved, store.Memory());
    }

    [Theory, MemberData(nameof(Stores))]
    public void SaveFailure_RestoresMemory(string name)
    {
        var store = Open(name);
        var before = store.Memory();
        Directory.CreateDirectory(Path.Combine(_dir, name)); // 파일 자리에 폴더가 있으면 바꾸기가 실패한다
        Assert.NotNull(store.Save());
        Assert.Equal(before, store.Memory());
        Directory.Delete(Path.Combine(_dir, name));
        Assert.Null(store.Save());
        Assert.NotEqual(before, store.Memory());
    }

    [Fact]
    public void AppWrites_UnreadableFile_KeepsAsking()
    {
        File.WriteAllText(Path.Combine(_dir, "app-writes.json"), """{"version":2,"ask":false,"folders":[]}""");
        Assert.True(new AppWriteStore(Path.Combine(_dir, "app-writes.json"), _ => null).Ask);
    }

    [Fact]
    public void McpServers_DuplicateKey_IsLoadError()
    {
        // 손으로 고치다 같은 이름을 두 번 적은 파일 — 앱이 켜지지 않는 대신 읽기 오류로 보인다
        File.WriteAllText(Path.Combine(_dir, "mcp-servers.json"), """{"servers":{"a":{"command":"x"},"a":{"command":"y"}}}""");
        Assert.NotNull(new AppMcpStore(Path.Combine(_dir, "mcp-servers.json"), []).LoadError);
    }
}
