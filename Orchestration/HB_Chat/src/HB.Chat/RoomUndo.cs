using System.Security.Cryptography;
using System.Text.Json;

namespace HB.Chat;

/// <summary>턴이 끝났을 때의 파일 하나. Hash는 그때 내용의 지문 (없는 파일은 <see cref="RoomUndo.Gone"/>). Agent면 서브에이전트가 고쳤다 — CLI가 사본을 두지 않는다.</summary>
public sealed record FileMark(string Path, string Hash, bool Agent = false);

/// <summary>턴 하나가 쓰기 도구로 부른 파일과 돌린 명령 수. At은 턴이 끝난 때. Todo는 턴 전의 할 일 파일들 (<see cref="Steps.Files"/>) — 그 턴에 바뀌었을 때만.</summary>
public sealed record TurnMark(DateTimeOffset At, IReadOnlyList<FileMark> Files, int Commands, IReadOnlyDictionary<string, string>? Todo = null);

/// <summary>되돌리기 전에 떠 둔 파일. Copy는 떠 둔 이름 (그때 없던 파일은 null), After는 되돌린 직후의 지문.</summary>
internal sealed record SavedFile(string Path, string? Copy, string? After = null);

/// <summary>되돌리기 한 번의 자료. Session은 새로 만든 세션, Marks는 걷어낸 턴들의 지문.</summary>
internal sealed record UndoStep(string Id, string Session, IReadOnlyList<SavedFile> Files, IReadOnlyList<TurnMark> Marks);

/// <summary>
/// 답 되돌리기 자료: 데이터 폴더 room-undo/&lt;방ID&gt;/ — marks.json(턴마다 고친 파일의 지문), &lt;되돌리기 ID&gt;/(떠 둔 파일 · step.json),
/// doing.json(파일을 고치는 중이라는 표시). 지문은 턴이 끝난 뒤 사용자가 직접 고친 파일을 가려 덮지 않으려고 둔다.
/// </summary>
internal sealed class RoomUndo(Func<string> dataFolder)
{
    public const string FolderName = "room-undo";

    /// <summary>없는 파일의 지문.</summary>
    public const string Gone = "-";

    /// <summary>남기는 턴 수 — CLI도 사본을 최근 100개 말까지만 둔다.</summary>
    public const int Keep = 100;

    /// <summary>되돌리던 중 앱이 꺼졌을 때, 파일이 표시보다 이만큼 뒤에 바뀌었으면 사용자가 고친 것으로 본다.</summary>
    private static readonly TimeSpan OurWrites = TimeSpan.FromMinutes(2);

    private sealed record Doing(string Id, DateTimeOffset At);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Lock _gate = new();

    private string Folder(string roomId) =>
        RoomStore.IsRoomId(roomId) ? Path.Combine(dataFolder(), FolderName, roomId) : throw new ArgumentException("방 ID 모양이 아닙니다.", nameof(roomId));

    private JsonFile<List<TurnMark>> MarksFile(string roomId) => new(Path.Combine(Folder(roomId), "marks.json"), Json);
    private JsonFile<UndoStep> StepFile(string roomId, string step) => new(Path.Combine(Folder(roomId), step, "step.json"), Json);
    private JsonFile<Doing> DoingFile(string roomId) => new(DoingPath(roomId), Json);
    private string DoingPath(string roomId) => Path.Combine(Folder(roomId), "doing.json");

    // ---- 지문 ----

    /// <summary>파일 내용의 지문. 없으면 <see cref="Gone"/>, 읽지 못하면 null.</summary>
    public static string? HashOf(string path)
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
            DoingFile(roomId).Write(new(id, DateTimeOffset.Now));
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

    public UndoStep? Step(string roomId, string id) => StepFile(roomId, id).Read().Value;

    /// <summary>그 지문이 떠 둔 내용과 같은지.</summary>
    public bool IsSaved(string roomId, UndoStep step, SavedFile file, string hash) =>
        hash == (file.Copy is null ? Gone : HashOf(Path.Combine(Folder(roomId), step.Id, file.Copy)));

    /// <summary>떠 둔 내용을 제자리에 놓는다 (그때 없던 파일이면 지운다). 이미 그 내용이면 건드리지 않는다. 못 놓으면 false.</summary>
    /// <param name="touch">수정 시각을 지금으로 — 내용이 바뀐 것을 빌드 도구가 알아보게. 아니면 떠 둘 때의 시각 그대로.</param>
    public bool Put(string roomId, UndoStep step, SavedFile file, bool touch)
    {
        try
        {
            if (file.Copy is null)
            {
                if (File.Exists(file.Path)) File.Delete(file.Path);
                return true;
            }
            var copy = Path.Combine(Folder(roomId), step.Id, file.Copy);
            if (HashOf(copy) is { } want && want != Gone && want == HashOf(file.Path)) return true;
            Directory.CreateDirectory(Path.GetDirectoryName(file.Path)!);
            File.Copy(copy, file.Path, overwrite: true);
            if (touch) File.SetLastWriteTimeUtc(file.Path, DateTime.UtcNow);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>모두 제자리로. 못 놓은 파일들 (없으면 자료도 지운다 — 남았으면 다음에 켤 때 다시 해 본다).</summary>
    public IReadOnlyList<string> PutBack(string roomId, UndoStep step)
    {
        var failed = step.Files.Where(f => !Put(roomId, step, f, touch: false)).Select(f => f.Path).ToList();
        if (failed.Count > 0) return failed;
        End(roomId);
        DeleteStep(roomId, step.Id);
        return [];
    }

    // ---- 치우기 ----

    /// <summary>되살리기를 끝낸다 — 떠 둔 파일을 모두 지운다. 제자리로 돌리지 못해 남은 것은 둔다.</summary>
    /// <param name="finished">끝난 되돌리기 ID들 — 그 표시가 못 지워져 남았으면 지금 지운다. 두면 다음에 켤 때 도중에 꺼진 것으로 보고 파일을 돌려놓는다.</param>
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

    public void DeleteStep(string roomId, string id)
    {
        var folder = Path.Combine(Folder(roomId), id);
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ---- 도중에 꺼진 앱 ----

    /// <summary>되돌리는 도중 앱이 꺼진 방이면 파일을 되돌리기 전으로 놓는다. 알릴 글 (할 일이 없었으면 null).</summary>
    /// <param name="finished">방에 이미 적힌 되돌리기 ID들 — 거기 있으면 끝난 되돌리기라 표시만 지운다.</param>
    /// <param name="session">그 되돌리기가 만들던 새 세션 (알릴 글이 있을 때만).</param>
    public string? Recover(string roomId, IEnumerable<string> finished, out string? session)
    {
        session = null;
        if (DoingFile(roomId).Read().Value is not { } doing) return null;
        if (finished.Contains(doing.Id))
        {
            End(roomId);
            return null;
        }
        if (Step(roomId, doing.Id) is not { } step)
        {
            End(roomId); // 표시는 step.json 뒤에 쓴다 — 없으면 사람이 지운 것
            return "답을 되돌리던 중 앱이 꺼졌는데 떠 둔 파일이 없어요 — 작업 폴더의 파일을 확인해 주세요.";
        }
        session = step.Session;
        var mine = step.Files.Where(f => ChangedAt(f.Path) is { } at && at > doing.At + OurWrites).Select(f => f.Path).ToList();
        var failed = PutBack(roomId, step with { Files = [.. step.Files.Where(f => !mine.Contains(f.Path))] });
        var text = "답을 되돌리던 중 앱이 꺼져서 파일을 되돌리기 전으로 놓았어요.";
        if (mine.Count > 0) text += $" 그 뒤에 고친 파일은 그대로 뒀어요: {string.Join(", ", mine)}";
        if (failed.Count > 0) text += $" 놓지 못한 파일이 있어요 (앱을 다시 켜면 또 해 봐요): {string.Join(", ", failed)}";
        return text;
    }

    private static DateTimeOffset? ChangedAt(string path) => File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;
}
