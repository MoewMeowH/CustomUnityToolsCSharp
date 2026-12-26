using System.Threading.Channels;
using HB.Chat;
using HB.Orchestration.Shared;
using Microsoft.Extensions.Options;

namespace HB.Chat.Tests;

/// <summary>
/// 마지막 답 되돌리기 · 되살리기 (RoomHub.Undo) — 대화는 TestData/fake-claude.ps1의 'edit', 파일 되돌리기는 TestData/fake-rewind.ps1.
/// </summary>
public sealed class RoomUndoTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-undo-" + Guid.NewGuid().ToString("N"));
    private readonly ChatOptions _options;
    private readonly RoomStore _store;
    private readonly RoomUndo _undo;
    private readonly List<RunSpec> _specs = [];
    private RoomHub _hub;
    /// <summary>fake-rewind.ps1의 -Break.</summary>
    private string _break = "";

    public RoomUndoTests()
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
        _undo = new RoomUndo(() => _options.DataFolder);
        _hub = NewHub();
    }

    private RoomHub NewHub() => new(_store, new ChatTranscripts(() => Path.Combine(_dir, "projects")), Options.Create(_options))
    {
        Log = new ApprovalLog(() => _options.DataFolder),
        ProcessFactory = (_, spec, workspace) =>
        {
            lock (_specs) _specs.Add(spec);
            return Script("fake-claude.ps1", workspace, spec.SessionId, Path.Combine(_dir, "tasks"), Record(spec.SessionId));
        },
        RewindFactory = (room, workspace) => Script("fake-rewind.ps1", workspace, room.SessionId, _dir, Record(room.SessionId), _break),
    };

    private static ProcessSpec Script(string name, string workspace, params string[] args) =>
        new("powershell.exe", ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(AppContext.BaseDirectory, "TestData", name), .. args.Where(a => a != "")], workspace);

    public void Dispose()
    {
        _hub.Dispose();
        ChatApp.DeleteFolder(_dir);
    }

    private string Record(string session) => Path.Combine(_dir, "projects", "F--ws", session + ".jsonl");
    private string History(string session) => Path.Combine(_dir, "file-history", session);
    private string Ws(string name) => Path.Combine(_dir, "ws", name);
    private string? Text(string name) => File.Exists(Ws(name)) ? File.ReadAllText(Ws(name)) : null;
    private Room Now(Room room) => _store.Get(room.Id)!;
    private string[] Said(Room room) =>
        [.. new ChatTranscripts(() => Path.Combine(_dir, "projects")).Read(Now(room).SessionId)?.Entries.Where(e => e.Speaker == ChatSpeaker.User).Select(e => e.Text) ?? []];

    /// <summary>방 하나에 말을 차례로 보내고 답이 끝나기를 기다린다.</summary>
    private async Task<Room> Talk(params string[] said)
    {
        var room = _store.Create("ws", PermissionLevel.Read, "opus", null);
        foreach (var text in said) await Say(room, text);
        return Now(room);
    }

    private async Task Say(Room room, string text)
    {
        var ch = _hub.Subscribe(room.Id);
        Assert.Null(_hub.Send(room.Id, text));
        await Until(ch, e => e.Kind == "end");
        await Idle(room);
    }

    private static async Task Until(Channel<LiveEvent> ch, Func<LiveEvent, bool> last)
    {
        using var cts = new CancellationTokenSource(Wait);
        await foreach (var ev in ch.Reader.ReadAllAsync(cts.Token))
            if (last(ev)) return;
    }

    private async Task Idle(Room room)
    {
        var until = DateTime.UtcNow + Wait;
        while (_hub.IsBusy(room.Id))
        {
            Assert.True(DateTime.UtcNow < until, "방이 풀리지 않음");
            await Task.Delay(20);
        }
    }

    /// <summary>화면처럼: 확인 창 → 되돌리기.</summary>
    private async Task<UndoOutcome> Undo(Room room, bool files = true)
    {
        var (preview, why) = await _hub.PreviewUndoAsync(room.Id);
        Assert.Null(why);
        await Idle(room);
        var (done, error) = await _hub.UndoAsync(room.Id, preview!.Line, files);
        Assert.Null(error);
        await Idle(room);
        return done!;
    }

    private async Task<UndoOutcome> Redo(Room room)
    {
        var (done, error) = await _hub.RedoAsync(room.Id, Now(room).Undone![^1].Id);
        Assert.Null(error);
        await Idle(room);
        return done!;
    }

    // ---- 되돌리기 ----

    [Fact]
    public async Task Undo_CutsTheLastAnswer_AndPutsItsFilesBack()
    {
        var room = await Talk("edit a.txt=one", "edit a.txt=two new.txt=x");
        var before = File.ReadAllBytes(Record(room.SessionId));
        var (preview, _) = await _hub.PreviewUndoAsync(room.Id);
        await Idle(room);
        Assert.Equal((true, 0), (preview!.CanFiles, preview.Commands));
        Assert.Equal(["a.txt", "new.txt"], preview.Files.Order());
        Assert.Empty(preview.Skipped);
        Assert.Equal(("two", "x"), (Text("a.txt"), Text("new.txt"))); // 확인 창은 아무것도 바꾸지 않는다
        Assert.Equal(room.SessionId, Now(room).SessionId);

        var screen = _hub.Subscribe(room.Id);
        var done = await Undo(room);
        Assert.Equal(new UndoOutcome("edit a.txt=two new.txt=x", null), done);
        await Until(screen, e => e.Kind == "reload"); // 열린 화면이 대화를 다시 받는다
        Assert.Equal(("one", null), (Text("a.txt"), Text("new.txt")));
        Assert.Equal(["edit a.txt=one"], Said(room));
        var after = Now(room);
        Assert.NotEqual(room.SessionId, after.SessionId);
        Assert.Equal([room.SessionId], after.PastSessions);
        Assert.Equal((2, 0), (after.Undone![0].Restored, after.Undone[0].Skipped));
        // 원래 기록은 그대로 (claude를 띄우면 CLI가 줄을 덧붙일 뿐)
        Assert.Equal(before, File.ReadAllBytes(Record(room.SessionId))[..before.Length]);

        // 새 말은 새 세션을 이어받고, 되살리기는 끝난다
        await Say(room, "edit a.txt=three");
        lock (_specs) Assert.Equal((after.SessionId, true), (_specs[^1].SessionId, _specs[^1].Resume));
        Assert.Equal(["edit a.txt=one", "edit a.txt=three"], Said(room));
        Assert.Null(Now(room).Undone);
        Assert.Empty(Directory.GetDirectories(Path.Combine(_options.DataFolder, RoomUndo.FolderName, room.Id)));
        Assert.Contains("새 말을 보냈거나", (await _hub.RedoAsync(room.Id, after.Undone[0].Id)).Error);
    }

    [Fact]
    public async Task Undo_FirstAnswer_LeavesAnEmptyRoomThatStartsOver()
    {
        var room = await Talk("edit a.txt=one");
        await Undo(room);
        Assert.Null(Text("a.txt"));
        Assert.Null(Now(room).KnownSize);
        Assert.False(File.Exists(Record(Now(room).SessionId)));
        Assert.Equal("되돌릴 답이 없어요.", (await _hub.PreviewUndoAsync(room.Id)).Error);
        await Idle(room);
        await Say(room, "edit b.txt=x");
        lock (_specs) Assert.False(_specs[^1].Resume);
        Assert.Equal(["edit b.txt=x"], Said(room));
    }

    [Fact]
    public async Task Undo_WithoutFiles_OnlyCutsTheTalk()
    {
        var room = await Talk("edit a.txt=one", "edit a.txt=two");
        await Undo(room, files: false);
        Assert.Equal("two", Text("a.txt"));
        Assert.Equal(["edit a.txt=one"], Said(room));
        Assert.Null(Now(room).Undone![0].Restored);
    }

    /// <summary>답이 끝난 뒤 사용자가 고친 파일은 CLI가 덮어도 제자리에 놓는다.</summary>
    [Fact]
    public async Task Undo_LeavesFilesChangedAfterTheAnswer()
    {
        var room = await Talk("edit a.txt=one b.txt=one", "edit a.txt=two b.txt=two c.txt=two");
        File.WriteAllText(Ws("a.txt"), "내가 고침");
        File.WriteAllText(Ws("c.txt"), "이것도");
        var (preview, _) = await _hub.PreviewUndoAsync(room.Id);
        await Idle(room);
        Assert.Equal(["b.txt"], preview!.Files);
        Assert.Equal(["a.txt", "c.txt"], preview.Skipped.Order());
        await Undo(room);
        Assert.Equal(("내가 고침", "one", "이것도"), (Text("a.txt"), Text("b.txt"), Text("c.txt")));
        Assert.Equal((1, 2), (Now(room).Undone![0].Restored, Now(room).Undone![0].Skipped));
    }

    /// <summary>지문이 없는 파일(이 기능이 생기기 전 · 지문 파일을 못 읽음)은 누가 고쳤는지 몰라 건드리지 않는다.</summary>
    [Fact]
    public async Task Undo_WithoutMarks_TouchesNoFile()
    {
        var room = await Talk("edit a.txt=one", "edit a.txt=two");
        File.Delete(Path.Combine(_options.DataFolder, RoomUndo.FolderName, room.Id, "marks.json"));
        await Undo(room);
        Assert.Equal("two", Text("a.txt"));
        Assert.Equal((0, 1), (Now(room).Undone![0].Restored, Now(room).Undone![0].Skipped));
    }

    [Fact]
    public async Task Undo_WithoutCopies_SaysWhy_AndCanStillCutTheTalk()
    {
        var room = await Talk("edit a.txt=one", "edit a.txt=two");
        Directory.Delete(History(room.SessionId), recursive: true);
        var (preview, _) = await _hub.PreviewUndoAsync(room.Id);
        await Idle(room);
        Assert.False(preview!.CanFiles);
        Assert.Contains("파일 사본이 없어요", preview.WhyNoFiles);
        var (_, error) = await _hub.UndoAsync(room.Id, preview.Line, files: true);
        Assert.Contains("파일 사본이 없어요", error);
        await Idle(room);
        Assert.Equal(room.SessionId, Now(room).SessionId);
        await Undo(room, files: false);
        Assert.Equal(["edit a.txt=one"], Said(room));
    }

    /// <summary>CLI는 못 쓴 파일이 있어도 성공이라고 한다 — 한 번 더 물어 알리고, 되살릴 때 돌린 것으로 치지 않는다.</summary>
    [Fact]
    public async Task Undo_ReportsFilesTheCliCouldNotWrite()
    {
        var room = await Talk("edit a.txt=one b.txt=one", "edit a.txt=two b.txt=two");
        File.SetAttributes(Ws("a.txt"), FileAttributes.ReadOnly);
        var done = await Undo(room);
        Assert.Contains("a.txt", done.Warning);
        Assert.DoesNotContain("b.txt", done.Warning);
        Assert.Equal(("two", "one"), (Text("a.txt"), Text("b.txt")));
        Assert.Equal((1, 1), (Now(room).Undone![0].Restored, Now(room).Undone![0].Skipped));
    }

    /// <summary>돌리다가 CLI가 실패하면 이미 바뀐 파일까지 제자리로 놓고 방은 그대로다.</summary>
    [Theory]
    [InlineData("fail", "disk full")]
    [InlineData("silent", "no such session")]
    public async Task Undo_WhenTheCliFails_ChangesNothing(string how, string said)
    {
        var room = await Talk("edit a.txt=one", "edit a.txt=two new.txt=x");
        var (preview, _) = await _hub.PreviewUndoAsync(room.Id);
        await Idle(room);
        _break = how;
        var (done, error) = await _hub.UndoAsync(room.Id, preview!.Line, files: true);
        await Idle(room);
        Assert.Null(done);
        Assert.Contains(said, error);
        Assert.Equal(("two", "x"), (Text("a.txt"), Text("new.txt")));
        var same = Now(room);
        Assert.Equal(room.SessionId, same.SessionId);
        Assert.Null(same.Undone);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Record(room.SessionId))!)); // 만들던 새 세션도 없다
        Assert.Single(Directory.GetDirectories(Path.Combine(_dir, "file-history")));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_options.DataFolder, RoomUndo.FolderName, room.Id)));
        // 그 뒤 다시 하면 된다
        _break = "";
        await Undo(room);
        Assert.Equal(("one", null), (Text("a.txt"), Text("new.txt")));
    }

    // ---- 되살리기 ----

    [Fact]
    public async Task UndoTwice_ThenRedoTwice_ComesBackStepByStep()
    {
        var room = await Talk("edit a.txt=one", "edit a.txt=two", "edit a.txt=three");
        await Undo(room);
        Assert.Equal("two", Text("a.txt"));
        await Undo(room);
        Assert.Equal("one", Text("a.txt"));
        Assert.Equal(["edit a.txt=one"], Said(room));
        Assert.Equal(2, Now(room).Undone!.Count);

        Assert.Null((await Redo(room)).Warning);
        Assert.Equal("two", Text("a.txt"));
        Assert.Equal(["edit a.txt=one", "edit a.txt=two"], Said(room));
        await Redo(room);
        Assert.Equal("three", Text("a.txt"));
        var back = Now(room);
        Assert.Equal((room.SessionId, null, null, null), (back.SessionId, back.Undone, back.Hidden, back.PastSessions));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Record(room.SessionId))!)); // 복사본은 치웠다

        // 되살린 답을 다시 되돌릴 수 있다 — 지문도 돌아왔다
        await Undo(room);
        Assert.Equal("two", Text("a.txt"));
        Assert.Equal(1, Now(room).Undone![0].Restored);
    }

    [Fact]
    public async Task Undo_KeepsTheTodoListFromBeforeTheAnswer()
    {
        var room = await Talk("edit todo:1=one todo:2=two", "edit todo:1=changed todo:3=three", "edit");
        string[] Todo() => [.. Steps.Read(_options.TasksRoot, Now(room).SessionId).Select(s => $"{s.Id} {s.Subject}")];
        await Undo(room); // 할 일을 건드리지 않은 답 — 지금 목록 그대로
        Assert.Equal(["1 changed", "2 two", "3 three"], Todo());
        var screen = _hub.Subscribe(room.Id);
        await Undo(room);
        Assert.Equal(["1 one", "2 two"], Todo());
        await Until(screen, e => e.Kind == "steps" && e.Steps?.Count == 2);
        var copy = Now(room).SessionId;
        await Undo(room);
        Assert.Empty(Todo());

        await Redo(room);
        Assert.Equal(["1 one", "2 two"], Todo());
        await Redo(room);
        await Redo(room);
        Assert.Equal(["1 changed", "2 two", "3 three"], Todo());
        Assert.False(Directory.Exists(Path.Combine(_options.TasksRoot!, copy)));
    }

    [Fact]
    public async Task Redo_LeavesFilesChangedAfterTheUndo()
    {
        var room = await Talk("edit a.txt=one b.txt=one", "edit a.txt=two b.txt=two");
        await Undo(room);
        File.WriteAllText(Ws("a.txt"), "내가 고침");
        var done = await Redo(room);
        Assert.Contains("a.txt", done.Warning);
        Assert.Equal(("내가 고침", "two"), (Text("a.txt"), Text("b.txt")));
        Assert.Equal(room.SessionId, Now(room).SessionId);
    }

    [Fact]
    public async Task Redo_AfterTalkInTheNewSession_IsRefused()
    {
        var room = await Talk("edit a.txt=one", "edit a.txt=two");
        await Undo(room);
        // 다른 곳(터미널)에서 이어서 말한 경우 — 방 색인에는 되돌리기가 남아 있다
        File.AppendAllText(Record(Now(room).SessionId), ChatApp.User("다른 곳에서", 0) + "\n");
        _store.Update(room.Id, r => r with { KnownSize = new FileInfo(Record(r.SessionId)).Length });
        Assert.Contains("새 말이 있어서", (await _hub.RedoAsync(room.Id, Now(room).Undone![0].Id)).Error);
        Assert.Equal("one", Text("a.txt"));
    }

    // ---- 거절 ----

    [Fact]
    public async Task Refuses_WhileAnswering_AndMessagesSentMeanwhileWait()
    {
        var room = await Talk("edit a.txt=one");
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "sleep");
        await Until(ch, e => e.Kind == "start");
        Assert.Contains("답하는 중", (await _hub.UndoAsync(room.Id, 1, files: true)).Error);
        _hub.Stop(room.Id);
        await Idle(room);

        // 되돌리는 동안 온 말은 끝난 뒤에 간다
        ch = _hub.Subscribe(room.Id);
        var preview = _hub.PreviewUndoAsync(room.Id);
        Assert.Null(_hub.Send(room.Id, "edit b.txt=late"));
        Assert.Null((await preview).Error);
        await Until(ch, e => e.Kind == "end");
        Assert.Equal("late", Text("b.txt"));
    }

    [Fact]
    public async Task Refuses_WithBackgroundTask_Trash_Codex_OutsideChange_AndStaleLine()
    {
        var room = await Talk("edit a.txt=one");
        Assert.Contains("대화가 바뀌었어요", (await _hub.UndoAsync(room.Id, 99, files: true)).Error);
        await Idle(room);
        File.AppendAllText(Record(room.SessionId), ChatApp.User("다른 곳에서", 0) + "\n");
        Assert.Contains("이 앱 밖에서", (await _hub.PreviewUndoAsync(room.Id)).Error);
        await Idle(room);
        _store.Update(room.Id, r => r with { DeletedAt = DateTimeOffset.Now });
        Assert.Contains("휴지통", (await _hub.PreviewUndoAsync(room.Id)).Error);
        Assert.Contains("없는 방", (await _hub.PreviewUndoAsync("0123456789ab")).Error);

        var codex = _store.Create("ws", PermissionLevel.Read, "opus", null);
        _store.Update(codex.Id, r => r with { Engine = RoomEngines.Codex });
        Assert.Contains("Codex", (await _hub.PreviewUndoAsync(codex.Id)).Error);

        var busy = _store.Create("ws", PermissionLevel.Command, "opus", null);
        var ch = _hub.Subscribe(busy.Id);
        _hub.Send(busy.Id, "bghang");
        await Until(ch, e => e.Kind == "end");
        await Idle(busy);
        Assert.Contains("백그라운드 작업", (await _hub.PreviewUndoAsync(busy.Id)).Error);
        Assert.Equal("one", Text("a.txt"));
    }

    // ---- 도중에 꺼진 앱 · 치우기 ----

    [Fact]
    public async Task Recover_PutsFilesBack_WhenTheAppDiedMidway()
    {
        var room = await Talk("edit a.txt=one b.txt=one", "edit a.txt=two b.txt=two");
        // 새 세션을 만들고 파일을 뜬 뒤 CLI가 파일을 돌리던 중에 꺼진 모양
        var half = Guid.NewGuid().ToString("D");
        File.WriteAllText(Record(half), "{}\n");
        var step = _undo.Begin(room.Id, half, [Ws("a.txt"), Ws("b.txt"), Ws("none.txt")], []);
        File.WriteAllText(Ws("a.txt"), "one");
        File.WriteAllText(Ws("none.txt"), "생김");
        File.WriteAllText(Ws("b.txt"), "앱이 꺼진 사이 내가 고침");
        File.SetLastWriteTimeUtc(Ws("b.txt"), DateTime.UtcNow.AddMinutes(10));

        _hub.Dispose();
        _hub = NewHub();
        _hub.RecoverUndo();
        Assert.Equal(("two", null, "앱이 꺼진 사이 내가 고침"), (Text("a.txt"), Text("none.txt"), Text("b.txt")));
        Assert.False(File.Exists(Record(half)));
        Assert.Null(_undo.Step(room.Id, step.Id));
        Assert.Equal(room.SessionId, Now(room).SessionId);
        string? note = null;
        await Until(_hub.Subscribe(room.Id), e => e.Kind == "notice" && (note = e.Text) is not null);
        Assert.Contains("되돌리던 중", note);
        Assert.Contains("b.txt", note);
        // 한 번만 한다
        File.WriteAllText(Ws("a.txt"), "그 뒤");
        _hub.RecoverUndo();
        Assert.Equal("그 뒤", Text("a.txt"));
    }

    /// <summary>끝난 되돌리기의 표시만 남았으면(못 지움) 파일을 건드리지 않는다 — 새 말을 보낸 뒤에도.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recover_LeavesFinishedUndoAlone(bool thenSaid)
    {
        var room = await Talk("edit a.txt=one", "edit a.txt=two");
        await Undo(room);
        var folder = Path.Combine(_options.DataFolder, RoomUndo.FolderName, room.Id);
        File.WriteAllText(Path.Combine(folder, "doing.json"), $$"""{"id":"{{Now(room).Undone![0].Id}}","at":"{{DateTimeOffset.Now:O}}"}""");
        if (thenSaid) await Say(room, "edit b.txt=x");
        _hub.Dispose();
        _hub = NewHub();
        _hub.RecoverUndo();
        Assert.Equal("one", Text("a.txt"));
        Assert.False(File.Exists(Path.Combine(folder, "doing.json")));
    }

    [Fact]
    public void Marks_KeepTheLatestTurns()
    {
        for (var i = 0; i < RoomUndo.Keep + 5; i++) _undo.AddMark("0123456789ab", new(DateTimeOffset.UnixEpoch.AddMinutes(i), [], i));
        var marks = _undo.Marks("0123456789ab");
        Assert.Equal((RoomUndo.Keep, 5), (marks.Count, marks[0].Commands));
    }

    [Fact]
    public void Begin_WhenAFileCannotBeRead_LeavesNothing()
    {
        File.WriteAllText(Ws("a.txt"), "x");
        using (new FileStream(Ws("a.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Contains("a.txt", Assert.Throws<IOException>(() => _undo.Begin("0123456789ab", "s", [Ws("a.txt")], [])).Message);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_options.DataFolder, RoomUndo.FolderName, "0123456789ab")));
    }
}
