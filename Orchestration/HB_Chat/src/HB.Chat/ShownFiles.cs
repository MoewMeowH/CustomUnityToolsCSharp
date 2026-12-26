using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HB.Chat;

/// <summary>보여 준 파일 하나 (사본의 원래 이름 · 크기).</summary>
public sealed record ShownFile(string Name, long Bytes);

/// <summary>한 번에 보여 준 파일 묶음 — 사본 폴더의 목록 파일 그대로. Id는 폴더 이름.</summary>
public sealed record ShownBatch(string Id, DateTimeOffset At, string? Note, IReadOnlyList<ShownFile> Files);

/// <summary>화면에 그릴 파일 하나. Url이 null이면 사본이 지워진 것 (이름만 보인다). Doc은 문서(<see cref="ShownDocs"/>)의 글을 받는 주소.</summary>
public sealed record ShownFileView(string Name, long Bytes, bool Image, string? Url, string? Doc);

/// <summary>화면에 그릴 묶음 (files 알림).</summary>
public sealed record ShownView(string Id, DateTimeOffset At, string? Note, IReadOnlyList<ShownFileView> Files);

/// <summary>
/// 지휘자가 file_show로 보여 준 파일의 사본 (데이터 폴더 shown-files/&lt;방&gt;/&lt;묶음&gt;/) — 원본을 고치거나 지워도 보낸 때의 것이 남는다.
/// 사본 이름은 번호(0, 1 …)이고 원래 이름 · 크기 · 설명은 목록 파일에 있다. 목록 파일을 마지막에 써서, 없으면 쓰다 만 묶음이다.
/// </summary>
public static partial class ShownFiles
{
    public const int MaxFiles = Attachments.MaxPerMessage;
    public const long MaxBytes = Attachments.MaxBytes;
    public const int MaxNote = 300;

    /// <summary>방마다 남기는 사본 크기 — 넘으면 오래된 묶음부터 사본만 지운다.</summary>
    public const long MaxRoomBytes = 500L * 1024 * 1024;

    private const string ListFile = "list.json";

    /// <summary>작업 폴더 밖 파일을 거절하는 글 — 까닭을 가르면 그 파일이 있는지 · 얼마나 큰지 카드 없이 알아볼 수 있어 하나로 뭉친다.</summary>
    internal static readonly string OutsideRefused = "작업 폴더 밖 파일 가운데 보여 줄 수 없는 것이 있습니다 — 없는 파일 · 폴더 · 링크 · 네트워크 · 비밀 파일 · 앱 데이터 · " +
        $"{Size(MaxBytes)}를 넘는 파일 가운데 무엇인지는 알려 주지 않습니다.";

    private static readonly Lock Gate = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>보여 줄 파일 하나: 최종 경로 · 크기 · 카드로 묻고 보일지 (작업 폴더 · 이 방 임시 폴더 · <see cref="AllowedFolders"/> 밖이고 그림도 아닌 것).</summary>
    public sealed record Source(string Path, long Bytes, bool Ask);

    /// <summary>그 방의 사본 폴더 (절대 경로 — 데이터 폴더가 상대 경로여도 내려받기 응답이 연다).</summary>
    public static string Folder(string dataFolder, string roomId) => Path.GetFullPath(Path.Combine(dataFolder, "shown-files", roomId));

    /// <summary>작업 폴더 밖이어도 묻지 않는 폴더: 설정의 늘 허용 폴더와, 워크트리 방이면 원래 작업 폴더.</summary>
    public static IReadOnlyList<string> AllowedFolders(ChatOptions o, Room room)
    {
        var always = o.AppWrites?.Folders() ?? [];
        return room.Worktree is not null && RoomPaths.ConfigDir(o, room) is { } dir && WorkspaceStore.FinalFolder(dir) is { } origin ? [.. always, origin] : always;
    }

    /// <summary>
    /// 보여 줘도 되는 파일들인지 본다. 하나라도 걸리면 모두 보이지 않고, 걸린 파일마다 까닭을 준다 (밖 파일은 <see cref="OutsideRefused"/> 한 줄).
    /// 상대 경로는 작업 폴더 기준. 안 · 밖과 이름은 링크 · 짧은 이름이 풀린 최종 경로로 본다.
    /// </summary>
    /// <param name="allowed">묻지 않는 폴더의 최종 경로 (<see cref="AllowedFolders"/>). 거절 규칙은 다른 밖 파일과 같다.</param>
    public static (IReadOnlyList<Source> Files, string? Error) Check(IReadOnlyList<string> paths, string? note, string workspace, string sessionId, string dataFolder,
        IReadOnlyList<string>? allowed = null)
    {
        if (paths.Count is 0 or > MaxFiles) return ([], $"파일은 한 번에 1~{MaxFiles}개입니다 ({paths.Count}개).");
        if (note?.Length > MaxNote) return ([], $"설명은 {MaxNote}자까지입니다 ({note.Length}자).");
        if (WorkspaceStore.FinalFolder(workspace) is not { } root) return ([], "작업 폴더의 실제 경로를 확인하지 못했습니다.");
        var data = WorkspaceStore.FinalFolder(dataFolder);
        var files = new List<Source>();
        var bad = new List<string>();
        var hidden = false;
        foreach (var path in paths)
        {
            var (file, why) = CheckOne(path, workspace, root, sessionId, data, allowed ?? []);
            if (file is null && why is null) hidden = true;
            else if (file is null) bad.Add($"{path}: {why}");
            else if (!files.Any(f => string.Equals(f.Path, file.Path, StringComparison.OrdinalIgnoreCase))) files.Add(file);
        }
        if (hidden) bad.Add(OutsideRefused);
        return bad.Count > 0 ? ([], string.Join("\n", bad)) : (files, null);
    }

    /// <summary>걸렸는데 까닭이 null이면 밖 파일이라 말하지 않는 것.</summary>
    private static (Source? File, string? Why) CheckOne(string path, string workspace, string root, string sessionId, string? data, IReadOnlyList<string> allowed)
    {
        if (string.IsNullOrWhiteSpace(path)) return (null, "빈 경로입니다.");
        if (RoomRelay.Printable(path) != path || path.Contains('\n')) return (null, "보이지 않는 글자가 든 경로는 받지 않습니다.");
        string full;
        try { full = Path.IsPathRooted(path) ? path : Path.Combine(root, path.Trim()); }
        catch (ArgumentException) { return (null, "경로 모양이 올바르지 않습니다."); }
        // 작업 폴더가 링크로 등록돼 있어도 그 경로로 쓴 파일은 작업 폴더 파일이다
        var typed = Path.TrimEndingDirectorySeparator(workspace.Replace('/', '\\'));
        if (WorkspaceStore.SameOrInside(full.Replace('/', '\\'), typed)) full = root + full[typed.Length..];
        string? Trusted(string at) => WorkspaceStore.SameOrInside(at, root) ? root : TempFolder(at, sessionId);
        if (WorkspaceStore.FinalReadTarget(full, out var final) is { } bad) return (null, WorkspaceStore.Full(full) is { } asked && Trusted(asked) is not null ? bad : null);
        var trusted = Trusted(final);
        (Source?, string?) No(string why) => (null, trusted is null ? null : why);
        if (RoomRelay.Printable(final) != final) return No("보이지 않는 글자가 든 이름은 받지 않습니다."); // 짧은 이름으로 넘긴 것
        if (data is not null && WorkspaceStore.SameOrInside(final, data) && !WorkspaceStore.SameOrInside(root, data)) return No("앱 데이터 폴더의 파일은 보여 주지 않습니다.");
        var parts = (trusted is null ? final : final[trusted.Length..]).Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.SkipLast(1).FirstOrDefault(p => AgyRelay.SecretFolders.Contains(p, StringComparer.OrdinalIgnoreCase)) is { } folder)
            return No($"{folder} 폴더의 파일은 보여 주지 않습니다.");
        if (AgyRelay.LooksSecret(parts[^1]) || AgyRelay.SecretFolders.Contains(parts[^1], StringComparer.OrdinalIgnoreCase))
            return No("비밀이 든 것처럼 보이는 파일(.env · .mcp*.json · *.local.json · 키 · 자격 증명)은 보여 주지 않습니다.");
        long bytes;
        try { bytes = new FileInfo(final).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return No("파일을 읽지 못했습니다."); }
        if (bytes > MaxBytes) return No($"너무 큽니다 ({Size(bytes)}, 상한 {Size(MaxBytes)}).");
        return (new Source(final, bytes, trusted is null && !Attachments.IsImage(final) && !allowed.Any(f => WorkspaceStore.SameOrInside(final, f))), null);
    }

    /// <summary>이 방 세션의 임시 폴더(&lt;임시&gt;/claude/&lt;폴더 해시&gt;/&lt;세션&gt;) 안이면 그 폴더. 다른 방 것이면 null.</summary>
    private static string? TempFolder(string final, string sessionId)
    {
        if (WorkspaceStore.FinalFolder(Path.Combine(Path.GetTempPath(), "claude")) is not { } temp || !WorkspaceStore.SameOrInside(final, temp)) return null;
        var parts = final[temp.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 2 && string.Equals(parts[1], sessionId, StringComparison.OrdinalIgnoreCase) ? Path.Combine(temp, parts[0], parts[1]) : null;
    }

    /// <summary>사본을 뜬다. 하나라도 실패하면 뜬 것을 지우고 던진다 (IOException · UnauthorizedAccessException).</summary>
    public static ShownBatch Save(string dataFolder, string roomId, IReadOnlyList<Source> files, string? note, DateTimeOffset now, long maxRoomBytes = MaxRoomBytes)
    {
        if (!RoomStore.IsRoomId(roomId)) throw new InvalidOperationException("방 ID 모양이 아닙니다.");
        var room = Folder(dataFolder, roomId);
        var stem = now.ToLocalTime().ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        lock (Gate)
        {
            var id = stem;
            for (var i = 1; Directory.Exists(Path.Combine(room, id)); i++) id = $"{stem}-{i}";
            var folder = Directory.CreateDirectory(Path.Combine(room, id)).FullName;
            ShownBatch batch;
            try
            {
                var saved = files.Select((f, i) => new ShownFile(Path.GetFileName(f.Path), Copy(f.Path, Path.Combine(folder, Number(i))))).ToList();
                batch = new ShownBatch(id, now, string.IsNullOrWhiteSpace(note) ? null : note.Trim(), saved);
                File.WriteAllText(Path.Combine(folder, ListFile), JsonSerializer.Serialize(batch, Json));
            }
            catch
            {
                try { Directory.Delete(folder, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }
            try { Trim(room, id, maxRoomBytes); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // 못 비운 자리는 다음에 — 방금 뜬 사본은 남긴다
            return batch;
        }
    }

    /// <summary>검사 뒤에 커지는 파일(로그 등)도 상한까지만 뜬다.</summary>
    private static long Copy(string from, string to)
    {
        using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var target = new FileStream(to, FileMode.CreateNew, FileAccess.Write);
        var buffer = new byte[81920];
        long total = 0;
        for (int read; (read = source.Read(buffer)) > 0;)
        {
            if ((total += read) > MaxBytes) throw new IOException($"{Path.GetFileName(from)}: 복사하는 사이 {Size(MaxBytes)}를 넘었습니다.");
            target.Write(buffer, 0, read);
        }
        return total;
    }

    private static void Trim(string room, string keep, long max)
    {
        var batches = new DirectoryInfo(room).GetDirectories().Where(d => IdShape().IsMatch(d.Name)).OrderBy(d => d.Name, StringComparer.Ordinal)
            .Select(d => (d.Name, Files: d.GetFiles().Where(f => f.Name != ListFile).ToList())).ToList();
        var total = batches.Sum(b => b.Files.Sum(f => f.Length));
        foreach (var file in batches.Where(b => b.Name != keep).TakeWhile(_ => total > max).SelectMany(b => b.Files))
        {
            var size = file.Length;
            try { file.Delete(); total -= size; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>그 방의 묶음. 번호 모양이 아니거나 없거나 목록을 못 읽으면 null.</summary>
    public static ShownBatch? Find(string dataFolder, string roomId, string? id)
    {
        if (!RoomStore.IsRoomId(roomId) || id is null || !IdShape().IsMatch(id)) return null;
        try { return JsonSerializer.Deserialize<ShownBatch>(File.ReadAllText(Path.Combine(Folder(dataFolder, roomId), id, ListFile)), Json); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>사본 파일 경로와 원래 이름 (없거나 지워졌으면 null).</summary>
    public static (string Path, string Name)? Copied(string dataFolder, string roomId, string? id, int index)
    {
        if (Find(dataFolder, roomId, id) is not { } batch || index < 0 || index >= batch.Files.Count) return null;
        var path = CopyPath(dataFolder, roomId, batch.Id, index);
        return File.Exists(path) ? (path, batch.Files[index].Name) : null;
    }

    private static string CopyPath(string dataFolder, string roomId, string id, int index) => Path.Combine(Folder(dataFolder, roomId), id, Number(index));

    public static ShownView View(string dataFolder, string roomId, ShownBatch batch) => new(batch.Id, batch.At, batch.Note,
        [.. batch.Files.Select((f, i) =>
        {
            string? Url(string handler) => $"/Room/{roomId}?handler={handler}&batch={batch.Id}&file={Number(i)}";
            var kept = File.Exists(CopyPath(dataFolder, roomId, batch.Id, i));
            return new ShownFileView(f.Name, f.Bytes, Attachments.IsImage(f.Name), kept ? Url("Shown") : null, kept && ShownDocs.IsDoc(f.Name) ? Url("ShownDoc") : null);
        })]);

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes}B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#}KB",
        _ => $"{bytes / 1024.0 / 1024:0.#}MB",
    };

    private static string Number(int index) => index.ToString(CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^\d{8}-\d{6}-\d{3}(-\d{1,4})?$")]
    private static partial Regex IdShape();
}
