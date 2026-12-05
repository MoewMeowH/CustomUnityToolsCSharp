using System.Security.Cryptography;

namespace HB.Orchestration.Agents.Work;

/// <summary>
/// 방 루트의 제어 파일 — 다음 턴의 Claude · 서버 · Codex가 샌드박스 없이 읽는 설정 · 훅 · 지시 (gitignore된 것 포함).
/// 실행 전 사본을 실행 기록 폴더에 두고, 마무리에서 바뀐 것을 되돌린다 (바뀐 내용 → 사본, 새로 생긴 것 → 실행 기록 폴더로 옮김).
/// 링크 · 정션은 따라가지 않고 대상 문자열만 비교한다 (바뀌면 되돌리지 않고 알린다). 훅이 부르는 스크립트가 이 목록 밖이면 보호되지 않는다.
/// </summary>
public sealed class WorkControlFiles(string roomRoot, string runDir)
{
    public static readonly IReadOnlyList<string> Files = [".mcp.json", "CLAUDE.md", "CLAUDE.local.md", "AGENTS.md", "hb-modes.json"];
    public static readonly IReadOnlyList<string> Dirs = [".claude", ".codex", ".agents"];

    /// <summary>사본을 뜨지 않는 폴더 (Claude Code 에이전트 worktree — 저장소 사본이라 크다).</summary>
    private static readonly IReadOnlyList<string> Skipped = [".claude/worktrees"];

    public const int MaxFiles = 5000;
    public const long MaxBytes = 64L * 1024 * 1024;

    private string CopyRoot => Path.Combine(runDir, "control");
    private string MovedRoot => Path.Combine(runDir, "control-added");

    private sealed record Entry(bool IsLink, string? Sha256, string? LinkTarget);

    private Dictionary<string, Entry>? _before;

    /// <summary>실행 전 목록 · 사본. 상한을 넘거나 읽지 못하면 InvalidOperationException (호출자는 Codex를 띄우지 않는다).</summary>
    public void Capture()
    {
        var found = Scan();
        long bytes = 0;
        foreach (var (rel, entry) in found)
        {
            if (entry.IsLink) continue;
            var source = Full(roomRoot, rel);
            var copy = Full(CopyRoot, rel);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(source, copy, overwrite: false);
                bytes += new FileInfo(copy).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"제어 파일 사본 실패: {rel} ({ex.Message})");
            }
            if (bytes > MaxBytes) throw new InvalidOperationException($"제어 파일이 {MaxBytes / (1024 * 1024)} MB를 넘습니다.");
        }
        _before = found;
    }

    /// <summary>
    /// 바뀐 제어 파일을 실행 전으로. 돌려주는 줄은 결과 글 맨 위에 붙는다 (빈 목록 = 바뀐 것 없음).
    /// 실패는 예외 없이 줄로 (마무리를 멈추지 않는다).
    /// </summary>
    public IReadOnlyList<string> Restore()
    {
        if (_before is null) return [];
        Dictionary<string, Entry> now;
        try { now = Scan(); }
        catch (InvalidOperationException ex) { return [$"제어 파일 확인 실패 — 직접 확인 필요 ({ex.Message})"]; }

        var lines = new List<string>();
        foreach (var (rel, entry) in now)
        {
            var was = _before.GetValueOrDefault(rel);
            if (was == entry) continue;
            if (entry.IsLink || was?.IsLink == true)
            {
                lines.Add($"{rel}: 링크 · 정션이 생기거나 바뀜 — 자동으로 되돌리지 않음, 직접 확인");
                continue;
            }
            if (was is null)
            {
                // 실행 중 새로 생긴 파일: 지우지 않고 실행 기록 폴더로 옮긴다.
                lines.Add(Try(rel, () =>
                {
                    var target = Full(MovedRoot, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Move(Full(roomRoot, rel), target);
                }, $"{rel}: 새로 생김 → 실행 기록 폴더로 옮김 ({Full(MovedRoot, rel)})"));
                continue;
            }
            lines.Add(Try(rel, () => CopyBack(rel), $"{rel}: 바뀜 → 실행 전 내용으로 되돌림"));
        }
        foreach (var (rel, was) in _before)
        {
            if (now.ContainsKey(rel)) continue;
            if (was.IsLink) { lines.Add($"{rel}: 링크 · 정션이 사라짐 — 자동으로 되돌리지 않음, 직접 확인"); continue; }
            lines.Add(Try(rel, () => CopyBack(rel), $"{rel}: 지워짐 → 실행 전 내용으로 되살림"));
        }
        return lines;
    }

    private void CopyBack(string rel)
    {
        var target = Full(roomRoot, rel);
        if (WorkPaths.ReparseAncestor(roomRoot, rel) is { } link) throw new IOException($"상위 폴더 '{link}'가 링크 · 정션");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (Directory.Exists(target)) throw new IOException("지금 같은 이름의 폴더가 있음");
        File.Copy(Full(CopyRoot, rel), target, overwrite: true);
    }

    private static string Try(string rel, Action action, string done)
    {
        try { action(); return done; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return $"{rel}: 되돌리기 실패 — 직접 확인 ({ex.Message})"; }
    }

    /// <summary>목록 파일 · 폴더 아래 파일 (방 루트 기준, '/' 구분). 링크 · 정션은 따라가지 않고 그 자리 하나로.</summary>
    private Dictionary<string, Entry> Scan()
    {
        var found = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var name in Files) Add(found, name, new FileInfo(Full(roomRoot, name)));
            foreach (var name in Dirs) Walk(found, name, new DirectoryInfo(Full(roomRoot, name)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"제어 파일을 읽지 못했습니다 ({ex.Message})");
        }
        return found;
    }

    private static void Walk(Dictionary<string, Entry> found, string rel, DirectoryInfo dir)
    {
        if (!dir.Exists) return;
        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) { found[rel] = new Entry(true, null, dir.LinkTarget ?? "?"); return; }
        if (Skipped.Contains(rel, StringComparer.OrdinalIgnoreCase)) return;
        foreach (var item in dir.EnumerateFileSystemInfos())
        {
            var childRel = rel + "/" + item.Name;
            if (item is DirectoryInfo sub) Walk(found, childRel, sub);
            else Add(found, childRel, (FileInfo)item);
        }
    }

    private static void Add(Dictionary<string, Entry> found, string rel, FileInfo file)
    {
        if (!file.Exists)
        {
            // 같은 이름의 폴더 · 폴더 링크 (목록 파일 자리에 생긴 것)
            var asDir = new DirectoryInfo(file.FullName);
            if (asDir.Exists) found[rel] = new Entry(true, null, (asDir.Attributes & FileAttributes.ReparsePoint) != 0 ? asDir.LinkTarget ?? "?" : "(폴더)");
            return;
        }
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0) { found[rel] = new Entry(true, null, file.LinkTarget ?? "?"); return; }
        if (found.Count >= MaxFiles) throw new IOException($"제어 파일이 {MaxFiles:N0}개를 넘습니다");
        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        found[rel] = new Entry(false, Convert.ToHexStringLower(SHA256.HashData(stream)), null);
    }

    private static string Full(string root, string rel) => Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
}
