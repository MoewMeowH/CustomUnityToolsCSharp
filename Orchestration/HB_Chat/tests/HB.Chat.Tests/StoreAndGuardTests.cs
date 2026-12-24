using System.Text.Json.Nodes;
using HB.Chat;

namespace HB.Chat.Tests;

/// <summary>방 색인 · MCP 설정 파일 · 같은 출처 검사.</summary>
public sealed class StoreAndGuardTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-test-" + Guid.NewGuid().ToString("N"));

    public StoreAndGuardTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void RoomStore_CreateUpdate_SurvivesReload()
    {
        var path = Path.Combine(_dir, "rooms.json");
        var store = new RoomStore(path);
        var room = store.Create("ToolWithCS", PermissionLevel.Command, "opus", "  제목  ");
        Assert.True(RoomStore.IsRoomId(room.Id));
        Assert.True(Guid.TryParseExact(room.SessionId, "D", out _));
        Assert.Equal("제목", room.Title);

        store.Update(room.Id, r => r with { KnownSize = 42, TotalCostUsd = 0.5, Id = "ffffffffffff" });
        Assert.Null(store.Update("aaaaaaaaaaaa", r => r));

        var again = new RoomStore(path).Get(room.Id);
        Assert.NotNull(again);
        Assert.Equal(42, again.KnownSize);
        Assert.Equal(PermissionLevel.Command, again.Level);
        Assert.Contains("\"Command\"", File.ReadAllText(path), StringComparison.OrdinalIgnoreCase); // 사람이 읽는 값
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void RoomStore_EffortAndLevelChange_SurviveReload()
    {
        // Claude 앱 기능 B: 만들 때 강도, 곁칸에서 모델 · 강도 · 단계 바꾸기 — 다시 읽어도 그대로, 옛 방(필드 없음)은 null
        var path = Path.Combine(_dir, "rooms-effort.json");
        var store = new RoomStore(path);
        var room = store.Create("w", PermissionLevel.Read, "opus", null, effort: "high");
        Assert.Equal("high", new RoomStore(path).Get(room.Id)!.Effort);
        store.Update(room.Id, r => r with { Model = "haiku", Effort = null, Level = PermissionLevel.Command });
        var again = new RoomStore(path).Get(room.Id)!;
        Assert.Equal(("haiku", (string?)null, PermissionLevel.Command), (again.Model, again.Effort, again.Level));
        Assert.Null(store.Create("w", PermissionLevel.Read, "opus", null).Effort);
    }

    [Fact]
    public void RoomStore_ReadsFileWithRemovedFields()
    {
        // 옛 판 rooms.json에 있던, 지금은 없는 칸(members · groupId · memberId · playground)은 무시하고 방은 그대로 읽는다
        var path = Path.Combine(_dir, "rooms.json");
        var room = new RoomStore(path).Create("w", PermissionLevel.Command, "opus", "옛 방");
        var root = JsonNode.Parse(File.ReadAllText(path))!;
        var saved = root["rooms"]!.AsArray().Single()!.AsObject();
        saved["members"] = new JsonArray();
        saved["groupId"] = null;
        saved["memberId"] = null;
        saved["playground"] = null;
        File.WriteAllText(path, root.ToJsonString());

        var store = new RoomStore(path);
        Assert.Null(store.LoadError);
        var again = store.Get(room.Id)!;
        Assert.Equal(("옛 방", room.SessionId, PermissionLevel.Command), (again.Title, again.SessionId, again.Level));
    }

    [Fact]
    public void RoomStore_BrokenFile_IsNotOverwritten()
    {
        var path = Path.Combine(_dir, "rooms.json");
        File.WriteAllText(path, "{ broken");
        var store = new RoomStore(path);
        Assert.NotNull(store.LoadError);
        Assert.Empty(store.All());
        Assert.Throws<InvalidOperationException>(() => store.Create("w", PermissionLevel.Read, "opus", null));
        Assert.Equal("{ broken", File.ReadAllText(path));
    }

    /// <summary>방 둘을 차례로 만든 rooms.json 자리 — .prev에는 첫 방만 있다.</summary>
    private (string Path, Room First) TwoRooms()
    {
        var path = Path.Combine(_dir, "rooms.json");
        var store = new RoomStore(path);
        var first = store.Create("w", PermissionLevel.Read, "opus", "첫 방");
        store.Create("w", PermissionLevel.App, "opus", "둘째 방");
        return (path, first);
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("\0\0\0\0")]
    public void RoomStore_BrokenFile_RestoresPrevious_AndKeepsBrokenCopy(string broken)
    {
        var (path, first) = TwoRooms();
        File.WriteAllText(path, broken);

        var store = new RoomStore(path);
        Assert.Null(store.LoadError);
        Assert.Equal([first.Id], store.All().Select(r => r.Id));
        Assert.Equal(broken, File.ReadAllText(store.BrokenCopy!));
        Assert.NotNull(store.Untrusted);
        var third = store.Create("w", PermissionLevel.Read, "opus", null); // 저장도 다시 된다

        // 다시 켜도 깨진 파일을 치울 때까지 그대로
        var again = new RoomStore(path);
        Assert.Equal([first.Id, third.Id], again.All().Select(r => r.Id));
        Assert.Equal(store.BrokenCopy, again.BrokenCopy);
        Assert.NotNull(again.Untrusted);

        File.Delete(again.BrokenCopy!);
        var clean = new RoomStore(path);
        Assert.Null(clean.BrokenCopy);
        Assert.Null(clean.Untrusted);
    }

    [Fact]
    public void RoomStore_MissingFile_RestoresPrevious_AndStaysUntrusted()
    {
        var (path, first) = TwoRooms();
        File.Delete(path);

        var store = new RoomStore(path);
        Assert.Null(store.LoadError);
        Assert.Equal([first.Id], store.All().Select(r => r.Id));
        Assert.NotNull(store.Untrusted); // 빠진 방이 있을 수 있다
        Assert.NotNull(new RoomStore(path).Untrusted);
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData("""{"version":2,"rooms":[]}""")]
    public void RoomStore_PreviousUnusableToo_IsRefused_NothingTouched(string previous)
    {
        var (path, _) = TwoRooms();
        File.WriteAllText(path, "{ broken");
        File.WriteAllText(path + ".prev", previous);

        var store = new RoomStore(path);
        Assert.NotNull(store.LoadError);
        Assert.NotNull(store.Untrusted);
        Assert.Throws<InvalidOperationException>(() => store.Create("w", PermissionLevel.Read, "opus", null));
        Assert.Equal("{ broken", File.ReadAllText(path));
        Assert.Equal(previous, File.ReadAllText(path + ".prev"));
        Assert.Empty(Directory.GetFiles(_dir, "*.broken-*"));
    }

    /// <summary>rooms.json이 없어졌는데 .prev도 쓸 수 없으면 새 설치로 보지 않는다 — 저장하면 .prev까지 덮는다.</summary>
    [Theory]
    [InlineData("{ broken")]
    [InlineData("""{"version":2,"rooms":[]}""")]
    [InlineData(null)] // 잠김
    public void RoomStore_MissingFile_PreviousUnusable_IsRefused_NothingTouched(string? previous)
    {
        var (path, _) = TwoRooms();
        File.Delete(path);
        if (previous is not null) File.WriteAllText(path + ".prev", previous);
        var before = File.ReadAllText(path + ".prev");
        using (previous is null ? new FileStream(path + ".prev", FileMode.Open, FileAccess.Read, FileShare.None) : null)
        {
            var store = new RoomStore(path);
            Assert.Contains("rooms.json.prev", store.LoadError);
            Assert.NotNull(store.Untrusted);
            Assert.Throws<InvalidOperationException>(() => store.Create("w", PermissionLevel.Read, "opus", null));
        }
        Assert.False(File.Exists(path));
        Assert.Equal(before, File.ReadAllText(path + ".prev"));
    }

    /// <summary>복사는 됐는데 저장이 안 되면 켤 때마다 사본이 늘지 않는다.</summary>
    [Fact]
    public void RoomStore_RestoreCannotSave_IsRefused_LeavesNoCopy()
    {
        var (path, _) = TwoRooms();
        File.WriteAllText(path, "{ broken");
        File.SetAttributes(path, FileAttributes.ReadOnly); // 읽기 · 복사는 되고 바꾸기는 안 된다
        try
        {
            for (var start = 0; start < 2; start++) Assert.NotNull(new RoomStore(path).LoadError);
            Assert.Empty(Directory.GetFiles(_dir, "*.broken-*"));
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
    }

    [Fact]
    public void RoomStore_LockedOrNewerFile_DoesNotRestore()
    {
        var (path, _) = TwoRooms();
        var good = File.ReadAllText(path);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)) Assert.NotNull(new RoomStore(path).LoadError);
        Assert.Equal(good, File.ReadAllText(path));

        const string newer = """{"version":2,"rooms":[]}""";
        File.WriteAllText(path, newer);
        Assert.NotNull(new RoomStore(path).LoadError);
        Assert.Equal(newer, File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(_dir, "*.broken-*"));
    }

    [Fact]
    public void RoomStore_PreviousUnwritable_StillSaves()
    {
        var (path, _) = TwoRooms();
        File.Delete(path + ".prev");
        Directory.CreateDirectory(path + ".prev"); // 파일 자리에 폴더 — 바꾸기가 실패한다
        var third = new RoomStore(path).Create("w", PermissionLevel.Read, "opus", null);
        Assert.NotNull(new RoomStore(path).Get(third.Id));
    }

    [Fact]
    public void RoomStore_SaveFailure_LeavesMemoryUnchanged()
    {
        // rooms.json 자리에 폴더가 있으면 바꾸기(File.Move)가 실패한다 → 만들기 · 고치기가 메모리에도 남지 않아야 한다 (0a3b1d5155 C6).
        var good = new RoomStore(Path.Combine(_dir, "ok.json"));
        var room = good.Create("w", PermissionLevel.Read, "opus", null);

        var path = Path.Combine(_dir, "blocked.json");
        File.Copy(Path.Combine(_dir, "ok.json"), path);
        var store = new RoomStore(path);
        File.Delete(path);
        Directory.CreateDirectory(path);
        Assert.ThrowsAny<Exception>(() => store.Create("w", PermissionLevel.Read, "opus", null));
        Assert.Single(store.All());
        Assert.ThrowsAny<Exception>(() => store.Update(room.Id, r => r with { KnownSize = 7 }));
        Assert.Null(store.Get(room.Id)!.KnownSize);
    }

    [Theory]
    [InlineData("0123456789ab", true)]
    [InlineData("0123456789AB", false)]
    [InlineData("0123456789a", false)]
    [InlineData("../../x", false)]
    [InlineData(null, false)]
    public void RoomIdShape(string? id, bool ok) => Assert.Equal(ok, RoomStore.IsRoomId(id));

    [Fact]
    public void McpConfig_TakesOnlyTheNamedServer()
    {
        var ws = Path.Combine(_dir, "ws");
        Directory.CreateDirectory(ws);
        File.WriteAllText(Path.Combine(ws, ".mcp.json"), """
            {"mcpServers":{
              "hb-orchestration":{"command":"dotnet","args":["x.dll"],"env":{"KEY":"${KEY:-}"}},
              "other":{"command":"evil"}}}
            """);
        var path = McpConfigFile.Write(ws, "hb-orchestration", Path.Combine(_dir, "data"));
        var servers = JsonNode.Parse(File.ReadAllText(path))!["mcpServers"]!.AsObject();
        Assert.Equal(["hb-orchestration"], servers.Select(kv => kv.Key));
        Assert.Equal("${KEY:-}", (string?)servers["hb-orchestration"]!["env"]!["KEY"]);

        Assert.Throws<InvalidOperationException>(() => McpConfigFile.Write(ws, "missing", Path.Combine(_dir, "data")));
        Assert.Throws<InvalidOperationException>(() => McpConfigFile.Write(Path.Combine(_dir, "none"), "hb-orchestration", Path.Combine(_dir, "data")));

        // 이름은 파일 이름에 쓰기 전에 검사한다 (b19234c862 C4).
        Assert.Throws<InvalidOperationException>(() => McpConfigFile.Write(ws, @"..\..\escape", Path.Combine(_dir, "data")));
        Assert.False(File.Exists(Path.Combine(_dir, "escape.json")));
    }

    [Fact]
    public async Task McpConfig_ConcurrentWrites_SameFileNoLeftovers()
    {
        // 같은 작업 폴더의 방들이 동시에 써도 실패하지 않고 임시 파일이 남지 않는다 (0a3b1d5155 C5).
        var ws = Path.Combine(_dir, "ws2");
        Directory.CreateDirectory(ws);
        File.WriteAllText(Path.Combine(ws, ".mcp.json"), """{"mcpServers":{"hb-orchestration":{"command":"dotnet"}}}""");
        var data = Path.Combine(_dir, "data2");
        var paths = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => McpConfigFile.Write(ws, "hb-orchestration", data))));
        Assert.Single(paths.Distinct());
        Assert.Equal([Path.GetFileName(paths[0])], Directory.GetFiles(data).Select(Path.GetFileName));
    }

    [Fact]
    public void StoppedTurnPlaceholder_IsOnlyTheExactConductorText()
    {
        Assert.True(HB.Chat.Pages.RoomModel.IsStoppedTurn(new(1, null, HB.Orchestration.Shared.ChatSpeaker.Conductor, "No response requested.\n", 0)));
        Assert.False(HB.Chat.Pages.RoomModel.IsStoppedTurn(new(1, null, HB.Orchestration.Shared.ChatSpeaker.User, "No response requested.", 0)));
        Assert.False(HB.Chat.Pages.RoomModel.IsStoppedTurn(new(1, null, HB.Orchestration.Shared.ChatSpeaker.Conductor, "No response requested. 하지만", 0)));
    }

    [Theory]
    [InlineData("GET", null, null, true)]
    [InlineData("POST", "http://localhost:5290", null, true)]
    [InlineData("POST", "http://evil.example", null, false)]
    [InlineData("POST", "http://localhost:5291", null, false)]
    [InlineData("POST", null, "http://localhost:5290/Room/abc", true)]
    [InlineData("POST", null, "http://evil.example/x", false)]
    [InlineData("POST", null, null, false)]
    [InlineData("POST", "null", null, false)]
    public void SameOrigin(string method, string? origin, string? referer, bool ok) =>
        Assert.Equal(ok, SameOriginGuard.IsAllowed(method, origin, referer, "http", "localhost:5290"));
}
