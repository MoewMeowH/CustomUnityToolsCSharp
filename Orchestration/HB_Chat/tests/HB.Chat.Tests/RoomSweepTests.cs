using System.Diagnostics;
using HB.Chat;

namespace HB.Chat.Tests;

/// <summary>주인 없는 파일 쓸기: 방 목록에 없는 방의 것만, 남겨야 할 것은 남긴다.</summary>
public sealed class RoomSweepTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-sweep-" + Guid.NewGuid().ToString("N"));

    /// <summary>방금 만든 파일이 하루 넘은 것이 되는 때.</summary>
    private static DateTimeOffset Later => DateTimeOffset.Now.AddDays(2);

    private string Data => Path.Combine(_dir, "data");
    private string Index => Path.Combine(Data, "rooms.json");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static Room New(RoomStore store) => store.Create("ws", PermissionLevel.Read, "haiku", null);

    /// <summary>목록에 없는 방.</summary>
    private static Room Gone() =>
        new() { Id = RoomStore.NewId(), SessionId = Guid.NewGuid().ToString("D"), Workspace = "ws", Level = PermissionLevel.Read, Model = "haiku", CreatedAt = default };

    private string Put(string name)
    {
        var path = Path.Combine(Data, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        return path;
    }

    private static void AssertAll(bool exists, IEnumerable<string> paths) => Assert.All(paths, p => Assert.True(Path.Exists(p) == exists, p));

    [Fact]
    public void Sweep_RemovesOnlyRoomsNotInList()
    {
        var store = new RoomStore(Index);
        Room alive = New(store), trashed = New(store), gone = Gone();
        store.Update(trashed.Id, r => r with { DeletedAt = DateTimeOffset.Now });
        IReadOnlyList<string> kept = [.. RoomListTests.WriteRoomFiles(Data, alive), .. RoomListTests.WriteRoomFiles(Data, trashed)];
        var orphans = RoomListTests.WriteRoomFiles(Data, gone);

        Assert.Equal(0, RoomFiles.Sweep(Data, store, DateTimeOffset.Now)); // 하루가 안 됐다
        AssertAll(true, orphans);
        Assert.Equal(orphans.Count, RoomFiles.Sweep(Data, store, Later));
        AssertAll(false, orphans);
        AssertAll(true, kept);
        Assert.Equal(2, new RoomStore(Index).All().Count);
    }

    [Fact]
    public void Sweep_KeepsInheritedAttachments_OnlyWhileInherited()
    {
        var store = new RoomStore(Index);
        var gone = Gone();
        var files = RoomListTests.WriteRoomFiles(Data, gone);
        var fork = store.Create("ws", PermissionLevel.Read, "haiku", null, shape: r => r with { AttachFrom = [gone.Id] });

        Assert.Equal(files.Count - 1, RoomFiles.Sweep(Data, store, Later)); // 첨부 폴더만 남는다
        Assert.True(File.Exists(Path.Combine(Data, "attachments", gone.Id, "x.txt")));
        store.Update(fork.Id, r => r with { AttachFrom = [] });
        Assert.Equal(1, RoomFiles.Sweep(Data, store, Later));
    }

    [Fact]
    public void Sweep_LeavesOtherNamesAndPlaces()
    {
        var store = new RoomStore(Index);
        New(store);
        var id = RoomStore.NewId();
        string[] kept =
        [
            Put("attachments/사진/a.png"), Put($"attachments/{id.ToUpperInvariant()}X/a.png"), Put($"attachments/{id}.txt"), Put("room-memo/note.md"), Put($"room-memo/{id}.txt"),
            Put("codex-chat/x.jsonl"), Put($"codex-chat/{id}.jsonl"), Put($"worktrees/{id}/a.txt"), Put($"worktrees/{id}/a.tmp"), Put($"logs/{id}.json"), Put($"{id}.json"),
            Put("mcp-room-x.json"), Put("mcp-servers.json"), Put("limits.json"),
        ];
        Assert.Equal(0, RoomFiles.Sweep(Data, store, Later));
        AssertAll(true, kept);
    }

    [Fact]
    public void Sweep_RemovesUnfinishedWrites()
    {
        var store = new RoomStore(Index);
        var room = New(store);
        string[] unfinished = [Put("rooms.json.0123.tmp"), Put($"room-edits/{room.Id}.json.0123.tmp"), Put("diff-comments/a.tmp"), Put("worktrees/state.json.0123.tmp")];
        var attached = Put($"attachments/{room.Id}/보낸 것.tmp"); // 사용자가 붙인 파일
        Assert.Equal(0, RoomFiles.Sweep(Data, store, DateTimeOffset.Now));
        Assert.Equal(unfinished.Length, RoomFiles.Sweep(Data, store, Later));
        AssertAll(false, unfinished);
        Assert.True(File.Exists(attached));
    }

    [Fact]
    public void Sweep_DoesNotTouchLinks()
    {
        var store = new RoomStore(Index);
        New(store);
        var outside = Path.Combine(_dir, "outside");
        Directory.CreateDirectory(Path.Combine(outside, RoomStore.NewId()));
        File.WriteAllText(Path.Combine(outside, "a.txt"), "x");
        Directory.CreateDirectory(Path.Combine(Data, "attachments"));
        var link = Path.Combine(Data, "attachments", RoomStore.NewId());
        Junction(link, outside);
        Junction(Path.Combine(Data, "browser"), outside); // 폴더째 옮겨 둔 것

        Assert.Equal(0, RoomFiles.Sweep(Data, store, Later));
        Assert.True(Directory.Exists(link));
        Assert.Equal(2, Directory.GetFileSystemEntries(outside).Length);
        Directory.Delete(link); // 링크만 — 안에 링크가 있으면 폴더째 지우기가 실패한다
        Directory.Delete(Path.Combine(Data, "browser"));
    }

    private static void Junction(string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target]) { CreateNoWindow = true, UseShellExecute = false })!;
        p.WaitForExit();
        Assert.True(Directory.Exists(link));
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData(null)] // 파일이 없어짐
    public void Sweep_StopsWhileListIsRestored(string? content)
    {
        var store = new RoomStore(Index);
        New(store);
        var lost = New(store); // 마지막에 만든 방은 직전 상태에 없다
        var files = RoomListTests.WriteRoomFiles(Data, lost);
        if (content is null) File.Delete(Index);
        else File.WriteAllText(Index, content);

        Assert.Equal(0, RoomFiles.Sweep(Data, new RoomStore(Index), Later));
        var again = new RoomStore(Index); // 다시 켠 뒤에도
        New(again);
        Assert.Equal(0, RoomFiles.Sweep(Data, again, Later));
        AssertAll(true, files);

        foreach (var broken in Directory.GetFiles(Data, "rooms.json.broken-*")) File.Delete(broken);
        Assert.Equal(files.Count, RoomFiles.Sweep(Data, new RoomStore(Index), Later));
    }

    /// <summary>방 목록과 직전 저장본이 둘 다 없어지고 방 파일만 남았으면 새 설치가 아니다 — 방을 만들어도 옛 방 파일을 지우지 않는다.</summary>
    [Fact]
    public void Sweep_StopsWhenListIsLost_ButRoomFilesRemain()
    {
        var files = RoomListTests.WriteRoomFiles(Data, Gone());
        for (var start = 0; start < 2; start++) new RoomStore(Index); // 방을 만들기 전에 여러 번 켜도 표시는 하나
        var store = new RoomStore(Index);
        Assert.Null(store.LoadError);
        New(store); // 앱은 그대로 쓸 수 있다
        Assert.True(store.ListLost);
        var again = new RoomStore(Index);
        Assert.NotNull(again.Untrusted);
        Assert.Equal(0, RoomFiles.Sweep(Data, again, Later));
        AssertAll(true, files);

        File.Delete(Assert.Single(Directory.GetFiles(Data, "rooms.json.broken-*"))); // 사람이 확인하고 치웠다
        Assert.Equal(files.Count, RoomFiles.Sweep(Data, new RoomStore(Index), Later));
    }

    [Theory]
    [InlineData("attachments/{0}/a.png", true)]
    [InlineData("room-memo/{0}.md", true)]
    [InlineData("codex-chat/{1}.jsonl", true)]
    [InlineData("attachments/note/a.png", false)] // 방 것이 아니다
    [InlineData("mcp-room-{0}.json", false)] // 실행 때 다시 만드는 것
    [InlineData("limits.json", false)]
    public void ListLost_OnlyWhenRoomFilesRemain(string file, bool lost)
    {
        Put(string.Format(file, RoomStore.NewId(), Guid.NewGuid().ToString("D")));
        var store = new RoomStore(Index);
        Assert.Equal(lost, store.ListLost);
        Assert.Equal(lost, store.Untrusted is not null);
        Assert.Null(store.LoadError);
    }

    /// <summary>되살린 목록은 마지막 저장 앞의 것이다 — 휴지통에서 방금 꺼낸 방이 아직 휴지통에 있는 것으로 보인다.</summary>
    [Fact]
    public void RestoredList_DoesNotPurgeRoomTakenOutOfTrash()
    {
        var store = new RoomStore(Index);
        var room = New(store);
        var files = RoomListTests.WriteRoomFiles(Data, room);
        store.Update(room.Id, r => r with { DeletedAt = DateTimeOffset.Now.AddDays(-31) });
        store.Update(room.Id, r => r with { DeletedAt = null });
        File.WriteAllText(Index, "{ broken");

        var restored = new RoomStore(Index);
        Assert.NotNull(restored.Get(room.Id)!.DeletedAt);
        Assert.Empty(Trash.Purge(restored, Data, DateTimeOffset.Now));
        AssertAll(true, files);
        Assert.Equal([room.Id], Trash.DeleteNow(restored, Data, [room.Id])); // 사람이 직접 비우는 것은 된다
        AssertAll(false, files);
    }

    [Fact]
    public void Sweep_StopsWhenListIsUnreadableOrEmpty()
    {
        var files = RoomListTests.WriteRoomFiles(Data, Gone());
        Assert.Equal(0, RoomFiles.Sweep(Data, new RoomStore(Index), Later)); // 방이 없다
        File.WriteAllText(Index, """{"version":2,"rooms":[]}"""); // 더 새 판
        Assert.Equal(0, RoomFiles.Sweep(Data, new RoomStore(Index), Later));
        AssertAll(true, files);
    }

    [Fact]
    public void Sweep_FinishesWhatDeleteCouldNot()
    {
        var store = new RoomStore(Index);
        New(store);
        var room = New(store);
        var files = RoomListTests.WriteRoomFiles(Data, room);
        store.Update(room.Id, r => r with { DeletedAt = DateTimeOffset.Now });
        var memo = files.Single(f => f.EndsWith(".md"));
        using (new FileStream(memo, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Trash.DeleteNow(store, Data, [room.Id]);
            Assert.True(File.Exists(memo));
            Assert.Equal(0, RoomFiles.Sweep(Data, store, Later)); // 아직 잡혀 있다
        }
        Assert.Equal(1, RoomFiles.Sweep(Data, store, Later));
        AssertAll(false, files);
    }

    [Fact]
    public void ServerConfigs_RemovedAfter30Days_OthersStay()
    {
        var hash = RoomStore.NewId();
        string[] old = [Put($"mcp-hb-orchestration-{hash}.json"), Put($"mcp-aimem-{hash}.json")];
        string[] kept = [Put("mcp-servers.json"), Put($"mcp-room-{hash}.json"), Put($"mcp-terminal-{hash}.json"), Put($"mcp-{hash}.json"), Put("mcp-hb-orchestration.json"), Put("limits.json")];
        Assert.Equal(0, RoomFiles.SweepServerConfigs(Data, DateTimeOffset.Now.AddDays(29)));
        Assert.Equal(old.Length, RoomFiles.SweepServerConfigs(Data, DateTimeOffset.Now.AddDays(31)));
        AssertAll(false, old);
        AssertAll(true, kept);
    }
}
