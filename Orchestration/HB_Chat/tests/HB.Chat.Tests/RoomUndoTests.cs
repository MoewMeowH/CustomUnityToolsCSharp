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

    private RoomHub NewHub(Func<Room, string, ProcessSpec>? rewind = null) => new(_store, new ChatTranscripts(() => Path.Combine(_dir, "projects")), Options.Create(_options))
    {
        Log = new ApprovalLog(() => _options.DataFolder),
        ProcessFactory = (_, spec, workspace) =>
        {
            lock (_specs) _specs.Add(spec);
            return Script("fake-claude.ps1", workspace, spec.SessionId, Path.Combine(_dir, "tasks"), Record(spec.SessionId));
        },
        RewindFactory = rewind ?? ((room, workspace) => Script("fake-rewind.ps1", workspace, room.SessionId, _dir, Record(room.SessionId), _break)),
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
    private string UndoFolder(Room room) => Path.Combine(_options.DataFolder, RoomUndo.FolderName, room.Id);

    /// <summary>앱을 껐다 켠다. 그때 방에 뜬 알림 (없으면 null).</summary>
    private string? Restart(Room room)
    {
        _hub.Dispose();
        _hub = NewHub();
        _hub.RecoverUndo();
        string? note = null;
        var ch = _hub.Subscribe(room.Id); // 붙으면 떠 있던 알림을 바로 준다
        while (ch.Reader.TryRead(out var ev)) if (ev.Kind == "notice") note = ev.Text;
        return note;
    }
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
        var (done, error) = await _hub.UndoAsync(room.Id, preview!.Ask, files);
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
        Assert.Equal(new UndoOutcome(Assert.Single(Now(room).Undone!).Id, "edit a.txt=two new.txt=x", null), done);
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

    /// <summary>걷어낼 답이 쓴 지문이 없으면, 지금 내용이 더 앞 답의 지문과 같아도 누가 쓴 것인지 모른다.</summary>
    [Fact]
    public async Task Undo_DoesNotTrustMarksOfEarlierAnswers()
    {
        var room = await Talk("edit a.txt=one", "edit a.txt=two", "edit a.txt=one");
        var file = Path.Combine(UndoFolder(room), "marks.json");
        var marks = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsArray();
        foreach (var mark in marks.Skip(1)) mark!["files"] = new System.Text.Json.Nodes.JsonArray();
        File.WriteAllText(file, marks.ToJsonString());
        await Undo(room);
        Assert.Equal("one", Text("a.txt"));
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
        var (_, error) = await _hub.UndoAsync(room.Id, preview.Ask, files: true);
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
        var (done, error) = await _hub.UndoAsync(room.Id, preview!.Ask, files: true);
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

    /// <summary>다른 프로그램이 잡은 파일은 CLI가 비워 놓고도 성공이라고 한다 (2.1.355 실측) — 떠 둔 내용을 다시 넣는다.</summary>
    [Fact]
    public async Task Undo_RestoresFilesTheCliLeftEmpty()
    {
        var room = await Talk("edit a.txt=one", "edit a.txt=two");
        _break = "empty";
        var done = await Undo(room);
        Assert.Contains("a.txt", done.Warning);
        Assert.Equal("two", Text("a.txt"));
    }

    /// <summary>링크를 거치는 파일은 열어 보지도 돌리지도 않는다 — 대화만 되돌릴 수 있다.</summary>
    [Fact]
    public async Task Undo_RefusesFilesThroughLinks()
    {
        var outside = Directory.CreateDirectory(Path.Combine(_dir, "outside")).FullName;
        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", Ws("link"), outside]) { CreateNoWindow = true, UseShellExecute = false })!) p.WaitForExit();
        var room = await Talk("edit a.txt=one", "edit a.txt=two link/b.txt=two");
        Assert.DoesNotContain("b.txt", File.ReadAllText(Path.Combine(UndoFolder(room), "marks.json")));
        var (preview, _) = await _hub.PreviewUndoAsync(room.Id);
        await Idle(room);
        Assert.False(preview!.CanFiles);
        Assert.Contains("b.txt", preview.WhyNoFiles);
        Assert.Contains("b.txt", (await _hub.UndoAsync(room.Id, preview.Ask, files: true)).Error);
        await Idle(room);
        Assert.Equal(("two", "two"), (Text("a.txt"), File.ReadAllText(Path.Combine(outside, "b.txt"))));
        await Undo(room, files: false);
        Assert.Equal(["edit a.txt=one"], Said(room));
    }

    /// <summary>claude를 띄우지 못해도 대화만은 되돌릴 수 있다.</summary>
    [Fact]
    public async Task Undo_WithoutAWorkingCli_CanStillCutTheTalk()
    {
        var room = await Talk("edit a.txt=one", "edit a.txt=two");
        _hub.Dispose();
        _hub = NewHub((_, workspace) => new ProcessSpec(Path.Combine(_dir, "no-such-claude.exe"), [], workspace));
        var (preview, why) = await _hub.PreviewUndoAsync(room.Id);
        await Idle(room);
        Assert.Null(why);
        Assert.False(preview!.CanFiles);
        Assert.NotNull(preview.WhyNoFiles);
        await Undo(room, files: false);
        Assert.Equal(["edit a.txt=one"], Said(room));
    }

    /// <summary>기록 모양이 바뀌어 옮기지 못하면 까닭을 답한다.</summary>
    [Fact]
    public async Task Undo_WhenTheRecordCannotBeCopied_SaysWhy()
    {
        var room = await Talk("edit a.txt=one", "edit a.txt=two");
        File.WriteAllText(Record(room.SessionId), File.ReadAllText(Record(room.SessionId)).Replace("\"sessionId\":\"", "\"sessionId\": \""));
        _store.Update(room.Id, r => r with { KnownSize = new FileInfo(Record(r.SessionId)).Length });
        var (preview, _) = await _hub.PreviewUndoAsync(room.Id);
        await Idle(room);
        Assert.Contains("기록 모양이 바뀐", (await _hub.UndoAsync(room.Id, preview!.Ask, files: true)).Error);
        await Idle(room);
        Assert.Equal((room.SessionId, "two"), (Now(room).SessionId, Text("a.txt")));
    }

    /// <summary>걷어낸 말에서 앱이 붙인 것은 빼고, 돌려놓지 못한 것은 알린다.</summary>
    [Fact]
    public async Task Undo_HandsBackOnlyWhatTheUserWrote()
    {
        var room = await Talk("edit a.txt=one", "edit");
        string Last(string said) => File.ReadAllText(Record(Now(room).SessionId)).Replace("\"content\":\"edit\"", "\"content\":" + System.Text.Json.JsonSerializer.Serialize(said));
        File.WriteAllText(Record(room.SessionId), Last("[외부 요청] mode=review_main · kind=perf\n이 파일 봐 줘\n[첨부] C:\\x\\a.png\n[첨부] C:\\x\\b.png"));
        _store.Update(room.Id, r => r with { KnownSize = new FileInfo(Record(r.SessionId)).Length });
        var done = await Undo(room, files: false);
        Assert.Equal("이 파일 봐 줘", done.Prompt);
        Assert.Contains("첨부 2개", done.Warning);
        Assert.Contains("요청 창", done.Warning);
    }

    /// <summary>보낸 말이 기록되지 않고 실패했으면 아직 되살릴 수 있다.</summary>
    [Fact]
    public async Task Redo_SurvivesAMessageThatNeverStarted()
    {
        var room = await Talk("edit a.txt=one", "edit a.txt=two");
        await Undo(room);
        await Say(room, "fail");
        Assert.NotNull(Now(room).Undone);
        await Redo(room);
        Assert.Equal("two", Text("a.txt"));
        Assert.Equal(["edit a.txt=one", "edit a.txt=two"], Said(room));
    }

    /// <summary>이어서 되돌리며 만든 중간 복사본은 새 말이 기록되면 치운다 — 거기 있던 말은 앞 기록에 다 있다.</summary>
    [Fact]
    public async Task NewWords_ClearTheCopiesInBetween()
    {
        var room = await Talk("edit a.txt=one", "edit a.txt=two", "edit a.txt=three");
        await Undo(room);
        var between = Now(room).SessionId;
        await Undo(room);
        Assert.True(File.Exists(Record(between)));
        await Say(room, "edit b.txt=x");
        Assert.Equal([room.SessionId], Now(room).PastSessions);
        Assert.False(File.Exists(Record(between)));
        Assert.False(Directory.Exists(History(between)));
        Assert.True(File.Exists(Record(room.SessionId)));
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

        var step = Now(room).Undone![^1].Id;
        Assert.Equal(new UndoOutcome(step, null, null), await Redo(room)); // 되살린 되돌리기를 알려 준다 — 화면이 그때 입력칸에 넣은 말을 비우게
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
        // 첫 답이 바꾼 것을 모르더라도 (지문을 못 남김) 남는 대화가 없으면 할 일도 없다
        var marks = Path.Combine(UndoFolder(room), "marks.json");
        File.Move(marks, marks + ".off");
        await Undo(room);
        Assert.Empty(Todo());
        File.Move(marks + ".off", marks, overwrite: true);

        await Redo(room);
        Assert.Equal(["1 one", "2 two"], Todo());
        await Redo(room);
        await Redo(room);
        Assert.Equal(["1 changed", "2 two", "3 three"], Todo());
        Assert.False(Directory.Exists(Path.Combine(_options.TasksRoot!, copy)));
    }

    /// <summary>자동 턴은 시작한 것을 늦게 안다 — 그때 이미 바뀐 목록을 답 전의 것으로 치지 않는다.</summary>
    [Fact]
    public async Task Undo_KeepsTheTodoListFromBeforeAnAutomaticTurn()
    {
        var room = await Talk("edit todo:1=one");
        var ch = _hub.Subscribe(room.Id);
        Assert.Null(_hub.Send(room.Id, "bgtodo"));
        await Until(ch, e => e.Kind == "end");
        await Until(ch, e => e.Kind == "end");
        await Idle(room);
        Assert.Equal("changed", Steps.Read(_options.TasksRoot, Now(room).SessionId).Single().Subject);
        await Undo(room, files: false);
        Assert.Equal("one", Steps.Read(_options.TasksRoot, Now(room).SessionId).Single().Subject);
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

    /// <summary>파일이나 떠 둔 자료가 잠겨 있으면 아무것도 바꾸기 전에 거절한다.</summary>
    [Fact]
    public async Task Redo_WhileSomethingIsLocked_ChangesNothing()
    {
        var room = await Talk("edit a.txt=one b.txt=one", "edit a.txt=two b.txt=two");
        await Undo(room);
        foreach (var locked in new[] { Ws("b.txt"), Path.Combine(UndoFolder(room), Now(room).Undone![0].Id, "step.json") })
        {
            using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.NotNull((await _hub.RedoAsync(room.Id, Now(room).Undone![0].Id)).Error);
            await Idle(room);
            Assert.Equal(("one", "one"), (Text("a.txt"), Text("b.txt")));
            Assert.Single(Now(room).Undone!);
        }
        Assert.Null((await Redo(room)).Warning);
        Assert.Equal(("two", "two"), (Text("a.txt"), Text("b.txt")));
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
        Assert.Contains("답하는 중", (await _hub.UndoAsync(room.Id, "", files: true)).Error);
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
        Assert.Contains("대화가 바뀌었어요", (await _hub.UndoAsync(room.Id, Guid.NewGuid().ToString(), files: true)).Error);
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

    /// <summary>앱이 되돌리던 중에 꺼졌으면 CLI가 돌려놓은 파일만 제자리로 — 그 뒤 바로라도 사용자가 쓴 것은 덮지도 지우지도 않는다.</summary>
    [Fact]
    public async Task Recover_PutsBackOnlyWhatTheCliWrote()
    {
        var room = await Talk("edit a.txt=one b.txt=one gone.txt=one", "edit a.txt=two b.txt=two gone.txt=two");
        File.WriteAllText(Ws("lock.txt"), "잠겼던 것");
        // 새 세션을 만들고 파일을 뜬 뒤 CLI가 파일을 돌리던 중에 꺼진 모양
        var half = Guid.NewGuid().ToString("D");
        File.WriteAllText(Record(half), "{}\n");
        File.Delete(Ws("gone.txt"));
        var step = _undo.Begin(room.Id, half, [.. new[] { "a.txt", "b.txt", "gone.txt", "mine.txt", "lock.txt" }.Select(Ws)], []);
        File.WriteAllText(Ws("a.txt"), "one");
        File.SetLastWriteTimeUtc(Ws("a.txt"), DateTime.UtcNow.AddMinutes(10));
        File.WriteAllText(Ws("gone.txt"), "one");
        File.WriteAllText(Ws("lock.txt"), "");
        File.WriteAllText(Ws("b.txt"), "앱이 꺼진 사이 내가 고침");
        File.WriteAllText(Ws("mine.txt"), "내가 만듦");

        var note = Restart(room);
        Assert.Equal(("two", null, "잠겼던 것"), (Text("a.txt"), Text("gone.txt"), Text("lock.txt")));
        Assert.Equal(("앱이 꺼진 사이 내가 고침", "내가 만듦"), (Text("b.txt"), Text("mine.txt")));
        Assert.False(File.Exists(Record(half)));
        Assert.Null(_undo.Step(room.Id, step.Id));
        Assert.Equal(room.SessionId, Now(room).SessionId);
        Assert.Contains("되돌리던 중", note);
        Assert.Contains("b.txt", note);
        Assert.Contains("mine.txt", note);
        Assert.Equal("two", File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(UndoFolder(room), "kept"))))); // b.txt의 되돌리기 전 내용
        // 한 번만 한다
        File.WriteAllText(Ws("a.txt"), "그 뒤");
        _hub.RecoverUndo();
        Assert.Equal("그 뒤", Text("a.txt"));
    }

    /// <summary>되살리던 중에 꺼졌으면: 방을 바꾸기 전이면 그대로 두고, 바꾼 뒤면 남은 파일을 마저 놓는다.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recover_FinishesARedo_OnlyWhenTheRoomAlreadyMoved(bool moved)
    {
        var room = await Talk("edit a.txt=one b.txt=one", "edit a.txt=two b.txt=two");
        await Undo(room);
        var undone = Now(room);
        var copy = undone.SessionId;
        File.WriteAllText(Path.Combine(UndoFolder(room), "doing.json"), $$"""{"id":"{{undone.Undone![0].Id}}","redo":true}""");
        if (moved) _store.Update(room.Id, r => r with { SessionId = room.SessionId, KnownSize = undone.Undone[0].KnownSize, Undone = null, Hidden = null, PastSessions = null });
        File.WriteAllText(Ws("b.txt"), "내가 고침");
        var note = Restart(room);
        Assert.Equal((moved ? "two" : "one", "내가 고침"), (Text("a.txt"), Text("b.txt")));
        Assert.False(File.Exists(Path.Combine(UndoFolder(room), "doing.json")));
        Assert.Equal(!moved, File.Exists(Record(copy)));
        if (!moved)
        {
            Assert.Null(note);
            await Redo(room);
            Assert.Equal("two", Text("a.txt"));
            return;
        }
        Assert.Contains("b.txt", note);
        await Undo(room); // 지문도 돌아왔다
        Assert.Equal("one", Text("a.txt"));
    }

    /// <summary>앞서 되돌리다 만 것이 남았으면 그것부터 — 아직 못 놓으면 새로 되돌리지 않는다.</summary>
    [Fact]
    public async Task Undo_FirstFinishesWhatWasLeftHalfway()
    {
        var room = await Talk("edit a.txt=one b.txt=one", "edit a.txt=two b.txt=two");
        _undo.Begin(room.Id, Guid.NewGuid().ToString("D"), [Ws("a.txt"), Ws("b.txt")], []);
        File.WriteAllText(Ws("a.txt"), "one");
        using (new FileStream(Ws("a.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Contains("a.txt", (await _hub.UndoAsync(room.Id, "", files: true)).Error);
            await Idle(room);
        }
        var (preview, _) = await _hub.PreviewUndoAsync(room.Id);
        await Idle(room);
        Assert.Equal(["a.txt", "b.txt"], preview!.Files.Order());
        Assert.Equal("two", Text("a.txt"));
        await Undo(room);
        Assert.Equal(("one", "one"), (Text("a.txt"), Text("b.txt")));
    }

    /// <summary>자료가 깨졌거나 누가 바꿔 놓았으면 그 경로로 읽거나 지우지 않고, 다른 방은 이어서 본다.</summary>
    [Fact]
    public async Task Recover_IgnoresStepsThatAreNotItsOwn()
    {
        var room = await Talk("edit a.txt=one", "edit a.txt=two");
        var other = await Talk("edit c.txt=one", "edit c.txt=two");
        var step = _undo.Begin(room.Id, Guid.NewGuid().ToString("D"), [Ws("a.txt")], []);
        File.WriteAllText(Path.Combine(_dir, "secret.txt"), "비밀");
        Directory.CreateDirectory(Path.Combine(_dir, "projects", "keep"));
        File.WriteAllText(Path.Combine(UndoFolder(room), step.Id, "step.json"),
            $$"""{"id":"{{step.Id}}","session":"..\\projects\\keep","files":[{"path":{{System.Text.Json.JsonSerializer.Serialize(Ws("a.txt"))}},"copy":"..\\..\\..\\..\\secret.txt"}],"marks":[]}""");
        File.WriteAllText(Ws("a.txt"), "one");
        _undo.Begin(other.Id, Guid.NewGuid().ToString("D"), [Ws("c.txt")], []);
        File.WriteAllText(Ws("c.txt"), "one");
        Assert.NotNull(Restart(room));
        Assert.Equal("two", Text("c.txt"));
        Assert.Equal("one", Text("a.txt"));
        Assert.True(Directory.Exists(Path.Combine(_dir, "projects", "keep")));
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
        var (id, copy) = (Now(room).Undone![0].Id, Now(room).SessionId);
        var step = File.ReadAllText(Path.Combine(folder, id, "step.json"));
        if (thenSaid) await Say(room, "edit b.txt=x");
        Directory.CreateDirectory(Path.Combine(folder, id));
        File.WriteAllText(Path.Combine(folder, id, "0.bin"), "two");
        File.WriteAllText(Path.Combine(folder, id, "step.json"), step); // 떠 둔 것까지 못 지운 채
        File.WriteAllText(Path.Combine(folder, "doing.json"), $$"""{"id":"{{id}}"}""");
        Assert.Null(Restart(room));
        Assert.Equal("one", Text("a.txt"));
        Assert.True(File.Exists(Record(copy)));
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
