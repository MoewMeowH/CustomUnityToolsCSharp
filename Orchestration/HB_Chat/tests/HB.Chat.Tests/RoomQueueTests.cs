using System.Threading.Channels;
using HB.Chat;
using Microsoft.Extensions.Options;

namespace HB.Chat.Tests;

/// <summary>기다리는 말 남기기: 앱이 꺼졌다 켜져도 "보내지 못한 말"로 남고, 저절로 가지 않는다. 진짜 claude 대신 TestData/fake-claude.ps1.</summary>
public sealed class RoomQueueTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hbchat-queue-").FullName;
    private readonly ChatOptions _options;
    private readonly RoomStore _store;
    private readonly List<RoomHub> _hubs = [];
    private readonly Room _room;

    public RoomQueueTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "ws"));
        Directory.CreateDirectory(Path.Combine(_dir, "projects"));
        File.WriteAllText(Path.Combine(_dir, "ws", ".mcp.json"), """{"mcpServers":{"hb-orchestration":{"command":"dotnet"}}}""");
        _options = new ChatOptions
        {
            DataDir = Path.Combine(_dir, "data"),
            ClaudeProjectsDir = Path.Combine(_dir, "projects"),
            Workspaces = new(StringComparer.OrdinalIgnoreCase) { ["ws"] = Path.Combine(_dir, "ws") },
        };
        _store = new RoomStore(Path.Combine(_dir, "data", "rooms.json"));
        _room = _store.Create("ws", PermissionLevel.Read, "opus", null);
    }

    public void Dispose()
    {
        foreach (var hub in _hubs) hub.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string QueueFile => Path.Combine(_dir, "data", "room-queue", _room.Id + ".json");

    private RoomQueues Files => new(() => Path.Combine(_dir, "data"));

    private RoomHub Start()
    {
        var script = Path.Combine(AppContext.BaseDirectory, "TestData", "fake-claude.ps1");
        var hub = new RoomHub(_store, new ChatTranscripts(() => Path.Combine(_dir, "projects")), Options.Create(_options))
        {
            Queues = Files,
            ProcessFactory = (_, spec, workspace) => new ProcessSpec("powershell.exe",
                ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, spec.SessionId], workspace),
        };
        _hubs.Add(hub);
        return hub;
    }

    private static async Task<LiveEvent> Until(Channel<LiveEvent> ch, Func<LiveEvent, bool> last)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (var ev in ch.Reader.ReadAllAsync(cts.Token))
            if (last(ev)) return ev;
        throw new InvalidOperationException("알림이 끝남");
    }

    private static IReadOnlyList<QueuedMessage> UnsentOf(RoomHub hub, string roomId)
    {
        var ch = hub.Subscribe(roomId);
        Assert.True(ch.Reader.TryRead(out var first));
        Assert.Equal("snapshot", first.Kind);
        hub.Unsubscribe(roomId, ch);
        return first.Unsent ?? [];
    }

    /// <summary>도는 말 하나 · 기다리는 말 셋(보통 · 요청 창 값 · 총괄 방 글)을 만든다.</summary>
    private async Task<RoomHub> BusyHub()
    {
        var hub = Start();
        var ch = hub.Subscribe(_room.Id);
        Assert.Null(hub.Send(_room.Id, "sleep one"));
        await Until(ch, e => e.Kind == "delta");
        Assert.Null(hub.Send(_room.Id, "hello two"));
        Assert.Null(hub.Send(_room.Id, "hello three", new ModePick("design_main", new Dictionary<string, ModeRowPick> { ["carbon"] = new("neon", "high") }) { Call = new("perf", true) }, interrupt: false));
        Assert.Null(hub.Relay(_room.Id, "네 번째"));
        return hub;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restart_ShowsLeftMessages_WithoutSending(bool closed)
    {
        var first = await BusyHub();
        if (closed) first.Dispose(); // 아니면 갑자기 꺼진 것 — 그때 파일 그대로
        var hub = Start();
        var left = UnsentOf(hub, _room.Id);
        Assert.Equal(["sleep one", "hello two", "hello three"], left.Take(3).Select(m => m.Text));
        Assert.Equal([true, null, null, null], left.Select(m => m.Unsure));
        Assert.Equal([false, false, false, true], left.Select(m => m.FromLead));
        Assert.Equal(("design_main", new ModeRowPick("neon", "high"), new ModeCall("perf", true)), (left[2].Pick!.Mode, left[2].Pick!.Rows["carbon"], left[2].Pick!.Call));
        Assert.Null(left[1].Pick);
        await Task.Delay(300);
        Assert.False(hub.IsBusy(_room.Id));
    }

    [Fact]
    public async Task NewMessages_KeepLeftOnes_SendAndDropRemoveOne()
    {
        (await BusyHub()).Dispose();
        var hub = Start();
        // 방을 열지 않고 바로 보내도 (다른 프로그램 · 옛 화면) 남은 말을 덮지 않는다
        Assert.Null(hub.Send(_room.Id, "hello new"));
        var ch = hub.Subscribe(_room.Id);
        await Until(ch, e => e.Kind == "idle");
        var left = Files.Read(_room.Id)!;
        Assert.Equal(4, left.Count);

        Assert.Null(hub.DropUnsent(_room.Id, left[0].Id));
        Assert.Equal(3, (await Until(ch, e => e.Kind == "queued")).Unsent!.Count);
        Assert.NotNull(hub.DropUnsent(_room.Id, left[0].Id));

        Assert.Null(hub.SendUnsent(_room.Id, left[1].Id));
        var start = await Until(ch, e => e.Kind == "start");
        Assert.Equal(("hello two", 2), (start.Prompt, start.Unsent!.Count));
        await Until(ch, e => e.Kind == "idle");
        Assert.NotNull(hub.SendUnsent(_room.Id, left[1].Id));
        Assert.Equal(left.Skip(2).Select(m => m.Id), Files.Read(_room.Id)!.Select(m => m.Id));

        // 보내지 못했으면 그대로 남는다
        _store.Update(_room.Id, r => r with { DeletedAt = DateTimeOffset.Now });
        Assert.NotNull(hub.SendUnsent(_room.Id, left[2].Id));
        Assert.Equal(left.Skip(2).Select(m => m.Id), UnsentOf(hub, _room.Id).Select(m => m.Id));
        _store.Update(_room.Id, r => r with { DeletedAt = null });

        // 관계가 끊긴 총괄 방 글은 보낼 때 막힌다
        Assert.Null(hub.SendUnsent(_room.Id, left[3].Id));
        Assert.StartsWith("총괄 방 글을 넘기지 않았습니다", (await Until(ch, e => e.Kind == "end")).Text);
        await Until(ch, e => e.Kind == "idle");
        var back = Files.Read(_room.Id)!; // 막힌 글은 목록으로 돌아온다 — 입력칸으로는 가지 않으므로
        Assert.Equal([(left[2].Text, false), (left[3].Text, true)], back.Select(m => (m.Text, m.FromLead)));

        foreach (var m in back) Assert.Null(hub.DropUnsent(_room.Id, m.Id));
        Assert.False(File.Exists(QueueFile)); // 남은 것이 없으면 파일도 없다
    }

    /// <summary>실행을 시작하지 못한 말은 목록과 파일에 남는다 (end의 Unsent). 시작한 말은 남지 않는다.</summary>
    [Fact]
    public async Task BlockedBeforeRun_StaysInListAndFile()
    {
        var room = _store.Create("없는폴더", PermissionLevel.Read, "opus", null);
        var hub = Start();
        var ch = hub.Subscribe(room.Id);
        Assert.Null(hub.Send(room.Id, "막힌 말"));
        var end = await Until(ch, e => e.Kind == "end");
        Assert.Equal(("막힌 말", "막힌 말", null), (end.Prompt, Assert.Single(end.Unsent!).Text, end.Unsent![0].Unsure));
        await Until(ch, e => e.Kind == "idle");
        Assert.Equal(end.Unsent![0].Id, Assert.Single(Files.Read(room.Id)!).Id);
        Assert.Equal(end.Unsent![0].Id, Assert.Single(UnsentOf(Start(), room.Id)).Id);

        var ok = hub.Subscribe(_room.Id);
        Assert.Null(hub.Send(_room.Id, "hello"));
        Assert.Null((await Until(ok, e => e.Kind == "end")).Unsent);
        await Until(ok, e => e.Kind == "idle");
    }

    /// <summary>뺀 말을 파일에서 지우지 못하면 "사라질 수 있다"가 아니라 "다시 보일 수 있다"고 알린다.</summary>
    [Fact]
    public async Task RemovingFails_SaysItMayComeBack()
    {
        var hub = await BusyHub();
        var ch = hub.Subscribe(_room.Id);
        Assert.True(ch.Reader.TryRead(out var now));
        using (new FileStream(QueueFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Null(hub.CancelQueued(_room.Id, now.PendingItems![0].Id));
            Assert.Contains("다시 보일 수 있습니다", (await Until(ch, e => e.Kind == "notice")).Text);
        }
    }

    [Fact]
    public async Task Stop_ClearsWaiting_KeepsUnsent()
    {
        (await BusyHub()).Dispose();
        var hub = Start();
        var ch = hub.Subscribe(_room.Id);
        Assert.Null(hub.Send(_room.Id, "sleep again"));
        await Until(ch, e => e.Kind == "delta");
        Assert.Null(hub.SendUnsent(_room.Id, UnsentOf(hub, _room.Id)[0].Id)); // 답하는 중이면 큐로
        Assert.Equal(["sleep one"], (await Until(ch, e => e.Kind == "queued")).Pending);
        Assert.Equal(5, Files.Read(_room.Id)!.Count);
        hub.Stop(_room.Id);
        await Until(ch, e => e.Kind == "idle");
        Assert.Equal(["hello two", "hello three"], Files.Read(_room.Id)!.Take(2).Select(m => m.Text));
        Assert.Equal(3, Files.Read(_room.Id)!.Count);
    }

    [Fact]
    public async Task Reports_AreNotSaved()
    {
        var sub = _store.Create("ws", PermissionLevel.Read, "opus", "하위", shape: r => r with { IsSub = true, Lead = _room.Id });
        var hub = Start();
        Assert.Null(hub.SaveReport(sub.Id, RoomReportKind.Done, "끝냄"));
        var ch = hub.Subscribe(_room.Id);
        Assert.Null(hub.DeliverReports(_room.Id, force: true));
        await Until(ch, e => e.Kind == "start");
        Assert.False(File.Exists(QueueFile));
        await Until(ch, e => e.Kind == "idle");
    }

    [Fact]
    public async Task UnreadableFile_IsNotOverwritten_BrokenIsMovedAside()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(QueueFile)!);
        File.WriteAllText(QueueFile, """{"version":99,"items":[]}""");
        var hub = Start();
        var ch = hub.Subscribe(_room.Id);
        Assert.Contains("보내지 못한 말을 읽지 못했습니다", (await Until(ch, e => e.Kind == "notice")).Text);
        Assert.Contains("읽지 못했습니다", hub.SendUnsent(_room.Id, "a1"));
        Assert.Contains("읽지 못했습니다", hub.DropUnsent(_room.Id, "a1"));
        Assert.Null(hub.Send(_room.Id, "hello"));
        Assert.Contains("기다리는 말을 파일에 남기지 못했습니다", (await Until(ch, e => e.Kind == "notice")).Text);
        await Until(ch, e => e.Kind == "idle");
        Assert.Contains("99", File.ReadAllText(QueueFile));

        File.WriteAllText(QueueFile, "{깨짐");
        Assert.Empty(UnsentOf(hub, _room.Id));
        Assert.True(File.Exists(QueueFile + ".broken"));
        Assert.False(File.Exists(QueueFile));
    }
}
