using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace HB.Chat;

/// <summary>
/// 워크트리 방에 복사하는 git 밖 지시 · 훅 · 설정 (사용자 결정 "복사해서 씀"). 워크트리에는 추적 파일만 오므로 원래 폴더의 미추적 · 무시된
/// 지시(CLAUDE.md …) · .claude · .codex · .agents를 복사하고, 복사한 바이트의 SHA-256을 데이터 폴더 worktrees/overlay-&lt;ID&gt;.json에 적는다.
/// 실행 전에 다시 맞춘다: 사본이 복사한 그대로면 원래 것을 따라가고(바뀜 · 지워짐), 워크트리에서 고친 사본은 덮지 않고 알린다.
/// 원래 작업 폴더가 하위 폴더면 그 폴더 것도 워크트리 안 같은 하위 폴더로 복사한다 — CLI는 프로젝트 설정(훅)을 실행 폴더의 .claude에서만 읽었다
/// (claude 2.1.346 실측: 하위 폴더 cwd에서 루트 .claude 훅은 안 돎, 명령 · CLAUDE.md는 위로 찾아 읽음).
/// </summary>
public sealed class WorktreeOverlay(string dataFolder)
{
    /// <summary>복사하는 파일 (폴더 바로 아래).</summary>
    public static readonly IReadOnlyList<string> Files =
    [
        "CLAUDE.md", "CLAUDE.local.md", "AGENTS.md", "AGENTS.override.md",
        "PROJECT.md", "PROJECT_DIRECTION.md", "MISTAKES.md", "REVIEW_GUIDELINES.md",
        ".mcp.json", GitChanges.IgnoreFile,
    ];

    /// <summary>복사하는 폴더 (통째로 — <see cref="SkipFolders"/> · 링크 · .git 이름은 뺀다).</summary>
    public static readonly IReadOnlyList<string> Folders = [".claude", ".codex", ".agents"];

    /// <summary>복사하지 않는 하위 폴더 이름 — CLI 자체 워크트리(.claude/worktrees) · 파이썬 캐시.</summary>
    private static readonly string[] SkipFolders = ["worktrees", "__pycache__", ".git"];

    public const long MaxFileBytes = 4 * 1024 * 1024;
    public const int MaxFiles = 2000;

    /// <summary>복사 후보를 찾으며 들어가는 폴더 수 상한 (빈 하위 폴더가 많아도 순회가 끝없이 늘지 않게).</summary>
    public const int MaxFolders = 1000;

    // 실행 전마다 같은 파일을 다시 읽지 않게: 경로 → (크기, 수정 시각, SHA-256). 맞추기(Sync)에서만 쓴다 — 정리 판정은 늘 다시 읽는다
    private readonly ConcurrentDictionary<string, (long Length, DateTime WrittenUtc, string Hash)> _hashes = new(StringComparer.OrdinalIgnoreCase);
    // 워크트리 ID → 사본 지문 (실행 열쇠가 부를 때마다 기록 파일을 읽지 않게, 저장 · 지우기 때 고침)
    private readonly ConcurrentDictionary<string, string> _revisions = new(StringComparer.Ordinal);

    /// <summary>후보 찾기 결과 — 폴더를 못 읽었거나 상한에 걸렸으면 Complete가 거짓 (없어진 사본 지우기를 하지 않는다).</summary>
    private sealed class Scan
    {
        public bool Complete = true;
        public int Folders;
    }

    /// <summary>맞춘 결과: 사본 지문(<see cref="Revision"/> — 바뀌면 쉬는 실행을 새로 띄운다) · 알릴 말.</summary>
    public sealed record SyncResult(string Revision, IReadOnlyList<string> Notices);

    /// <summary>정리 전에 걷어 낸 사본 (실패하면 되돌린다).</summary>
    public sealed record Staged(string WorktreeId, string Root, string Folder, IReadOnlyList<string> Paths);

    private string ManifestPath(string id) => Path.Combine(dataFolder, "worktrees", $"overlay-{id}.json");
    private string StagingFolder(string id) => Path.Combine(dataFolder, "worktrees", "staging", id);

    /// <summary>
    /// 원래 폴더 → 워크트리로 맞춘다 (만들 때 · 실행 전). 같은 워크트리를 동시에 부르지 않는다 (<see cref="WorktreeService"/>가 워크트리마다 잠근다).
    /// 쓰기(새 사본 · 바뀐 원래 것 따라가기 · 없어진 사본 지우기)가 있으면 그 전에 <paramref name="trackedOf"/>로 브랜치에 추적된 경로를 묻는다 —
    /// 추적된 파일은 사본이 아니므로 쓰지 않고 기록에서 뺀다 (사본을 워크트리에서 커밋한 경우). 답을 못 받으면 이번에는 아무것도 쓰지 않는다.
    /// </summary>
    /// <param name="trackedOf">pathspec 목록 → 그 안의 추적 경로 (저장소 루트 기준 '/', 모르면 null).</param>
    public async Task<SyncResult> SyncAsync(WorktreeRef wt, string configDir, Func<IReadOnlyList<string>, Task<IReadOnlySet<string>?>> trackedOf,
        CancellationToken ct)
    {
        var manifest = Load(wt.Id);
        var before = Fingerprint(manifest);
        var notices = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        var pairs = new List<(string Source, string Prefix)> { (wt.RepoRoot, "") };
        if (!string.IsNullOrEmpty(wt.SubPath)) pairs.Add((configDir, wt.SubPath.TrimEnd('/') + "/"));
        // 원래 폴더를 다 보지 못했으면(폴더 없음 · 못 읽음 · 상한) 없어진 사본 지우기를 하지 않는다 — 드라이브가 잠깐 빠졌다고 사본을 지우지 않게
        var scan = new Scan { Complete = pairs.All(p => Directory.Exists(p.Source)) };
        var writes = new List<(string Key, string File, string Target, string Hash)>();
        foreach (var (source, prefix) in pairs)
        {
            foreach (var (file, rel) in Candidates(source, scan))
            {
                ct.ThrowIfCancellationRequested();
                var key = prefix + rel;
                seen.Add(key);
                if (++count > MaxFiles)
                {
                    notices.Add($"복사할 지시 · 설정 파일이 {MaxFiles}개를 넘어 나머지는 복사하지 않았습니다.");
                    scan.Complete = false;
                    break;
                }
                var target = Path.Combine(wt.Root, key.Replace('/', Path.DirectorySeparatorChar));
                if (WhyNotTarget(wt.Root, target) is { } bad)
                {
                    notices.Add($"{key}: {bad} — 복사하지 않았습니다.");
                    continue;
                }
                string sourceHash;
                try
                {
                    if (new FileInfo(file).Length > MaxFileBytes) { notices.Add($"{key}: {MaxFileBytes / 1024 / 1024}MB가 넘어 복사하지 않았습니다."); continue; }
                    sourceHash = CachedHash(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { notices.Add($"{key}: 원래 파일을 읽지 못했습니다 ({ex.Message})."); continue; }
                if (manifest.TryGetValue(key, out var copied))
                {
                    if (File.Exists(target))
                    {
                        if (TryCachedHash(target) != copied) { notices.Add($"{key}: 워크트리에서 고친 사본이라 원래 파일로 덮지 않았습니다."); continue; }
                        if (sourceHash == copied) continue;
                    }
                }
                else if (File.Exists(target) || Directory.Exists(target)) continue; // 브랜치에 추적된 파일 · 사용자가 만든 파일 — 건드리지 않는다
                writes.Add((key, file, target, sourceHash));
            }
        }
        if (scan.Folders > MaxFolders) notices.Add($"복사할 폴더가 {MaxFolders}개를 넘어 나머지는 보지 않았습니다.");
        // 원래 폴더에서 없어진 사본: 복사한 그대로면 지운다, 고쳤으면 남기고 기록에서 뺀다 (이제 사용자 파일)
        var gone = scan.Complete ? manifest.Keys.Where(k => !seen.Contains(k)).ToList() : [];
        if (writes.Count > 0 || gone.Count > 0)
        {
            var tracked = await trackedOf([.. pairs.SelectMany(p => Files.Concat(Folders).Select(n => p.Prefix + n))]);
            if (tracked is null)
            {
                notices.Add("브랜치에 커밋된 파일인지 확인하지 못해 이번에는 사본을 맞추지 않았습니다.");
                return new SyncResult(before, notices);
            }
            foreach (var (key, file, target, hash) in writes)
            {
                ct.ThrowIfCancellationRequested();
                if (tracked.Contains(key))
                {
                    if (manifest.Remove(key)) notices.Add($"{key}: 브랜치에 커밋된 파일이라 이제 사본으로 다루지 않습니다.");
                    continue;
                }
                if (Copy(file, target, notices, key)) manifest[key] = hash;
            }
            foreach (var key in gone)
            {
                var target = Path.Combine(wt.Root, key.Replace('/', Path.DirectorySeparatorChar));
                if (tracked.Contains(key)) notices.Add($"{key}: 브랜치에 커밋된 파일이라 이제 사본으로 다루지 않습니다.");
                else if (File.Exists(target) && WhyNotTarget(wt.Root, target) is null && TryHash(target) == manifest[key])
                    try { File.Delete(target); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { notices.Add($"{key}: 원래 파일이 없어져 사본을 지우려 했지만 못 했습니다 ({ex.Message})."); continue; }
                else if (File.Exists(target)) notices.Add($"{key}: 원래 파일이 없어졌지만 워크트리에서 고친 사본이라 남겼습니다.");
                manifest.Remove(key);
            }
        }
        var after = Fingerprint(manifest);
        if (after != before) Save(wt.Id, manifest);
        return new SyncResult(after, notices);
    }

    /// <summary>
    /// 지금 사본 지문 (실행 열쇠용 — 파일을 다시 읽지 않는다, 한 번 읽은 뒤에는 메모리). 기록을 못 읽으면 빈 글이고 기억하지 않는다 —
    /// 실행 전 맞추기가 까닭을 보이며 막는다.
    /// </summary>
    public string Revision(string worktreeId)
    {
        try { return _revisions.GetOrAdd(worktreeId, id => Fingerprint(Load(id))); }
        catch (IOException) { return ""; }
    }

    /// <summary>
    /// 정리 판정: 미추적 줄 중 복사한 그대로인 사본은 변경에서 뺀다. 남길 까닭(그 밖의 변경 · 고친 사본 — 무시된 사본도 본다)이 있으면 Why, 없으면 걷어 낼 사본 경로.
    /// </summary>
    public (string? Why, IReadOnlyList<string> Untouched) Classify(string worktreeId, string root, IReadOnlyList<GitEntry> entries)
    {
        Dictionary<string, string> manifest;
        try { manifest = Load(worktreeId); }
        catch (BrokenManifestException ex) { return (ex.Message, []); } // 다시 해도 같다 — 남기고 알린다
        var untouched = new List<string>();
        var other = new List<string>();
        foreach (var e in entries)
        {
            var full = Path.Combine(root, e.Path.Replace('/', Path.DirectorySeparatorChar));
            if (e.Untracked && manifest.TryGetValue(e.Path, out var copied) && WhyNotTarget(root, full) is null && TryHash(full) == copied) untouched.Add(e.Path);
            else other.Add(e.Path);
        }
        if (other.Count > 0)
            return ($"커밋 안 한 변경이 있습니다 ({other.Count}개 — {string.Join(", ", other.Take(3))}{(other.Count > 3 ? " …" : "")}).", []);
        // git 무시 파일로 복사한 사본(settings.local.json 등)은 상태에 안 나온다 — 고쳤으면 남긴다
        foreach (var (key, copied) in manifest)
        {
            var full = Path.Combine(root, key.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full) && TryHash(full) != copied) return ($"워크트리에서 고친 지시 · 설정 사본이 있습니다 ({key}).", []);
        }
        return (null, untouched);
    }

    /// <summary>복사한 그대로인 사본을 데이터 폴더로 옮긴다 (force 없는 worktree remove가 미추적 파일로 막히지 않게). 옮기기 직전에 다시 대조한다.</summary>
    public Staged Stage(string worktreeId, string root, IReadOnlyList<string> paths)
    {
        var manifest = Load(worktreeId);
        var folder = StagingFolder(worktreeId);
        var moved = new List<string>();
        try
        {
            foreach (var rel in paths)
            {
                var from = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
                if (!manifest.TryGetValue(rel, out var copied) || WhyNotTarget(root, from) is not null || TryHash(from) != copied)
                    throw new IOException($"걷어 내려던 사본이 그사이 바뀌었습니다: {rel}");
                var to = Path.Combine(folder, rel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(from, to, overwrite: true);
                moved.Add(rel);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Restore(new Staged(worktreeId, root, folder, moved));
            throw;
        }
        return new Staged(worktreeId, root, folder, moved);
    }

    /// <summary>
    /// 걷어 낸 사본을 되돌린다 — 그 자리가 비어 있을 때만 (그사이 생긴 파일은 덮지 않는다, 그 사본은 원래 폴더에 있으니 버린다).
    /// 옮기지 못한 것이 있으면 걷어 낸 폴더를 남기고 false — 다음 정리 · 켤 때(<see cref="RecoverStaged"/>) 다시 되돌린다.
    /// </summary>
    public bool Restore(Staged staged)
    {
        var all = true;
        foreach (var rel in staged.Paths)
        {
            var from = Path.Combine(staged.Folder, rel.Replace('/', Path.DirectorySeparatorChar));
            var to = Path.Combine(staged.Root, rel.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                if (!File.Exists(from) || File.Exists(to) || Directory.Exists(to)) continue;
                if (!Directory.Exists(staged.Root)) { all = false; continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(from, to);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { all = false; }
        }
        if (all) TryDeleteFolder(staged.Folder);
        return all;
    }

    /// <summary>앱이 정리 도중 죽어 남은 걷어 낸 사본: 워크트리가 아직 있으면 되돌린다(못 되돌리면 IOException — 정리를 멈춘다), 없으면 버린다.</summary>
    public void RecoverStaged(string worktreeId, string root)
    {
        var folder = StagingFolder(worktreeId);
        if (!Directory.Exists(folder)) return;
        if (!Directory.Exists(root)) { TryDeleteFolder(folder); return; }
        var paths = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/')).ToList();
        if (!Restore(new Staged(worktreeId, root, folder, paths)))
            throw new IOException($"걷어 낸 사본을 워크트리로 되돌리지 못했습니다 ({folder}).");
    }

    /// <summary>워크트리가 없어진 뒤: 걷어 낸 사본 · 기록을 지운다.</summary>
    public void Forget(string worktreeId)
    {
        _revisions.TryRemove(worktreeId, out _);
        TryDeleteFolder(StagingFolder(worktreeId));
        try { File.Delete(ManifestPath(worktreeId)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// 원래 폴더의 복사 후보: (전체 경로, 폴더 기준 '/' 경로). 링크 · 재분석 지점은 따라가지 않는다.
    /// 폴더를 못 읽거나 <see cref="MaxFolders"/>를 넘으면 <paramref name="scan"/>을 불완전으로 둔다.
    /// </summary>
    private static IEnumerable<(string File, string Rel)> Candidates(string source, Scan scan)
    {
        if (!Directory.Exists(source)) yield break;
        foreach (var name in Files)
        {
            var file = Path.Combine(source, name);
            if (File.Exists(file) && !IsLink(file)) yield return (file, name);
        }
        foreach (var name in Folders)
        {
            var dir = Path.Combine(source, name);
            if (!Directory.Exists(dir) || IsLink(dir)) continue;
            var pending = new Stack<string>([dir]);
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                if (++scan.Folders > MaxFolders)
                {
                    scan.Complete = false;
                    yield break;
                }
                IEnumerable<string> subs, files;
                try
                {
                    subs = Directory.GetDirectories(current);
                    files = Directory.GetFiles(current);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    scan.Complete = false;
                    continue;
                }
                foreach (var sub in subs)
                    if (!IsLink(sub) && !SkipFolders.Contains(Path.GetFileName(sub), StringComparer.OrdinalIgnoreCase)) pending.Push(sub);
                foreach (var file in files)
                    if (!IsLink(file)) yield return (file, Path.GetRelativePath(source, file).Replace('\\', '/'));
            }
        }
    }

    /// <summary>
    /// 워크트리 안 대상 경로가 쓸 만한지: 루트 안이고, 루트에서 그 파일까지 어느 폴더 · 파일도 링크가 아님 — 지휘자가 사본 폴더를 정션으로 바꿔
    /// 앱이 워크트리 밖(예: ~/.claude)에 쓰게 하지 못하게.
    /// </summary>
    private static string? WhyNotTarget(string root, string target)
    {
        var full = Path.GetFullPath(target);
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!WorkspaceStore.SameOrInside(full, rootFull) || string.Equals(full, rootFull, StringComparison.OrdinalIgnoreCase)) return "워크트리 밖 경로";
        if (full.Split(['\\', '/']).Any(p => p.Equals(".git", StringComparison.OrdinalIgnoreCase))) return ".git 이름";
        try
        {
            if (File.Exists(full) && IsLink(full)) return "링크 파일";
            for (var dir = Path.GetDirectoryName(full); dir is not null && dir.Length > rootFull.Length; dir = Path.GetDirectoryName(dir))
                if (Directory.Exists(dir) && IsLink(dir)) return "링크 폴더를 거침";
            if (IsLink(rootFull)) return "워크트리 루트가 링크";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "속성을 읽지 못함"; }
        return null;
    }

    private static bool Copy(string from, string to, List<string> notices, string key)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(from, to, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notices.Add($"{key}: 복사하지 못했습니다 ({ex.Message}).");
            return false;
        }
    }

    private static bool IsLink(string path)
    {
        try { return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    private static string Hash(string file)
    {
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    private static string? TryHash(string file)
    {
        try { return Hash(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>크기 · 수정 시각이 지난번과 같으면 기억한 해시 (맞추기 전용).</summary>
    private string CachedHash(string file)
    {
        var info = new FileInfo(file);
        var (length, written) = (info.Length, info.LastWriteTimeUtc);
        if (_hashes.TryGetValue(file, out var hit) && hit.Length == length && hit.WrittenUtc == written) return hit.Hash;
        var hash = Hash(file);
        _hashes[file] = (length, written, hash);
        return hash;
    }

    private string? TryCachedHash(string file)
    {
        try { return CachedHash(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string Fingerprint(Dictionary<string, string> manifest) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            string.Join("\n", manifest.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value)))))[..16];

    /// <summary>복사한 사본 기록. 못 읽으면 IOException — 빈 기록으로 이어 가면 앱이 복사한 파일을 사용자가 만든 것으로 보고, 저장하면 기록을 덮는다.</summary>
    private Dictionary<string, string> Load(string id)
    {
        var read = new JsonFile<Dictionary<string, string>>(ManifestPath(id), JsonSerializerOptions.Default).Read();
        if (read.Error is not null)
        {
            var why = $"사본 기록을 읽지 못했습니다 ({ManifestPath(id)}): {read.Error}";
            throw read.State == JsonState.Broken
                ? new BrokenManifestException(why + " — 이 파일을 다른 곳으로 옮기면 지금 워크트리의 사본은 그대로 두고 이어 갑니다.")
                : new IOException(why);
        }
        return new(read.Value ?? [], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>사본 기록이 깨졌다 — 잠김과 달리 사람이 고치기 전에는 다시 읽어도 같다.</summary>
    private sealed class BrokenManifestException(string message) : IOException(message);

    private void Save(string id, Dictionary<string, string> manifest)
    {
        Directory.CreateDirectory(Path.Combine(dataFolder, "worktrees"));
        AtomicFile.WriteAllText(ManifestPath(id), JsonSerializer.Serialize(manifest));
        _revisions[id] = Fingerprint(manifest);
    }

    private static void TryDeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
