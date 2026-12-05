using System.Security.Cryptography;
using System.Text;

namespace HB.Orchestration.Agents.Work;

/// <summary>
/// 작업 실행 전후 git 스냅샷. 사용자 인덱스 · HEAD · 브랜치 · stash를 건드리지 않는다 —
/// 실행 폴더의 임시 인덱스(GIT_INDEX_FILE)에 HEAD를 읽고 범위만 <c>add -A</c>(gitignore 따름) → write-tree → commit-tree → refs/hb-work/&lt;runId&gt;/before|after.
/// after는 같은 임시 인덱스를 갱신한다 (stat 캐시로 빠르고, 같은 초 안 수정은 git의 racy 검사에 맡긴다).
/// 실행 중 HEAD · 사용자 인덱스 내용 · before ref가 바뀌면 GitTampered (자동 복구 없음, 그 실행의 work_revert 막힘).
/// </summary>
public sealed class WorkSnapshot(string gitTop, string scope, string runDir, string runId)
{
    public string GitTop { get; } = gitTop;
    public string Scope { get; } = scope;
    public string IndexFile { get; } = Path.Combine(runDir, "index");
    public string? BeforeCommit { get; private set; }
    public string? AfterCommit { get; private set; }
    public long UntrackedBytesAdded { get; private set; }
    public bool GitTampered { get; private set; }
    public string? TamperDetail { get; private set; }
    public Dictionary<string, string> AfterRawSha256 { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, DateTimeOffset> AddedCreatedUtc { get; } = new(StringComparer.Ordinal);

    /// <summary>before 때 git 설정 · 훅 지문 (<see cref="ConfigFingerprintAsync"/>).</summary>
    public string? ConfigFingerprint { get; private set; }

    public const string ConfigChanged = "git 설정 · 훅이 실행 전과 다름 — 필터를 도는 git을 돌리지 않음 (git config --list --show-origin · 훅 폴더를 직접 확인)";

    private (string? Head, string? Symbolic, string IndexHash)? _beforeState;

    private string Pathspec => GitRunner.ScopePathspec(Scope);
    private Dictionary<string, string?> TempIndex => new() { ["GIT_INDEX_FILE"] = IndexFile };

    /// <summary>git 판별 결과. Note는 결과 글에 붙일 안내 (git 없음 · workdir 저장소만).</summary>
    public sealed record Detection(bool IsGit, string? GitTop, string? Scope, string? Error, string? Note);

    /// <summary>
    /// 먼저 방 루트에서 <c>rev-parse --show-toplevel</c> — 성공이면 git (범위 = 방 루트). 방 루트가 git 아님이고 workdir가 다르면 workdir에서 한 번 더 —
    /// 성공이면 그 저장소 최상위가 범위 (방 루트 안이어야 함). 판별은 종료 코드 128 + LC_ALL=C stderr "not a git repository".
    /// git 실행 파일이 없으면 git 아님과 같게 경고 실행, 그 밖 오류(dubious ownership · 손상)는 거절.
    /// </summary>
    public static async Task<Detection> DetectAsync(string roomRootReal, string workdirReal, CancellationToken ct)
    {
        var first = await TopLevelAsync(roomRootReal, ct);
        if (first.Error is not null) return new Detection(false, null, null, first.Error, null);
        if (first.NotFound) return new Detection(false, null, null, null, "git을 찾지 못해 diff · 되돌리기 없음");
        if (first.Top is { } top)
        {
            var rel = Path.GetRelativePath(top, roomRootReal);
            return new Detection(true, top, rel == "." ? "" : rel.Replace('\\', '/'), null, null);
        }
        if (!workdirReal.Equals(roomRootReal, StringComparison.OrdinalIgnoreCase))
        {
            var second = await TopLevelAsync(workdirReal, ct);
            if (second.Error is not null) return new Detection(false, null, null, second.Error, null);
            if (second.Top is { } inner)
            {
                if (!WorkPaths.IsSameOrUnder(roomRootReal, inner))
                    return new Detection(false, null, null, "workdir 저장소의 최상위가 방 작업 폴더 밖입니다.", null);
                return new Detection(true, inner, "", null, "방 루트는 git 밖 — workdir 저장소만 스냅샷");
            }
        }
        return new Detection(false, null, null, null, null);
    }

    private static async Task<(string? Top, bool NotFound, string? Error)> TopLevelAsync(string dir, CancellationToken ct)
    {
        var r = await GitRunner.RunAsync(dir, ["rev-parse", "--show-toplevel"], null, null, TimeSpan.FromSeconds(15), ct);
        if (r.NotFound) return (null, true, null);
        if (r.ExitCode == 128 && r.StderrTail.Contains("not a git repository", StringComparison.OrdinalIgnoreCase)) return (null, false, null);
        if (!r.Ok) return (null, false, "git 저장소 판별 실패 — " + r.Describe("rev-parse"));
        try { return (WorkPaths.RealPath(r.Text.Replace('/', Path.DirectorySeparatorChar)), false, null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, false, $"git 최상위 경로를 읽지 못했습니다 ({ex.Message})"); }
    }

    /// <summary>before 스냅샷 (임시 인덱스 · tree · commit · ref) + 메타데이터 기록. 실패면 InvalidOperationException (시간 초과 포함).</summary>
    public async Task CaptureBeforeAsync(CancellationToken ct)
    {
        ConfigFingerprint = await ConfigFingerprintAsync(GitTop, ct);
        _beforeState = await ReadStateAsync(ct);
        var head = _beforeState.Value.Head;
        Check(await Git(head is null ? ["read-tree", "--empty"] : ["read-tree", head], TempIndex, ct), "read-tree");

        var untracked = await Git(["ls-files", "-o", "--exclude-standard", "-z", "--", Pathspec], TempIndex, ct);
        Check(untracked, "ls-files -o");
        foreach (var rel in Split(untracked.Output))
            try { UntrackedBytesAdded += new FileInfo(Path.Combine(GitTop, rel)).Length; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        BeforeCommit = await CommitAsync("before", ct);

        // 되돌리기가 checkout 모양(autocrlf 등) 대신 실행 전 작업 트리 줄 끝으로 쓰게 기록한다 (임시 인덱스 = 추적 + 범위 안 새 파일).
        var eol = await Git(["ls-files", "--eol", "-z", "--", Pathspec], TempIndex, ct);
        Check(eol, "ls-files --eol");
        await File.WriteAllTextAsync(Path.Combine(runDir, EolFileName),
            string.Concat(ParseEolListing(eol.Output).Select(e => $"{e.Eol}\t{e.Path}\0")), ct);
    }

    /// <summary>before 때 작업 트리 줄 끝 기록 파일 (실행 기록 폴더 안, "lf|crlf|mixed\t경로\0" 반복).</summary>
    public const string EolFileName = "eol";

    /// <summary>줄 끝 기록 (경로 → lf · crlf · mixed). 기록 파일이 없는 실행이면 null.</summary>
    public static Dictionary<string, string>? ReadEol(string runDir)
    {
        var path = Path.Combine(runDir, EolFileName);
        if (!File.Exists(path)) return null;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in File.ReadAllText(path).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            if (entry.IndexOf('\t') is var tab and > 0) map[entry[(tab + 1)..]] = entry[..tab];
        return map;
    }

    /// <summary><c>ls-files --eol -z</c> 한 줄("i/lf    w/crlf  attr/…\t경로")에서 작업 트리 줄 끝이 lf · crlf · mixed인 것만.</summary>
    private static IEnumerable<(string Eol, string Path)> ParseEolListing(byte[] output)
    {
        foreach (var entry in Split(output))
        {
            var tab = entry.IndexOf('\t');
            if (tab < 0) continue;
            var worktree = entry[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(t => t.StartsWith("w/", StringComparison.Ordinal));
            if (worktree is "w/lf" or "w/crlf" or "w/mixed") yield return (worktree[2..], entry[(tab + 1)..]);
        }
    }

    /// <summary>after 스냅샷 + 메타데이터 비교 + 바뀐 경로의 원본 바이트 해시 · 새 파일 만든 시각. 실패면 InvalidOperationException.</summary>
    public async Task CaptureAfterAsync(CancellationToken ct)
    {
        if (BeforeCommit is null || _beforeState is null) throw new InvalidOperationException("before 스냅샷이 없습니다.");
        if (await ConfigFingerprintAsync(GitTop, ct) != ConfigFingerprint) throw new InvalidOperationException(ConfigChanged);
        AfterCommit = await CommitAsync("after", ct);

        var now = await ReadStateAsync(ct);
        var was = _beforeState.Value;
        var changes = new List<string>();
        if (now.Head != was.Head) changes.Add($"HEAD {Short(was.Head)} → {Short(now.Head)}");
        if (now.Symbolic != was.Symbolic) changes.Add($"브랜치 {was.Symbolic ?? "(분리)"} → {now.Symbolic ?? "(분리)"}");
        if (now.IndexHash != was.IndexHash) changes.Add("사용자 인덱스(staged) 내용");
        var beforeRef = await Git(["rev-parse", "--verify", "-q", $"refs/hb-work/{runId}/before"], null, ct);
        if (beforeRef.Text != BeforeCommit) changes.Add($"refs/hb-work/{runId}/before");
        if (changes.Count > 0) (GitTampered, TamperDetail) = (true, string.Join(" · ", changes));

        foreach (var entry in await DiffTreeAsync(GitTop, BeforeCommit, AfterCommit, ct))
        {
            if (entry.NewMode is not ("100644" or "100755")) continue;
            var full = Path.Combine(GitTop, entry.Path.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                var info = new FileInfo(full);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                AfterRawSha256[entry.Path] = await RawSha256Async(full, ct);
                if (entry.OldMode == "000000") AddedCreatedUtc[entry.Path] = info.CreationTimeUtc;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* 건너뜀 — 되돌리기에서 충돌로 남는다 */ }
        }
    }

    /// <summary>diff를 파일로 흘리고 name-status 목록을 돌려준다. 실패면 InvalidOperationException (호출자는 DiffIncomplete만).</summary>
    public async Task<IReadOnlyList<string>> WriteDiffAsync(string diffPath, CancellationToken ct)
    {
        if (BeforeCommit is null || AfterCommit is null) throw new InvalidOperationException("스냅샷이 없습니다.");
        await using (var file = new FileStream(diffPath, FileMode.Create, FileAccess.Write, FileShare.Read))
            Check(await GitRunner.RunAsync(GitTop, ["diff", "--binary", "--no-ext-diff", "--no-textconv", "--no-color", BeforeCommit, AfterCommit, "--", Pathspec],
                null, file, PerCallLimit, ct), "diff");
        var names = await Git(["diff", "--name-status", "-z", "--no-renames", "--no-ext-diff", "--no-textconv", "--no-color", BeforeCommit, AfterCommit, "--", Pathspec], null, ct);
        Check(names, "diff --name-status");
        var parts = Split(names.Output);
        var list = new List<string>();
        for (var i = 0; i + 1 < parts.Count; i += 2) list.Add($"{parts[i]} {parts[i + 1]}");
        return list;
    }

    /// <summary>임시 인덱스 지움 (실패 무시).</summary>
    public void DeleteIndex()
    {
        foreach (var path in new[] { IndexFile, IndexFile + ".lock" })
            try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>ref 하나 지우기 (before 실패 정리 · 되돌리기 완료). 성공 여부.</summary>
    public static async Task<bool> DeleteRefAsync(string gitTop, string runId, string which, CancellationToken ct) =>
        (await GitRunner.RunAsync(gitTop, ["update-ref", "-d", $"refs/hb-work/{runId}/{which}"], null, null, TimeSpan.FromSeconds(10), ct)).Ok;

    private async Task<string> CommitAsync(string which, CancellationToken ct)
    {
        Check(await Git(["add", "-A", "--", Pathspec], TempIndex, ct), "add -A");
        var tree = await Git(["write-tree"], TempIndex, ct);
        Check(tree, "write-tree");
        var commit = await Git(["-c", "user.name=hb-work", "-c", "user.email=hb-work@localhost", "-c", "commit.gpgSign=false",
            "commit-tree", tree.Text, "-m", $"hb-work {runId} {which}"], null, ct);
        Check(commit, "commit-tree");
        Check(await Git(["update-ref", $"refs/hb-work/{runId}/{which}", commit.Text], null, ct), "update-ref");
        return commit.Text;
    }

    /// <summary>HEAD OID · symbolic ref · 사용자 인덱스 내용 해시 (ls-files -s -z — 바이트가 아니라 내용: 편집기의 git status가 stat만 새로 써도 같게).</summary>
    private async Task<(string? Head, string? Symbolic, string IndexHash)> ReadStateAsync(CancellationToken ct)
    {
        var head = await Git(["rev-parse", "--verify", "-q", "HEAD"], null, ct);
        if (head.TimedOut) throw new InvalidOperationException(head.Describe("rev-parse HEAD"));
        var symbolic = await Git(["symbolic-ref", "-q", "HEAD"], null, ct);
        if (symbolic.TimedOut) throw new InvalidOperationException(symbolic.Describe("symbolic-ref"));
        var indexPath = await Git(["rev-parse", "--git-path", "index"], null, ct);
        Check(indexPath, "rev-parse --git-path index");
        var userIndex = Path.IsPathRooted(indexPath.Text) ? indexPath.Text : Path.Combine(GitTop, indexPath.Text);
        string indexHash;
        if (!File.Exists(userIndex)) indexHash = "없음";
        else
        {
            var listed = await Git(["ls-files", "-s", "-z"], null, ct);
            Check(listed, "ls-files -s");
            indexHash = Convert.ToHexStringLower(SHA256.HashData(listed.Output));
        }
        return (head.Ok ? head.Text : null, symbolic.Ok ? symbolic.Text : null, indexHash);
    }

    /// <summary>
    /// 필터 · 훅을 부를 수 있는 git 설정 지문: <c>config --list --show-origin</c>(모든 범위 · include 포함) + 훅 폴더 파일 이름 · 내용.
    /// 셸 · MCP 서버가 바꾼 설정의 필터 명령을 마무리 · 되돌리기의 git이 샌드박스 밖에서 돌리지 않게, 실행 전 값과 다르면 멈춘다.
    /// </summary>
    public static async Task<string> ConfigFingerprintAsync(string gitTop, CancellationToken ct)
    {
        var config = await GitRunner.RunAsync(gitTop, ["config", "--list", "--show-origin", "-z"], null, null, PerCallLimit, ct);
        Check(config, "config --list");
        var hooksPath = await GitRunner.RunAsync(gitTop, ["rev-parse", "--git-path", "hooks"], null, null, PerCallLimit, ct);
        Check(hooksPath, "rev-parse --git-path hooks");
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(config.Output);
        var hooks = Path.IsPathRooted(hooksPath.Text) ? hooksPath.Text : Path.Combine(gitTop, hooksPath.Text);
        if (Directory.Exists(hooks))
            foreach (var file in Directory.EnumerateFiles(hooks).Order(StringComparer.Ordinal))
            {
                sha.AppendData(Encoding.UTF8.GetBytes("\0" + Path.GetFileName(file) + "\0"));
                sha.AppendData(await File.ReadAllBytesAsync(file, ct));
            }
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    public sealed record TreeChange(string OldMode, string NewMode, string OldOid, string NewOid, string Status, string Path);

    /// <summary><c>diff-tree -r -z --no-renames a b</c> (GitTop 상대 경로).</summary>
    public static async Task<IReadOnlyList<TreeChange>> DiffTreeAsync(string gitTop, string a, string b, CancellationToken ct)
    {
        var r = await GitRunner.RunAsync(gitTop, ["diff-tree", "-r", "-z", "--no-renames", "--no-ext-diff", "--no-textconv", "--no-color", a, b], null, null, PerCallLimit, ct);
        Check(r, "diff-tree");
        var parts = Split(r.Output);
        var list = new List<TreeChange>();
        for (var i = 0; i + 1 < parts.Count; i += 2)
        {
            var head = parts[i].TrimStart(':').Split(' ');
            if (head.Length < 5) throw new InvalidOperationException($"diff-tree 출력 형식이 다릅니다: {parts[i]}");
            list.Add(new TreeChange(head[0], head[1], head[2], head[3], head[4], parts[i + 1]));
        }
        return list;
    }

    public static async Task<string> RawSha256Async(string file, CancellationToken ct)
    {
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }

    private Task<GitResult> Git(IReadOnlyList<string> args, IReadOnlyDictionary<string, string?>? env, CancellationToken ct) =>
        GitRunner.RunAsync(GitTop, args, env, null, PerCallLimit, ct);

    /// <summary>git 한 번의 상한. 단계 상한(before 45초 · 마무리 60초)은 호출자가 ct(CancelAfter)로 쥔다.</summary>
    private static readonly TimeSpan PerCallLimit = TimeSpan.FromMinutes(5);

    private static void Check(GitResult r, string what)
    {
        if (!r.Ok) throw new InvalidOperationException(r.Describe(what));
    }

    private static List<string> Split(byte[] output) =>
        [.. Encoding.UTF8.GetString(output).Split('\0', StringSplitOptions.RemoveEmptyEntries)];

    private static string Short(string? oid) => oid is null ? "(없음)" : oid[..Math.Min(10, oid.Length)];
}
