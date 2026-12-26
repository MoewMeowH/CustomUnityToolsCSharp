using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HB.Chat;

/// <summary>턴이 끝났을 때의 파일 하나. Hash는 그때 내용의 지문 (없는 파일은 <see cref="RoomUndo.Gone"/>). Agent면 서브에이전트가 고쳤다 — CLI가 사본을 두지 않는다.</summary>
public sealed record FileMark(string Path, string Hash, bool Agent = false);

/// <summary>턴 하나가 쓰기 도구로 부른 파일과 돌린 명령 수. At은 턴이 끝난 때. Todo는 턴 전의 할 일 파일들 (<see cref="Steps.Files"/>) — 그 턴에 바뀌었을 때만.</summary>
public sealed record TurnMark(DateTimeOffset At, IReadOnlyList<FileMark> Files, int Commands, IReadOnlyDictionary<string, string>? Todo = null);

/// <summary>되돌리기 전에 떠 둔 파일. Copy는 떠 둔 이름 (그때 없던 파일은 null), After는 되돌린 직후의 지문.</summary>
internal sealed record SavedFile(string Path, string? Copy, string? After = null);

/// <summary>되돌리기 한 번의 자료. Session은 새로 만든 세션, Marks는 걷어낸 턴들의 지문.</summary>
internal sealed record UndoStep(string Id, string Session, IReadOnlyList<SavedFile> Files, IReadOnlyList<TurnMark> Marks);

/// <summary>제자리에 놓지 않은 파일. Copy는 떠 둔 내용을 남긴 자리 (남길 것이 없었으면 null).</summary>
internal sealed record LeftFile(string Path, string? Copy);

/// <summary>
/// 답 되돌리기 자료: 데이터 폴더 room-undo/&lt;방ID&gt;/ — marks.json(턴마다 고친 파일의 지문), &lt;되돌리기 ID&gt;/(떠 둔 파일 · step.json),
/// doing.json(파일을 고치는 중이라는 표시), kept/(제자리에 놓지 못한 내용). 지문은 턴이 끝난 뒤 사용자가 직접 고친 파일을 가려 덮지 않으려고 둔다.
/// </summary>
internal sealed partial class RoomUndo(Func<string> dataFolder)
{
    public const string FolderName = "room-undo";

    /// <summary>없는 파일의 지문.</summary>
    public const string Gone = "-";

    /// <summary>남기는 턴 수 — CLI도 사본을 최근 100개 말까지만 둔다.</summary>
    public const int Keep = 100;

    /// <summary>빈 파일의 지문 — CLI는 다른 프로그램이 잡은 파일을 돌리다 비워 놓기도 한다 (2.1.355 실측).</summary>
    private static readonly string Empty = Convert.ToHexString(SHA256.HashData([]));

    private const string KeptFolder = "kept";

    /// <summary>무엇을 하던 중인지. Redo면 되살리기.</summary>
    private sealed record Doing(string Id, bool Redo = false);

    /// <summary>Theirs = 앱도 CLI도 쓰지 않은 내용이라 덮지 않았다, Failed = 잠겼거나 읽기 전용.</summary>
    private enum PutResult { Done, Theirs, Failed }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Lock _gate = new();

    private string Folder(string roomId) =>
        RoomStore.IsRoomId(roomId) ? Path.Combine(dataFolder(), FolderName, roomId) : throw new ArgumentException("방 ID 모양이 아닙니다.", nameof(roomId));

    private JsonFile<List<TurnMark>> MarksFile(string roomId) => new(Path.Combine(Folder(roomId), "marks.json"), Json);
    private JsonFile<UndoStep> StepFile(string roomId, string step) => new(Path.Combine(Folder(roomId), step, "step.json"), Json);
    private JsonFile<Doing> DoingFile(string roomId) => new(DoingPath(roomId), Json);
    private string DoingPath(string roomId) => Path.Combine(Folder(roomId), "doing.json");

    // ---- 지문 ----

    /// <summary>작업 파일 내용의 지문. 없으면 <see cref="Gone"/>, 읽지 못하면 null. 네트워크 · 링크를 거치는 경로는 열지 않는다 (null).</summary>
    public static string? HashOf(string path) => IsPlain(path) ? HashFile(path) : null;

    /// <summary>이 PC의 드라이브에 링크 없이 있는 경로인지 — 경로는 모델이 쓴 것이라 열기 전에 본다.</summary>
    public static bool IsPlain(string path) => WorkspaceStore.FinalWriteTarget(path, out _) is null;

    /// <summary>폴더 바로 아래 파일들의 지문 — CLI가 둔 사본은 내용 그대로다.</summary>
    public static IReadOnlySet<string> HashesIn(string folder)
    {
        try { return Directory.Exists(folder) ? Directory.EnumerateFiles(folder).Select(HashFile).OfType<string>().ToHashSet() : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new HashSet<string>(); }
    }

    private static string? HashFile(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(file));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return Gone; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>남은 턴들의 지문 (끝난 차례). 못 읽으면 빈 목록 — 지문이 없는 파일은 건너뛴다.</summary>
    public IReadOnlyList<TurnMark> Marks(string roomId)
    {
        lock (_gate) return MarksFile(roomId).Read().Value ?? [];
    }

    /// <summary>저장하지 못해도 턴은 막지 않는다 — 그 턴의 파일만 되돌리지 못한다. 잠겨 못 읽었으면 덮지 않는다.</summary>
    public void AddMark(string roomId, TurnMark mark)
    {
        lock (_gate)
        {
            var file = MarksFile(roomId);
            var read = file.Read();
            if (read.State == JsonState.Unreadable) return;
            file.TryWrite([.. (read.Value ?? []).Append(mark).TakeLast(Keep)]);
        }
    }

    /// <summary>지문을 통째로 바꾼다 — 걷어낸 턴의 것을 빼거나(되돌리기) 다시 넣는다(되살리기).</summary>
    public void SetMarks(string roomId, IEnumerable<TurnMark> marks)
    {
        lock (_gate) MarksFile(roomId).TryWrite([.. marks.OrderBy(m => m.At).TakeLast(Keep)]);
    }

    // ---- 떠 두기 ----

    /// <summary>파일들의 지금 내용을 떠 두고, 고치기 시작한다고 적는다. 하나라도 못 뜨면 예외 (떠 둔 것은 지운다) — 아직 아무것도 고치지 않았다.</summary>
    public UndoStep Begin(string roomId, string session, IEnumerable<string> paths, IReadOnlyList<TurnMark> marks)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        var folder = Path.Combine(Folder(roomId), id);
        try
        {
            Directory.CreateDirectory(folder);
            var files = new List<SavedFile>();
            foreach (var path in paths)
            {
                if (!File.Exists(path))
                {
                    files.Add(new(path, null));
                    continue;
                }
                var copy = $"{files.Count}.bin";
                try { File.Copy(path, Path.Combine(folder, copy)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new IOException($"파일을 읽지 못해 되돌리지 않았어요 (다른 프로그램이 쓰는 중일 수 있어요): {path}", ex);
                }
                File.SetAttributes(Path.Combine(folder, copy), FileAttributes.Normal); // 읽기 전용도 같이 복사된다
                files.Add(new(path, copy));
            }
            var step = new UndoStep(id, session, files, marks);
            StepFile(roomId, id).Write(step);
            DoingFile(roomId).Write(new(id));
            return step;
        }
        catch
        {
            DeleteStep(roomId, id);
            throw;
        }
    }

    public void Save(string roomId, UndoStep step) => StepFile(roomId, step.Id).Write(step);

    /// <summary>고치기가 끝났다 (방까지 바꿨거나 모두 제자리로 돌렸다).</summary>
    public void End(string roomId)
    {
        try { File.Delete(DoingPath(roomId)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>되살리기 시작한다고 적는다 — 방을 바꾸기 전에. 못 적으면 예외.</summary>
    public void BeginRedo(string roomId, string id) => DoingFile(roomId).Write(new(id, Redo: true));

    /// <summary>파일을 고치다 만 것이 아직 남아 있는지 (잠겨서 모르면 있는 것으로).</summary>
    public bool Unfinished(string roomId) => DoingFile(roomId).Read().State is JsonState.Ok or JsonState.Unreadable;

    public UndoStep? Step(string roomId, string id) => ReadStep(roomId, id, out _);

    /// <param name="locked">지금 읽지 못할 뿐 자료는 있을 수 있다.</param>
    /// <returns>없거나 이 앱이 쓴 모양이 아니면 null — 경로 · 이름을 그대로 믿고 읽고 지우므로 가린다.</returns>
    public UndoStep? ReadStep(string roomId, string id, out bool locked)
    {
        locked = false;
        if (!StepId().IsMatch(id)) return null;
        var read = StepFile(roomId, id).Read();
        locked = read.State == JsonState.Unreadable;
        return read.Value is { Files: { } files, Marks: not null, Session: { } session } step && step.Id == id && Guid.TryParseExact(session, "D", out _)
            && files.All(f => f is { Path: not null } && (f.Copy is null || CopyName().IsMatch(f.Copy))) ? step : null;
    }

    [GeneratedRegex(@"^[0-9a-f]{12}\z")]
    private static partial Regex StepId();

    [GeneratedRegex(@"^\d{1,6}\.bin\z", RegexOptions.ECMAScript)]
    private static partial Regex CopyName();

    private string CopyPath(string roomId, UndoStep step, SavedFile file) => Path.Combine(Folder(roomId), step.Id, file.Copy!);

    /// <summary>그 지문이 떠 둔 내용과 같은지.</summary>
    public bool IsSaved(string roomId, UndoStep step, SavedFile file, string? hash) =>
        hash is not null && hash == (file.Copy is null ? Gone : HashFile(CopyPath(roomId, step, file)));

    /// <summary>쓸 수 없거나 떠 둔 내용을 읽을 수 없는 파일 — 되살리기는 방을 바꾸기 전에 본다.</summary>
    public IReadOnlyList<string> Locked(string roomId, UndoStep step) => [.. step.Files.Where(f =>
    {
        if (!IsPlain(f.Path)) return false; // 놓지 않을 파일
        if (f.Copy is not null && HashFile(CopyPath(roomId, step, f)) is null) return true;
        if (HashFile(f.Path) is not { } hash) return true;
        if (hash == Gone || hash != f.After) return false;
        try
        {
            using var file = new FileStream(f.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }).Select(f => f.Path)];

    /// <summary>떠 둔 내용을 제자리에 놓는다 (그때 없던 파일이면 지운다). 이미 그 내용이면 건드리지 않는다.</summary>
    /// <param name="ours">지금 내용의 지문이 덮어도 되는 것인지 — 앱 · CLI가 쓴 것만. 아니면 사용자가 그 사이 쓴 것이다.</param>
    /// <param name="touch">수정 시각을 지금으로 — 내용이 바뀐 것을 빌드 도구가 알아보게. 아니면 떠 둘 때의 시각 그대로.</param>
    private PutResult Put(string roomId, UndoStep step, SavedFile file, Func<string, bool> ours, bool touch)
    {
        try
        {
            if (!IsPlain(file.Path)) return PutResult.Theirs;
            var want = file.Copy is null ? Gone : HashFile(CopyPath(roomId, step, file));
            if (HashFile(file.Path) is not { } now || want is null || want == Gone && file.Copy is not null) return PutResult.Failed;
            if (now == want) return PutResult.Done;
            if (!ours(now)) return PutResult.Theirs;
            if (file.Copy is null)
            {
                File.Delete(file.Path);
                return PutResult.Done;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(file.Path)!);
            File.Copy(CopyPath(roomId, step, file), file.Path, overwrite: true);
            if (touch) File.SetLastWriteTimeUtc(file.Path, DateTime.UtcNow);
            return PutResult.Done;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return PutResult.Failed; }
    }

    /// <summary>놓지 않은 파일의 떠 둔 내용을 kept 폴더에 남긴다 — 되돌리기 자료는 곧 지운다.</summary>
    private LeftFile KeepCopy(string roomId, UndoStep step, SavedFile file)
    {
        if (file.Copy is null) return new(file.Path, null);
        var kept = Path.Combine(Folder(roomId), KeptFolder, $"{step.Id}-{Path.GetFileNameWithoutExtension(file.Copy)}-{Path.GetFileName(file.Path)}");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
            File.Copy(CopyPath(roomId, step, file), kept, overwrite: true);
            return new(file.Path, kept);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(file.Path, null); }
    }

    /// <summary>CLI가 돌려놓은 것을 되돌리기 전으로 — 그 사이 사용자가 쓴 것은 두고 떠 둔 내용을 따로 남긴다.</summary>
    /// <param name="backups">CLI가 둔 사본들의 지문 (<see cref="HashesIn"/>) — 이 내용이면 덮어도 잃는 것이 없다.</param>
    /// <returns>못 놓은 파일들(잠김) · 그대로 둔 파일들.</returns>
    public (IReadOnlyList<string> Failed, IReadOnlyList<LeftFile> Left) PutBack(string roomId, UndoStep step, IEnumerable<SavedFile> files, Lazy<IReadOnlySet<string>> backups)
    {
        var puts = files.Select(f => (File: f, Result: Put(roomId, step, f, h => h == Gone || h == Empty || backups.Value.Contains(h), touch: false))).ToList();
        return ([.. puts.Where(p => p.Result == PutResult.Failed).Select(p => p.File.Path)],
            [.. puts.Where(p => p.Result == PutResult.Theirs).Select(p => KeepCopy(roomId, step, p.File))]);
    }

    /// <summary>모두 되돌리기 전으로 놓고 자료를 지운다. 잠겨 못 놓은 파일이 있으면 그것만 남긴다 — 다음에 이 방을 되돌리거나 앱을 켤 때 다시 해 본다.</summary>
    public (IReadOnlyList<string> Failed, IReadOnlyList<LeftFile> Left) Cancel(string roomId, UndoStep step, Lazy<IReadOnlySet<string>> backups)
    {
        var (failed, left) = PutBack(roomId, step, step.Files, backups);
        if (failed.Count > 0) StepFile(roomId, step.Id).TryWrite(step with { Files = [.. step.Files.Where(f => failed.Contains(f.Path))] });
        else Finish(roomId, step.Id);
        return (failed, left);
    }

    /// <summary>되살리기: 방을 바꾼 뒤 되돌릴 때 떠 둔 내용과 지문을 다시 놓고 자료를 지운다. 놓지 않은 파일(되돌린 뒤 바뀜 · 잠김)은 떠 둔 내용을 따로 남긴다.</summary>
    public IReadOnlyList<LeftFile> Redo(string roomId, UndoStep step)
    {
        LeftFile[] left = [.. step.Files.Where(f => Put(roomId, step, f, h => h == f.After, touch: true) != PutResult.Done).Select(f => KeepCopy(roomId, step, f))];
        SetMarks(roomId, Marks(roomId).Concat(step.Marks).DistinctBy(m => m.At));
        Finish(roomId, step.Id);
        return left;
    }

    // ---- 치우기 ----

    /// <summary>되살리기를 끝낸다 — 떠 둔 파일을 모두 지운다. 제자리로 돌리지 못해 남은 것은 둔다.</summary>
    /// <param name="finished">끝난 되돌리기 ID들 — 그 표시가 못 지워져 남았으면 지금 지운다.</param>
    public void DropSteps(string roomId, IEnumerable<string> finished)
    {
        try
        {
            var folder = new DirectoryInfo(Folder(roomId));
            if (!folder.Exists) return;
            var keep = DoingFile(roomId).Read().Value?.Id;
            if (keep is not null && finished.Contains(keep)) End(roomId);
            foreach (var step in folder.EnumerateDirectories().Where(d => d.Name != keep)) DeleteStep(roomId, step.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Finish(string roomId, string id)
    {
        End(roomId);
        DeleteStep(roomId, id);
    }

    private void DeleteStep(string roomId, string id)
    {
        if (!StepId().IsMatch(id)) return; // kept 폴더 · 남의 폴더
        var folder = Path.Combine(Folder(roomId), id);
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ---- 도중에 꺼진 앱 ----

    /// <summary>
    /// 하다 만 것을 끝맺는다: 되돌리기는 파일을 되돌리기 전으로, 되살리기는 방이 이미 바뀌었을 때만 남은 파일을 마저 놓는다. 알릴 글 (할 일이 없었으면 null).
    /// </summary>
    /// <param name="backups">방 세션의 CLI 사본 지문.</param>
    /// <param name="copy">그 되돌리기가 만든 새 세션 — 쓰는 방이 없으면 지워도 된다.</param>
    public string? Recover(Room room, Lazy<IReadOnlySet<string>> backups, out string? copy)
    {
        copy = null;
        if (DoingFile(room.Id).Read().Value is not { } doing) return null;
        var listed = room.Undone?.Any(u => u.Id == doing.Id) == true;
        if (listed) // 끝난 되돌리기 · 시작하지 않은 되살리기
        {
            End(room.Id);
            return null;
        }
        if (ReadStep(room.Id, doing.Id, out var locked) is not { } step)
        {
            if (locked) return "되돌리던 자료를 다른 프로그램이 쓰고 있어 읽지 못했어요 — 다시 되돌리거나 앱을 켤 때 또 해 봐요.";
            End(room.Id);
            return doing.Redo ? null : "답을 되돌리던 중에 멈춘 것이 있는데 떠 둔 파일을 읽지 못했어요 — 작업 폴더의 파일을 확인해 주세요.";
        }
        if (room.Sessions.Contains(step.Session, StringComparer.OrdinalIgnoreCase)) // 끝난 되돌리기에 새 말까지 이어졌다
        {
            Finish(room.Id, step.Id);
            return null;
        }
        copy = step.Session;
        if (doing.Redo) return "답을 되살리던 중에 멈춘 것이 있어 남은 파일을 마저 놓았어요." + LeftText(Redo(room.Id, step), "답이 쓴 내용");
        var (failed, left) = Cancel(room.Id, step, backups);
        return "답을 되돌리던 중에 멈춘 것이 있어 파일을 되돌리기 전으로 놓았어요." + FailedText(failed) + LeftText(left, "되돌리기 전 내용");
    }

    public static string FailedText(IReadOnlyList<string> failed) =>
        failed.Count == 0 ? "" : $" 놓지 못한 파일이 있어요 (다시 되돌리거나 앱을 켤 때 또 해 봐요): {string.Join(", ", failed)}";

    /// <param name="what">떠 둔 내용이 무엇인지.</param>
    public static string LeftText(IReadOnlyList<LeftFile> left, string what) =>
        left.Count == 0 ? "" : $" 그 사이 바뀌었거나 잠긴 파일은 그대로 뒀어요: {string.Join(", ", left.Select(f => f.Copy is null ? f.Path : $"{f.Path} ({what}은 {f.Copy})"))}";
}
