using System.Text;
using System.Text.RegularExpressions;

namespace HB.Chat;

/// <summary>
/// 대화 글에 적힌 파일 경로를 방 작업 폴더의 실제 파일로 찾고, 글로만 읽는다 (프로그램을 띄우지 않는다).
/// 글은 믿을 수 없다 — 작업 폴더 밖 · 링크나 junction을 지나는 경로 · .git · .ssh · .codex 안 · 비밀이 든 것처럼 보이는 이름은 없는 파일로 친다.
/// </summary>
public static partial class WorkspaceFiles
{
    public const long MaxBytes = 1024 * 1024;

    /// <summary>한 번에 묻는 경로 수 · 경로 하나의 글자 수.</summary>
    public const int MaxRefs = 300, MaxRefChars = 400;

    /// <summary>글 속 경로 하나가 가리키는 파일. Path는 작업 폴더 기준 '/' 경로.</summary>
    public sealed record Found(string Path, int? Line);

    /// <summary>끝의 :줄 · :줄:칸 · :줄-줄 · #L줄.</summary>
    [GeneratedRegex(@"(?::([0-9]{1,7})(?:[:\-–][0-9]{1,7})?|#L([0-9]{1,7})(?:-L?[0-9]{1,7})?)$")]
    private static partial Regex LineRegex();

    /// <summary>
    /// 글 속 경로들 → 있는 파일. 정확한 경로가 먼저고, 아니면 git 파일 목록에서 그 이름(또는 그 경로로 끝나는 것)이 하나뿐일 때만.
    /// listed가 null을 주면(저장소 아님 · 시간 넘김) 정확한 경로만 찾는다. 못 찾은 것은 결과에 없다.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, Found>> FindAsync(string workspace, IEnumerable<string> refs, Func<Task<IReadOnlyList<string>?>> listed)
    {
        var found = new Dictionary<string, Found>(StringComparer.Ordinal);
        var left = new List<(string Ref, string Path, int? Line)>();
        foreach (var text in refs.Where(r => r is { Length: > 0 and <= MaxRefChars }).Distinct(StringComparer.Ordinal).Take(MaxRefs))
        {
            var (path, line) = Split(workspace, text);
            if (path.Length == 0) continue;
            if (Open(workspace, path) is not null) found[text] = new(path, line);
            else if (!Path.IsPathRooted(path)) left.Add((text, path, line));
        }
        if (left.Count == 0 || await listed() is not { } files) return found;
        var names = left.ToLookup(l => FileName(l.Path), StringComparer.OrdinalIgnoreCase);
        var hits = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var file in files)
            foreach (var l in names[FileName(file)])
                if (EndsWithPath(file, l.Path)) (hits.TryGetValue(l.Ref, out var set) ? set : hits[l.Ref] = new(StringComparer.OrdinalIgnoreCase)).Add(file);
        foreach (var (text, _, line) in left)
        {
            if (!hits.TryGetValue(text, out var set)) continue;
            var real = set.Where(f => Open(workspace, f) is not null).Take(2).ToList(); // 목록에는 지운 파일도 있다
            if (real.Count == 1) found[text] = new(real[0], line);
        }
        return found;
    }

    /// <summary>글 속 경로 → 작업 폴더 기준 '/' 경로와 줄. 작업 폴더 안의 전체 경로는 앞을 뗀다.</summary>
    private static (string Path, int? Line) Split(string workspace, string text)
    {
        text = text.Trim();
        int? line = null;
        if (LineRegex().Match(text) is { Success: true } m)
        {
            line = int.Parse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
            text = text[..m.Index];
        }
        var path = text.Replace('\\', '/');
        var root = Path.TrimEndingDirectorySeparator(workspace).Replace('\\', '/') + "/";
        if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) path = path[root.Length..];
        else if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        return (path, line);
    }

    private static string FileName(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static bool EndsWithPath(string file, string tail) =>
        file.EndsWith(tail, StringComparison.OrdinalIgnoreCase) && (file.Length == tail.Length || file[file.Length - tail.Length - 1] == '/');

    /// <summary>안의 파일을 보이지 않는 폴더 (저장소 내부 · 로그인 정보).</summary>
    private static readonly string[] HiddenFolders = [".git", ".ssh", ".codex"];

    /// <summary>화면에 내주어도 되는 파일이면 그 파일. 찾을 때와 열 때 모두 이것으로 본다.</summary>
    public static FileInfo? Open(string? workspace, string? rel) =>
        Inside(workspace, rel) is { } file && !rel!.Split('/').Intersect(HiddenFolders, StringComparer.OrdinalIgnoreCase).Any() && !AgyRelay.LooksSecret(file.Name) ? file : null;

    /// <summary>
    /// 작업 폴더 기준 '/' 경로가 가리키는 있는 파일. 작업 폴더 밖 · 경로 중간의 링크나 junction · Windows가 다르게 읽는 이름이면 null.
    /// </summary>
    internal static FileInfo? Inside(string? workspace, string? rel)
    {
        if (string.IsNullOrWhiteSpace(workspace) || string.IsNullOrEmpty(rel) || rel.Contains('\\') || rel.Contains(':') || rel.StartsWith('/')) return null;
        var parts = rel.Split('/');
        // 끝 점 · 공백은 Windows가 지워 다른 이름이 되고(bin. → bin), ~는 8.3 짧은 이름(REVIEW~1)이라 이름 검사를 비켜 간다
        if (parts.Any(p => p.Length == 0 || p == "." || p == ".." || p.EndsWith('.') || p.EndsWith(' ') || p.Contains('~'))) return null;
        string root, full;
        try
        {
            root = Path.GetFullPath(workspace);
            full = Path.GetFullPath(Path.Combine(root, Path.Combine(parts)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        // 정규화가 경로를 바꿨으면(위에서 못 거른 OS 규칙) 거절 — 검사한 이름과 여는 이름이 같아야 한다
        if (!string.Equals(Path.GetRelativePath(root, full).Replace(Path.DirectorySeparatorChar, '/'), rel, StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var file = new FileInfo(full);
            if (!file.Exists || file.LinkTarget is not null) return null;
            // 파일 바로 위부터 작업 폴더 아래까지 링크 · junction이 하나라도 있으면 거절 (작업 폴더 밖이 보이지 않게).
            // 작업 폴더 자신은 사용자가 고른 자리라 링크여도 받는다.
            for (var dir = file.Directory; dir is not null && !SamePath(dir.FullName, root); dir = dir.Parent)
                if (dir.LinkTarget is not null) return null;
            return file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>파일 글 (UTF-8 · BOM · 아니면 이 PC의 ANSI). 글이 아니거나 너무 크거나 못 읽으면 Why.</summary>
    public static (string? Text, string? Why) Read(FileInfo file)
    {
        if (file.Length > MaxBytes) return (null, $"파일이 {MaxBytes / 1024 / 1024}MB를 넘어 여기서 열지 않습니다.");
        byte[] bytes;
        try { bytes = File.ReadAllBytes(file.FullName); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, $"파일을 읽지 못했습니다: {ex.Message}"); }
        var utf16 = bytes is [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..];
        if (!utf16 && bytes.AsSpan().Contains((byte)0)) return (null, "글 파일이 아니라 여기서 열지 않습니다.");
        try { return (Decode(bytes, new UTF8Encoding(false, throwOnInvalidBytes: true)), null); }
        catch (DecoderFallbackException) { return (Decode(bytes, Terminals.AnsiEncoding), null); }
    }

    private static string Decode(byte[] bytes, Encoding encoding)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), encoding, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }
}
