using System.Text.RegularExpressions;
using HB.Orchestration.Shared;

namespace HB.Chat;

/// <summary>되돌리기 확인 창에 보일 것. Ask는 걷어낼 사용자 말의 uuid (되돌리기를 부를 때 그대로 돌려준다). CanFiles가 false면 WhyNoFiles가 까닭.</summary>
public sealed record UndoPreview(string Ask, bool CanFiles, string? WhyNoFiles, IReadOnlyList<string> Files, IReadOnlyList<string> Skipped,
    IReadOnlyList<string> AgentFiles, int Commands);

/// <summary>
/// 되돌리기 · 되살리기 결과. Prompt는 걷어낸 (되살리기면 다시 가져온) 사용자 말 — 입력칸에 돌려놓을 (그대로 있으면 비울) 글이고 앱이 전한 글이면 null.
/// Warning은 못 돌린 것 알림.
/// </summary>
public sealed record UndoOutcome(string? Prompt, string? Warning);

/// <summary>
/// 마지막 답 되돌리기 · 되살리기. 원래 세션 기록은 고치지 않는다 — 걷어낼 사용자 말 앞까지를 새 세션으로 옮기고 방이 그쪽을 쓴다 (<see cref="TranscriptCut"/>).
/// 파일은 CLI가 둔 사본으로 돌리되 (<see cref="FileRewind"/>), 답이 끝난 뒤 바뀐 파일은 건드리지 않는다.
/// </summary>
public sealed partial class RoomHub
{
    private readonly RoomUndo _undo;

    /// <summary>파일 되돌리기용 claude 실행을 바꿀 때 (시험: 가짜 claude). 받는 것은 방과 작업 폴더.</summary>
    internal Func<Room, string, ProcessSpec>? RewindFactory { get; init; }

    // ---- 턴마다 고친 파일의 지문 ----

    private static void NoteTurnTools(Live live, IReadOnlyList<ToolUse> tools, bool agent)
    {
        lock (live.Gate)
            foreach (var tool in tools)
            {
                if (tool.Name is "Bash" or "PowerShell") live.TurnCommands++;
                if (tool.Path is not { } path || FullPath(path) is not { } full) continue;
                live.TurnFiles[full] = agent && live.TurnFiles.GetValueOrDefault(full, true);
            }
    }

    private void MarkTurn(Room room, Live live)
    {
        List<(string Path, bool Agent)> files;
        int commands;
        lock (live.Gate)
        {
            files = [.. live.TurnFiles.Select(f => (f.Key, f.Value))];
            commands = live.TurnCommands;
            live.TurnFiles.Clear();
            live.TurnCommands = 0;
        }
        var now = Steps.Files(options.Value.TasksRoot, room.SessionId);
        var todo = live.TurnTodo is { } was && now is not null
            && !(was.Count == now.Count && was.All(f => now.TryGetValue(f.Key, out var text) && text == f.Value)) ? was : null;
        live.TurnTodo = now; // 바로 이어지는 자동 턴은 시작을 늦게 알게 되어 여기 것을 쓴다
        if (files.Count == 0 && commands == 0 && todo is null) return;
        _undo.AddMark(room.Id, new TurnMark(DateTimeOffset.Now,
            [.. files.Select(f => (f, Hash: RoomUndo.HashOf(f.Path))).Where(x => x.Hash is not null).Select(x => new FileMark(x.f.Path, x.Hash!, x.f.Agent))], commands, todo));
    }

    private static string? FullPath(string path)
    {
        try { return Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : null; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    // ---- 방 잡기 ----

    /// <summary>
    /// 방에 새 말이 끼지 못하게 잡고 일한다 — 그동안 온 말은 큐에서 기다렸다가 끝나면 간다. 작업 없이 쉬는 실행은 먼저 끝낸다 (같은 세션 기록을 쓴다).
    /// </summary>
    private async Task<(T? Value, string? Error)> HoldAsync<T>(string roomId, Func<Room, Live, Task<(T?, string?)>> work) where T : class
    {
        if (store.Get(roomId) is not { } room) return (null, "없는 방이에요.");
        if (room.DeletedAt is not null) return (null, "휴지통에 있는 방이에요.");
        if (room.IsCodexConductor) return (null, "Codex 방에서는 쓰지 않는 기능이에요.");
        if (store.LoadError is not null) return (null, "방 색인을 읽지 못해 되돌리지 않아요.");
        var live = _rooms.GetOrAdd(roomId, id => new Live(id, this));
        RoomRun? run;
        lock (_startGate) // 잠금 차례: _startGate → 방 Gate
        lock (live.Gate)
        {
            if (_startsHeld) return (null, "CLI 도구를 올리는 중이에요 — 끝난 뒤 다시 하세요.");
            if (live.Busy || live.Session is { Wait: not null }) return (null, "답하는 중이에요 — 끝난 뒤 다시 하세요.");
            if (Resting(live) && live.BgTasks.Count > 0)
                return (null, "백그라운드 작업이 돌고 있어요 — 작업이 끝나거나 '지금 끝내기' 뒤 다시 하세요.");
            live.Busy = true;
            run = live.Session;
        }
        try
        {
            if (run is not null && !await RetireAsync(live, run, null)) return (null, "앞 실행이 아직 끝나지 않았어요 — 잠시 뒤 다시 하세요.");
            room = store.Get(roomId);
            if (room is null) return (null, "없는 방이에요.");
            // 앱이 꺼져 끊긴 턴이 쓴 것은 이 앱이 쓴 것이다 (RunStartedAt이 남아 있다)
            if (room.RunStartedAt is null && room.KnownSize is { } known && transcripts.Size(room.SessionId) != known)
                return (null, "세션 기록이 이 앱 밖에서 바뀌었어요 — 말을 한 번 주고받은 뒤 다시 하세요.");
            var left = RecoverUndo(room);
            if (_undo.Unfinished(roomId)) return (null, left ?? "앞서 되돌리던 자료를 정리하지 못했어요 — 잠시 뒤 다시 하세요.");
            if (left is not null) Notice(live, left);
            return await work(room, live);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return (null, ex.Message);
        }
        finally
        {
            int generation;
            lock (live.Gate) generation = live.Generation;
            _ = Task.Run(() => LoopAsync(roomId, live, generation)); // 그동안 온 말을 보내고, 없으면 방을 푼다
        }
    }

    // ---- 미리보기 ----

    /// <summary>마지막 답을 되돌리면 무엇이 돌아가는지. 아무것도 바꾸지 않는다.</summary>
    public Task<(UndoPreview? Value, string? Error)> PreviewUndoAsync(string roomId) => HoldAsync<UndoPreview>(roomId, async (room, live) =>
    {
        if (LastAsk(room, out _) is not { } cut) return (null, NothingToUndo);
        var marks = Marks(roomId, cut);
        var listed = marks.Undone.SelectMany(m => m.Files).Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase);
        var commands = marks.Undone.Sum(m => m.Commands);
        FileRewind.Answer plan;
        try { plan = await RewindAsync(room, async cli => await cli.AskAsync(cut.Uuid, dry: true)); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            plan = new(false, [], ex.Message); // claude를 못 띄워도 대화는 되돌릴 수 있다
        }
        string Short(string path) => ShortPath(room, path);
        if ((plan.Can ? WhyNotPlain(plan.Files) : WhyNoFiles(plan.Error)) is { } why)
            return (new(cut.Uuid, false, why, [], [], [.. listed.Select(Short)], commands), null);
        var (back, skip) = Split(plan.Files, marks.Last);
        var agentOnly = marks.Undone.SelectMany(m => m.Files).Where(f => f.Agent && !plan.Files.Contains(f.Path, StringComparer.OrdinalIgnoreCase))
            .Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase);
        return (new(cut.Uuid, true, null, [.. back.Select(Short)], [.. skip.Select(Short)], [.. agentOnly.Select(Short)], commands), null);
    });

    private const string NothingToUndo = "되돌릴 답이 없어요.";

    private TranscriptCut.Point? LastAsk(Room room, out string path)
    {
        path = transcripts.Find(room.SessionId) ?? "";
        return path.Length > 0 && transcripts.Read(room.SessionId) is { FormatError: null } chat ? TranscriptCut.Find(path, chat.Entries) : null;
    }

    private string AskText(Room room, TranscriptCut.Point cut) => transcripts.Read(room.SessionId)!.Entries.First(e => e.Line == cut.Line).Text;

    /// <summary>걷어낼 턴들(그 말 뒤에 끝난 것) · 남는 턴들 · 걷어낼 턴이 남긴 파일별 마지막 지문.</summary>
    private (IReadOnlyList<TurnMark> Undone, IReadOnlyList<TurnMark> Kept, IReadOnlyDictionary<string, string> Last) Marks(string roomId, TranscriptCut.Point cut)
    {
        var all = _undo.Marks(roomId);
        TurnMark[] undone = [.. all.Where(m => m.At >= cut.At).OrderBy(m => m.At)];
        var last = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in undone.SelectMany(m => m.Files)) last[file.Path] = file.Hash;
        return (undone, [.. all.Where(m => m.At < cut.At)], last);
    }

    /// <summary>돌릴 것과 건너뛸 것. 턴이 끝났을 때의 지문과 지금이 다르거나 지문이 없으면 건너뛴다 — CLI는 직접 고친 줄도 말없이 덮는다.</summary>
    private static (IReadOnlyList<string> Back, IReadOnlyList<string> Skip) Split(IEnumerable<string> files, IReadOnlyDictionary<string, string> marks)
    {
        var parts = files.ToLookup(f => MarkOf(f, marks) is { } hash && RoomUndo.HashOf(f) == hash);
        return ([.. parts[true]], [.. parts[false]]);
    }

    private static string? MarkOf(string path, IReadOnlyDictionary<string, string> marks) => marks.GetValueOrDefault(FullPath(path) ?? path);

    /// <summary>CLI는 고를 수 없이 모두 돌린다 — 링크 · 네트워크를 거치는 파일이 하나라도 있으면 파일은 되돌리지 않는다.</summary>
    private static string? WhyNotPlain(IEnumerable<string> files) => files.Where(f => !RoomUndo.IsPlain(f)).ToList() is { Count: > 0 } odd
        ? $"링크나 네트워크 폴더를 거치는 파일이 있어서 돌리지 않아요: {string.Join(", ", odd)}" : null;

    private static string WhyNoFiles(string? error) =>
        error?.Contains("No file checkpoint", StringComparison.OrdinalIgnoreCase) == true
            ? "이 답에는 파일 사본이 없어요 (이 기능이 생기기 전이거나, 대화를 압축하기 전의 답이에요)."
            : $"파일 사본을 확인하지 못했어요: {error ?? "까닭 없음"}";

    private string ShortPath(Room room, string path)
    {
        if (RoomPaths.WorkDir(options.Value, room) is not { } root) return path;
        var relative = Path.GetRelativePath(root, path);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? path : relative.Replace('\\', '/');
    }

    /// <summary>그 방 세션으로 claude를 잠깐 띄워 묻는다. 띄우는 것만으로 늘어난 세션 기록은 이 앱이 쓴 것으로 적는다.</summary>
    private async Task<T> RewindAsync<T>(Room room, Func<FileRewind, Task<T>> ask)
    {
        var o = options.Value;
        if (RoomPaths.WhyNotRunnable(o, room, out var workspace) is { } why) throw new InvalidOperationException(why);
        var spec = RewindFactory?.Invoke(room, workspace) ?? new ProcessSpec(o.ResolveClaude(), FileRewind.Args(room.SessionId, room.Model), workspace);
        try
        {
            await using var cli = FileRewind.Start(spec);
            return await ask(cli);
        }
        finally
        {
            if (room.RunStartedAt is null && transcripts.Size(room.SessionId) is { } size)
                store.Update(room.Id, r => r.SessionId == room.SessionId ? r with { KnownSize = size } : r);
        }
    }

    // ---- 되돌리기 ----

    /// <param name="ask">화면이 본 걷어낼 말 (<see cref="UndoPreview.Ask"/>) — 그 사이 대화가 바뀌었으면 거절한다.</param>
    public Task<(UndoOutcome? Value, string? Error)> UndoAsync(string roomId, string ask, bool files) => HoldAsync<UndoOutcome>(roomId, async (room, live) =>
    {
        if (LastAsk(room, out var path) is not { } cut) return (null, NothingToUndo);
        if (cut.Uuid != ask) return (null, "그 사이 대화가 바뀌었어요 — 다시 눌러 주세요.");
        var prompt = AskText(room, cut);
        var session = Guid.NewGuid().ToString("D");
        // 새 세션을 먼저 만든다 — 파일을 고친 뒤에 실패할 일을 줄인다
        if (cut.HasTalk) CopySession(path, cut.Offset, room.SessionId, session);
        var done = false;
        UndoStep? step = null;
        try
        {
            var (undone, kept, marks) = Marks(roomId, cut);
            // 할 일 목록은 걷어낼 답 전의 것으로. 그 답이 바꾸지 않았으면 지금 것 그대로, 남는 대화가 없으면 빈 목록
            var todo = !cut.HasTalk ? new Dictionary<string, string>() : undone.FirstOrDefault(m => m.Todo is not null)?.Todo ?? Steps.Files(options.Value.TasksRoot, room.SessionId);
            if (todo is null) return (null, "할 일 목록을 읽지 못했어요 — 잠시 뒤 다시 하세요.");
            if (todo.Count > 0) Steps.Write(options.Value.TasksRoot!, session, todo);
            (int Back, IReadOnlyList<string> Skipped, IReadOnlyList<string> Stuck, IReadOnlyList<LeftFile> Left)? result = null;
            if (files)
            {
                var (back, error) = await RewindFilesAsync(room, cut, marks, paths => step = _undo.Begin(roomId, session, paths, undone), s => step = s);
                if (error is not null) return (null, error);
                result = back;
            }
            step ??= _undo.Begin(roomId, session, [], undone);

            var id = step.Id;
            var changed = false;
            store.Update(roomId, r =>
            {
                changed = r.SessionId == room.SessionId;
                if (!changed) return r;
                var span = new HiddenSpan(cut.At, DateTimeOffset.Now);
                return r with
                {
                    SessionId = session, KnownSize = cut.HasTalk ? transcripts.Size(session) : null, ReadUpTo = Math.Min(r.ReadUpTo ?? cut.Kept, cut.Kept),
                    Status = null, LastError = null, ContextTokens = null, RulesHash = null, RunStartedAt = null,
                    Hidden = [.. r.Hidden ?? [], span], PastSessions = [.. r.PastSessions ?? [], r.SessionId],
                    Undone =
                    [
                        .. r.Undone ?? [],
                        new UndoneAnswer(id, r.SessionId, transcripts.Size(r.SessionId), cut.HasTalk ? cut.Kept : 0, span)
                        {
                            Restored = result?.Back, Skipped = result is { } n ? n.Skipped.Count + n.Stuck.Count : null, ReadUpTo = r.ReadUpTo, Status = r.Status,
                            LastError = r.LastError, ContextTokens = r.ContextTokens, RulesHash = r.RulesHash, RunStartedAt = r.RunStartedAt,
                        },
                    ],
                };
            });
            if (!changed) return (null, "그 사이 방이 바뀌었어요 — 다시 눌러 주세요.");
            done = true;
            _undo.End(roomId);
            _undo.SetMarks(roomId, kept);
            Reloaded(live, session, null);
            var (draft, lost) = Draft(prompt);
            var stuck = result is { Stuck.Count: > 0 } r2 ? $"CLI가 돌리지 못한 파일이 있어요 (잠겼거나 읽기 전용): {string.Join(", ", r2.Stuck.Select(f => ShortPath(room, f)))}." : "";
            var warning = $"{stuck}{RoomUndo.LeftText(result?.Left ?? [], "되돌리기 전 내용")} {lost}".Trim();
            return (new(draft, warning.Length > 0 ? warning : null), null);
        }
        finally
        {
            if (!done)
            {
                DeleteCopy(session);
                if (step is not null && _undo.Cancel(roomId, step, Backups(room)) is var (failed, left) && failed.Count + left.Count > 0)
                    Notice(live, "되돌리지 못해 파일을 제자리로 놓았어요." + RoomUndo.FailedText(failed) + RoomUndo.LeftText(left, "되돌리기 전 내용"));
            }
        }
    });

    /// <summary>
    /// 파일을 떠 두고(begin) CLI로 돌린 뒤, 건너뛸 파일은 떠 둔 내용을 제자리에 놓는다. 오류 · 예외면 부르는 쪽이 떠 둔 것으로 모두 제자리에 놓는다.
    /// CLI는 잠긴 파일을 못 돌려도 성공이라고 답하므로 한 번 더 물어 남은 파일을 찾는다.
    /// </summary>
    private Task<((int Back, IReadOnlyList<string> Skipped, IReadOnlyList<string> Stuck, IReadOnlyList<LeftFile> Left) Result, string? Error)> RewindFilesAsync(
        Room room, TranscriptCut.Point cut, IReadOnlyDictionary<string, string> marks, Func<IReadOnlyList<string>, UndoStep> begin, Action<UndoStep> moved) =>
        RewindAsync<((int, IReadOnlyList<string>, IReadOnlyList<string>, IReadOnlyList<LeftFile>), string?)>(room, async cli =>
        {
            var plan = await cli.AskAsync(cut.Uuid, dry: true);
            if (!plan.Can) return (default, WhyNoFiles(plan.Error));
            if (WhyNotPlain(plan.Files) is { } odd) return (default, odd);
            var (back, skip) = Split(plan.Files, marks);
            var step = begin(plan.Files);
            // 떠 둔 것이 답이 쓴 내용이어야 덮는다 — 보고 나서 뜨는 사이에 바뀌었을 수 있다
            if (step.Files.Any(f => back.Contains(f.Path) && !_undo.IsSaved(room.Id, step, f, MarkOf(f.Path, marks))))
                return (default, "그 사이 파일이 바뀌었어요 — 다시 눌러 주세요.");
            IReadOnlyList<string> stuck = [];
            IReadOnlyList<LeftFile> left = [];
            if (back.Count > 0)
            {
                var real = await cli.AskAsync(cut.Uuid, dry: false);
                if (!real.Can) return (default, $"CLI가 파일을 돌리지 못했어요 — 아무것도 바꾸지 않았어요: {real.Error ?? "까닭 없음"}");
                var after = await cli.AskAsync(cut.Uuid, dry: true);
                if (!after.Can) return (default, $"파일이 다 돌아갔는지 확인하지 못했어요 — 아무것도 바꾸지 않았어요: {after.Error ?? "까닭 없음"}");
                stuck = [.. back.Where(f => after.Files.Contains(f, StringComparer.OrdinalIgnoreCase))];
                (var failed, left) = _undo.PutBack(room.Id, step, step.Files.Where(f => skip.Contains(f.Path) || stuck.Contains(f.Path)), Backups(room));
                if (failed.Count > 0) return (default, $"그대로 둘 파일을 제자리에 놓지 못했어요: {string.Join(", ", failed)}");
            }
            step = step with { Files = [.. step.Files.Where(f => back.Contains(f.Path) && !stuck.Contains(f.Path)).Select(f => f with { After = RoomUndo.HashOf(f.Path) })] };
            _undo.Save(room.Id, step);
            moved(step);
            return ((step.Files.Count, skip, stuck, left), null);
        });

    /// <summary>방 세션의 CLI 사본 지문.</summary>
    private Lazy<IReadOnlySet<string>> Backups(Room room) =>
        new(() => options.Value.FileHistoryRoot is { } root ? RoomUndo.HashesIn(Path.Combine(root, room.SessionId)) : new HashSet<string>());

    /// <summary>
    /// 입력칸에 돌려놓을 글: 첨부 줄 · 요청 창 머리 줄은 빼고(Lost로 알린다), 명령은 `/이름` 표시를 벗긴다. 앱이 전한 글 · '!' 결과는 사용자가 쓴 글이 아니라 뺀다.
    /// </summary>
    private static (string? Text, string? Lost) Draft(string text)
    {
        var (body, attached) = Attachments.Split(text);
        body = body.Trim();
        if (RoomRelay.Speaker(body) is not null || body.StartsWith("`! ", StringComparison.Ordinal)) return (null, null);
        List<string> lost = [];
        if (attached.Count > 0) lost.Add($"첨부 {attached.Count}개는 입력칸에 돌려놓지 못했어요 — 필요하면 다시 붙여 주세요.");
        if (body.StartsWith(ModeCard.HeaderMarker, StringComparison.Ordinal))
        {
            body = body.IndexOf('\n') is var end and > 0 ? body[end..].TrimStart() : "";
            lost.Add("요청 창에서 보낸 말이라 고른 모드는 빠졌어요 — 다시 요청하려면 요청 창에서 보내 주세요.");
        }
        return (body.Length == 0 ? null : CommandShown().Replace(body, "$1", 1).TrimEnd(), lost.Count > 0 ? string.Join(" ", lost) : null);
    }

    [GeneratedRegex(@"^`(/[^`\s]+)`")]
    private static partial Regex CommandShown();

    // ---- 되살리기 ----

    /// <param name="step">화면이 본 되돌리기 (<see cref="UndoneAnswer.Id"/>) — 마지막 것이 아니면 거절한다.</param>
    public Task<(UndoOutcome? Value, string? Error)> RedoAsync(string roomId, string step) => HoldAsync<UndoOutcome>(roomId, (room, live) =>
    {
        (UndoOutcome?, string?) Refuse(string why) => (null, why);
        if (room.Undone is not [.., var last] || last.Id != step) return Task.FromResult(Refuse("되살릴 답이 없어요 — 그 사이 새 말을 보냈거나 이미 되살렸어요."));
        if (HasNewTalk(room.SessionId, last.Kept))
            return Task.FromResult(Refuse("되돌린 뒤에 새 말이 있어서 되살리지 않아요."));
        if (transcripts.Find(last.SessionId) is null) return Task.FromResult(Refuse("되돌리기 전 대화 기록이 없어졌어요."));

        var saved = _undo.ReadStep(roomId, last.Id, out var locked);
        if (locked) return Task.FromResult(Refuse("떠 둔 파일을 다른 프로그램이 쓰고 있어요 — 잠시 뒤 다시 하세요."));
        if (saved is { Files.Count: > 0 })
        {
            if (RoomPaths.WhyNotRunnable(options.Value, room, out _) is { } why) return Task.FromResult(Refuse(why));
            if (_undo.Locked(roomId, saved) is { Count: > 0 } held)
                return Task.FromResult(Refuse($"쓸 수 없는 파일이 있어서 되살리지 않았어요 (다른 프로그램이 쓰는 중이거나 읽기 전용): {string.Join(", ", held.Select(f => ShortPath(room, f)))}"));
        }

        var before = room with { SessionId = last.SessionId };
        var prompt = LastAsk(before, out _) is { } cut ? Draft(AskText(before, cut)).Text : null;
        // 방을 먼저 바꾸고 파일을 놓는다 — 사이에 앱이 꺼지면 다음에 켤 때 남은 파일을 마저 놓는다
        if (saved is not null) _undo.BeginRedo(roomId, last.Id);
        store.Update(roomId, r => r with
        {
            SessionId = last.SessionId, KnownSize = last.KnownSize, ReadUpTo = last.ReadUpTo, Status = last.Status, LastError = last.LastError,
            ContextTokens = last.ContextTokens, RulesHash = last.RulesHash, RunStartedAt = last.RunStartedAt,
            Undone = r.Undone is { Count: > 1 } more ? [.. more.SkipLast(1)] : null,
            Hidden = r.Hidden?.Where(h => h != last.Span).ToList() is { Count: > 0 } spans ? spans : null,
            PastSessions = r.PastSessions?.Where(s => s != last.SessionId).ToList() is { Count: > 0 } past ? past : null,
        });
        var left = saved is null ? [] : _undo.Redo(roomId, saved);
        DeleteCopy(room.SessionId); // 새 말이 없던 복사본은 앞 기록에 다 있다
        Reloaded(live, last.SessionId, last.Status);
        var warning = saved is null ? "떠 둔 파일이 없어 대화만 되살렸어요." : left.Count > 0 ? RoomUndo.LeftText(left, "답이 쓴 내용").Trim() : null;
        return Task.FromResult<(UndoOutcome?, string?)>((new(prompt, warning), null));
    });

    /// <summary>그 세션 기록에 kept줄 뒤로 말이 있는지 (모양을 모르면 있는 것으로).</summary>
    private bool HasNewTalk(string session, int kept) =>
        transcripts.Read(session) is { } chat && (chat.FormatError is not null || chat.Entries.Any(e => e.Line > kept));

    /// <summary>
    /// 턴 끝에: 되돌린 뒤 새 말이 기록됐으면 되살리기를 끝낸다 — 떠 둔 파일과, 이어서 되돌리며 만든 중간 복사본을 치운다.
    /// 말이 기록되지 않고 실패한 턴이면 아직 되살릴 수 있다. 저장 실패는 다음 턴 끝에 다시.
    /// </summary>
    private void EndRedo(string roomId)
    {
        if (store.Get(roomId) is not { Undone: { Count: > 0 } undone } room || !HasNewTalk(room.SessionId, undone[^1].Kept)) return;
        var copies = undone.Skip(1).Where((u, i) => !HasNewTalk(u.SessionId, undone[i].Kept)).Select(u => u.SessionId).ToList();
        try
        {
            store.Update(roomId, r => r with { Undone = null, PastSessions = r.PastSessions?.Except(copies).ToList() is { Count: > 0 } past ? past : null });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { return; }
        _undo.DropSteps(roomId, undone.Select(u => u.Id));
        foreach (var copy in copies) DeleteCopy(copy);
    }

    // ---- 세션 복사본 ----

    /// <summary>세션 기록의 앞부분과 파일 사본을 새 세션 ID로 옮긴다 (같은 폴더 — CLI는 작업 폴더 이름의 폴더에서 찾는다).</summary>
    private void CopySession(string path, long length, string from, string to)
    {
        TranscriptCut.Copy(path, length, from, to, Path.Combine(Path.GetDirectoryName(path)!, to + ".jsonl"));
        if (options.Value.FileHistoryRoot is not { } root || !Directory.Exists(Path.Combine(root, from))) return;
        try
        {
            var target = Directory.CreateDirectory(Path.Combine(root, to));
            foreach (var file in new DirectoryInfo(Path.Combine(root, from)).EnumerateFiles()) file.CopyTo(Path.Combine(target.FullName, file.Name));
        }
        catch
        {
            DeleteCopy(to);
            throw;
        }
    }

    /// <summary>이 앱이 만든 세션 복사본을 지운다 — 쓰는 방이나 아직 이어받지 않은 갈래 방이 있으면 둔다.</summary>
    private void DeleteCopy(string session)
    {
        if (!Guid.TryParseExact(session, "D", out _)) return; // 경로에 넣는 이름
        if (store.All().Any(r => r.Sessions.Append(r.ForkOf).Contains(session, StringComparer.OrdinalIgnoreCase))) return;
        try
        {
            if (transcripts.Find(session) is { } path) File.Delete(path);
            foreach (var root in new[] { options.Value.FileHistoryRoot, options.Value.TasksRoot }.OfType<string>())
                if (Path.Combine(root, session) is var folder && Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // 남아도 쓰는 방이 없다
        transcripts.Forget(session);
    }

    /// <summary>방이 다른 세션 기록을 쓴다 — 열린 화면이 대화 · 할 일 목록 · 방 머리를 다시 받게 한다.</summary>
    private void Reloaded(Live live, string session, RoomStatus? status)
    {
        var steps = Steps.Read(options.Value.TasksRoot, session);
        lock (live.Gate)
        {
            live.Steps = steps;
            live.LastEnd = null;
            Broadcast(live, new LiveEvent("steps") { Steps = steps });
            Broadcast(live, new LiveEvent("status") { Status = status });
            Broadcast(live, new LiveEvent("reload"));
        }
        Touch(live.Id);
    }

    // ---- 도중에 꺼진 앱 ----

    /// <summary>켤 때 한 번: 되돌리거나 되살리던 중 앱이 꺼진 방의 파일을 끝맺고 그 방에 알린다.</summary>
    public void RecoverUndo()
    {
        foreach (var room in store.All())
        {
            string? text;
            try { text = RecoverUndo(room); }
            catch (Exception ex) { text = $"답을 되돌리던 자료를 정리하지 못했어요: {ex.Message}"; } // 한 방 때문에 앱이 못 켜지지 않게
            if (text is not null) Notice(_rooms.GetOrAdd(room.Id, id => new Live(id, this)), text);
        }
    }

    private string? RecoverUndo(Room room)
    {
        var text = _undo.Recover(room, Backups(room), out var copy);
        if (copy is not null) DeleteCopy(copy);
        return text;
    }
}
