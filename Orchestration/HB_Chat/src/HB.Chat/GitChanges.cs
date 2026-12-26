using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace HB.Chat;

/// <summary>
/// git 변경 한 줄 (porcelain v1). Path · OldPath는 저장소 루트 기준 '/' 경로. Index · Work는 두 칸 상태 글자(' ' · M · A · D · R · C · U · ?).
/// </summary>
public sealed record GitEntry(char Index, char Work, string Path, string? OldPath = null)
{
    public bool Untracked => Index == '?';

    /// <summary>인덱스(staged)에 올라간 변경.</summary>
    public bool Staged => Index is not (' ' or '?' or '!');

    /// <summary>화면 한 글자: 인덱스 쪽이 있으면 그것, 아니면 작업 트리 쪽 (미추적은 ?).</summary>
    public char Shown => Untracked ? '?' : Index != ' ' ? Index : Work;
}

/// <summary>
/// 저장소 변경: 루트(전체 경로) · 줄 전부 · 오류(git 없음 · 저장소 아님 · 시간 넘김 — 있으면 줄은 비어 있음) ·
/// HEAD 커밋 시각(없으면 null — 그 전 편집 기록은 이미 커밋된 일이라 출처 판정에서 뺀다).
/// </summary>
public sealed record GitStatus(string? Root, IReadOnlyList<GitEntry> Entries, string? Error, DateTimeOffset? HeadAt = null)
{
    /// <summary>저장소 루트 <see cref="GitChanges.IgnoreFile"/>로 숨긴 미추적 줄 수.</summary>
    public int Hidden { get; init; }

    /// <summary>저장소 설정에만 있어 끄고 읽은 필터 이름 — 그 파일들은 실제와 다르게 보일 수 있다.</summary>
    public IReadOnlyList<string> FiltersOff { get; init; } = [];
}

/// <summary>
/// 곁칸 변경 탭 · 같은 저장소 경고용 git 읽기. git CLI를 인자 목록으로(셸 없이) 부르고, GIT_OPTIONAL_LOCKS=0으로 status가 인덱스 잠금을 잡지 않게 한다
/// (지휘자가 같은 저장소에서 git add · commit을 돌리는 중일 수 있다). 읽기만 한다.
/// </summary>
public sealed class GitChanges
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>작업 폴더 → 저장소 루트를 기억하는 시간.</summary>
    public static readonly TimeSpan RootCache = TimeSpan.FromMinutes(5);

    /// <summary>diff · 새 파일 내용 상한 (글자 수 — 넘으면 앞부분만, git 출력은 이만큼만 읽고 끝낸다).</summary>
    public const int MaxDiffChars = 200 * 1024;

    /// <summary>필터를 보려고 읽는 git 설정의 상한 (글자) — 화면이 저절로 되풀이해 읽는다. 넘으면 다 보지 못한 것이라 변경을 읽지 않는다.</summary>
    internal const int MaxConfigChars = 1024 * 1024;

    private readonly string _git;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (DateTimeOffset At, string? Root)> _roots = new(StringComparer.OrdinalIgnoreCase);
    // 같은 폴더를 동시에 물으면 git 하나를 함께 기다린다 · 한꺼번에 띄우는 git은 4개까지 (워크트리 방이 많으면 폴더 수만큼 git이 뜬다)
    // 묻는 git마다 번호를 붙인다 — 도는 사이 그 폴더 기억을 지웠으면(InvalidateRoot가 대기 줄을 뺌) 답을 기억하지 않는다
    private readonly Dictionary<string, (long Fetch, Task<string?> Task)> _pendingRoots = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _rootSlots = new(4);
    private long _nextFetch;

    /// <param name="git">git 실행 파일 (시험용, 비우면 PATH의 git).</param>
    public GitChanges(string? git = null) => _git = git ?? "git";

    /// <summary>
    /// 폴더가 든 저장소 루트 (전체 경로, 플랫폼 구분자). 저장소가 아니거나 git이 없거나 시간을 넘기면 null.
    /// git이 답한 결과(저장소 · 저장소 아님)만 <see cref="RootCache"/> 동안 기억한다 — git 없음 · 시간 넘김은 기억하지 않는다 (/self-review sub C3).
    /// ct는 이 호출의 기다림만 끊는다 (함께 기다리는 다른 호출의 git은 그대로 돈다).
    /// </summary>
    public async Task<string?> RootAsync(string folder, CancellationToken ct = default)
    {
        Task<string?> task;
        lock (_gate)
        {
            if (_roots.TryGetValue(folder, out var hit) && DateTimeOffset.Now - hit.At < RootCache) return hit.Root;
            if (_pendingRoots.TryGetValue(folder, out var pending)) task = pending.Task;
            else
            {
                var fetch = ++_nextFetch;
                task = FetchRootAsync(folder, fetch);
                _pendingRoots[folder] = (fetch, task);
            }
        }
        return await task.WaitAsync(ct);
    }

    private async Task<string?> FetchRootAsync(string folder, long fetch)
    {
        await Task.Yield(); // 잠금 안에서 불리므로 git은 잠금 밖에서
        try
        {
            await _rootSlots.WaitAsync();
            try
            {
                if (!Directory.Exists(folder)) return null; // 없는 작업 폴더로 git을 띄우면 '찾지 못함'과 같은 예외가 난다
                var now = DateTimeOffset.Now;
                var (exit, output, _, _) = await RunAsync(folder, ["rev-parse", "--show-toplevel"], CancellationToken.None);
                if (exit < 0) return null;
                var root = exit == 0 && output.Trim() is { Length: > 0 } top ? Path.GetFullPath(top) : null;
                lock (_gate)
                    if (_pendingRoots.TryGetValue(folder, out var mine) && mine.Fetch == fetch) _roots[folder] = (now, root); // 도는 사이 지운 폴더면 기억하지 않는다
                return root;
            }
            finally { _rootSlots.Release(); }
        }
        finally
        {
            lock (_gate)
                if (_pendingRoots.TryGetValue(folder, out var pending) && pending.Fetch == fetch) _pendingRoots.Remove(folder);
        }
    }

    /// <summary>폴더와 그 안 폴더의 루트 기억을 지운다 (워크트리를 만들거나 치운 뒤 — 같은 경로가 다른 저장소가 되거나 사라진다).</summary>
    public void InvalidateRoot(string folder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        lock (_gate)
        {
            foreach (var key in _roots.Keys.Where(k => WorkspaceStore.SameOrInside(k, full)).ToList()) _roots.Remove(key);
            foreach (var key in _pendingRoots.Keys.Where(k => WorkspaceStore.SameOrInside(k, full)).ToList()) _pendingRoots.Remove(key);
        }
    }

    /// <summary>폴더가 든 저장소 전체의 변경 (미추적 포함, 줄 전부 — 화면 상한은 부르는 쪽이) · HEAD 커밋 시각.</summary>
    public async Task<GitStatus> StatusAsync(string folder, CancellationToken ct = default)
    {
        if (!Directory.Exists(folder)) return new(null, [], "작업 폴더가 없어요.");
        var root = await RootAsync(folder, ct);
        if (root is null) return new(null, [], _missing ? "git을 찾지 못했어요." : "git 저장소가 아니거나 git이 답하지 않았어요.");
        var filters = await FiltersAsync(root, ct);
        if (filters.Error is not null) return new(root, [], filters.Error);
        // ignore-submodules=dirty: 서브모듈 안에서 따로 도는 git은 그 서브모듈 설정의 필터를 돌린다 (가리키는 커밋이 바뀐 것은 나온다)
        var (exit, output, error, _) = await RunAsync(root, ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignore-submodules=dirty"], ct, config: filters.Config);
        if (exit != 0) return new(root, [], "git status 실패: " + FirstLine(error));
        var (headExit, head, _, _) = await RunAsync(root, ["log", "-1", "--format=%ct"], ct);
        DateTimeOffset? headAt = headExit == 0 && long.TryParse(head.Trim(), out var seconds) && seconds is > 0 and < 253402300799
            ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null; // 커밋이 없는 새 저장소면 null
        var entries = Parse(output);
        var hidden = 0;
        // 앱 전용 무시 파일 (결정 "앱 전용 무시 파일"): 미추적 줄만 숨긴다 — 추적 변경 · staged는 늘 보임 (인덱스 경고가 가려지지 않게).
        // gitignore 문법은 git이 풀게 한다: 무시 파일 패턴에 **맞는** 미추적 파일만 받아 그 줄을 뺀다 — 두 조회 사이에 누가 git add한 파일은
        // 이 목록에 없어 숨지 않는다 (빠진 것을 무시로 치지 않음, sub_self C8)
        var ignore = Path.Combine(root, IgnoreFile);
        if (entries.Any(e => e.Untracked) && File.Exists(ignore))
        {
            var (lsExit, matched, _, _) = await RunAsync(root, ["ls-files", "--others", "--ignored", "--exclude-from=" + ignore, "-z"], ct);
            if (lsExit == 0)
            {
                var hide = matched.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
                var shown = entries.Where(e => !e.Untracked || !hide.Contains(e.Path)).ToList();
                hidden = entries.Count - shown.Count;
                entries = shown;
            }
        }
        return new(root, entries, null, headAt) { Hidden = hidden, FiltersOff = filters.Off };
    }

    /// <summary>변경 탭에서 미추적 파일을 숨기는 앱 전용 무시 파일 (저장소 루트, gitignore 문법).</summary>
    public const string IgnoreFile = ".hbchatignore";

    /// <summary>
    /// 파일 하나의 diff (HEAD 대비 — staged와 작업 트리 둘 다). 미추적이면 파일 앞부분. 글(없으면 null)과 안내(이진 · 잘림 · 실패).
    /// entry는 <see cref="StatusAsync"/>가 돌려준 줄이어야 한다 (부르는 쪽이 확인 — 임의 경로를 읽지 않게).
    /// </summary>
    public async Task<(string? Text, string? Note)> DiffAsync(string root, GitEntry entry, CancellationToken ct = default)
    {
        if (entry.Untracked)
        {
            var full = Path.GetFullPath(Path.Combine(root, entry.Path));
            if (!full.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return (null, "저장소 밖 경로예요.");
            if (Directory.Exists(full)) return (null, "폴더예요.");
            try
            {
                if (new FileInfo(full).LinkTarget is not null || UnderLink(root, entry.Path)) return (null, ThroughLink);
                using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var buffer = new byte[Math.Min(fs.Length, MaxDiffChars)];
                var read = await fs.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
                if (buffer.AsSpan(0, Math.Min(read, 8000)).Contains((byte)0)) return (null, "이진 파일이에요.");
                var text = Encoding.UTF8.GetString(buffer, 0, read);
                return (string.Join('\n', text.Split('\n').Select(l => "+" + l.TrimEnd('\r'))), fs.Length > MaxDiffChars ? "앞부분만 보여요 (새 파일이 커요)." : "새 파일 (git이 아직 모름)");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, "읽지 못했어요: " + ex.Message); }
        }
        string[] paths = entry.OldPath is { } old ? [old, entry.Path] : [entry.Path];
        try { if (paths.Any(p => UnderLink(root, p))) return (null, ThroughLink); } // 파일 자신이 링크면 git이 가리키는 경로만 보인다
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, "읽지 못했어요: " + ex.Message); }
        var filters = await FiltersAsync(root, ct);
        if (filters.Error is not null) return (null, filters.Error);
        // textconv · 외부 diff · 서브모듈 안의 git: 저장소 설정에 적힌 프로그램을 돌리지 않게
        string[] options = ["--no-color", "--no-ext-diff", "--no-textconv", "--ignore-submodules=dirty", "--submodule=short", "--", .. paths];
        // 출력은 상한까지만 읽고 git을 끝낸다 — Unity 씬 · 프리팹 같은 큰 diff를 통째로 메모리에 올리지 않게 (/self-review sub C7)
        var (exit, output, error, cut) = await RunAsync(root, ["diff", "HEAD", .. options], ct, MaxDiffChars, filters.Config);
        var headError = exit != 0 ? FirstLine(error) : null;
        if (exit != 0) // HEAD가 없는 새 저장소: 인덱스 대비
            (exit, output, error, cut) = await RunAsync(root, ["diff", "--cached", .. options], ct, MaxDiffChars, filters.Config);
        if (exit != 0) return (null, "git diff 실패: " + FirstLine(error));
        if (output.Length == 0 && headError is not null) return (null, "git diff 실패: " + headError); // 개체가 빠진 부분 복제 등 — 차이가 없는 것이 아니다
        if (output.Length == 0) return (null, "보일 차이가 없어요 (모드만 바뀜 등).");
        return (output, cut ? "앞부분만 보여요 (차이가 커요)." : null);
    }

    private const string ThroughLink = "링크를 거치는 파일이라 내용을 보이지 않아요.";

    /// <summary>파일이 저장소 안의 링크 · 폴더 연결(junction) 아래에 있는지 — git은 폴더 연결을 보통 폴더로 보고 저장소 밖 내용을 읽는다. 저장소 루트 자신은 링크여도 된다.</summary>
    private static bool UnderLink(string root, string path)
    {
        var end = Path.TrimEndingDirectorySeparator(root).Length;
        for (var dir = new FileInfo(Path.GetFullPath(Path.Combine(root, path))).Directory; dir is not null && dir.FullName.Length > end; dir = dir.Parent)
            if (dir.LinkTarget is not null) return true;
        return false;
    }

    /// <summary>status · diff에 덮어쓸 필터 설정 (<see cref="FilterOverrides"/>). 읽지 못하면 Error — 그때는 status · diff를 돌리지 않는다.</summary>
    private async Task<(IReadOnlyList<(string Key, string Value)> Config, IReadOnlyList<string> Off, string? Error)> FiltersAsync(string root, CancellationToken ct)
    {
        var (exit, output, error, cut) = await RunAsync(root, ["config", "--show-scope", "-z", "--get-regexp", @"^(filter|lfs)\."], ct, MaxConfigChars);
        if (exit is not (0 or 1)) return ([], [], "git 설정을 읽지 못했어요: " + FirstLine(error)); // 1 = 맞는 설정이 없음
        if (cut) return ([], [], "저장소의 git 설정이 너무 커서 변경을 보지 않았어요.");
        var (config, off) = FilterOverrides(output);
        // UTF-8이 아닌 이름은 읽으면서 글자가 바뀌어 같은 이름으로 덮어쓸 수 없다
        if (config.Any(c => c.Key.Contains('\uFFFD'))) return ([], [], "저장소의 git 필터 이름에 읽을 수 없는 글자가 있어 변경을 보지 않았어요.");
        return (config, off, null);
    }

    /// <summary>
    /// `git config --show-scope -z --get-regexp ^(filter|lfs)\.` 출력 → 덮어쓸 설정과 꺼진 필터 이름. 저장소 설정(local · worktree)에 적힌 필터 명령은 돌리지 않는다:
    /// 같은 값이 사용자 · 시스템 설정에도 있으면(Git LFS 등) 그 값으로, 없으면 빈 값으로 덮는다.
    /// 저장소 설정에 lfs.extension.*이 있으면 사용자의 lfs 필터도 끈다 — git-lfs가 거기 적힌 명령을 돌린다.
    /// </summary>
    internal static (IReadOnlyList<(string Key, string Value)> Config, IReadOnlyList<string> Off) FilterOverrides(string z)
    {
        var trusted = new Dictionary<string, string>(StringComparer.Ordinal);
        var repo = new HashSet<string>(StringComparer.Ordinal);
        var lfsExtension = false;
        var parts = z.Split('\0');
        for (var i = 0; i + 1 < parts.Length; i += 2)
        {
            var kv = parts[i + 1].Split('\n', 2); // 값 없이 이름만 적은 설정은 줄바꿈이 없다 (참)
            var fromRepo = parts[i] is "local" or "worktree";
            if (kv[0].StartsWith("lfs.", StringComparison.Ordinal)) lfsExtension |= fromRepo && kv[0].StartsWith("lfs.extension.", StringComparison.OrdinalIgnoreCase);
            else if (fromRepo) repo.Add(kv[0]);
            else trusted[kv[0]] = kv.Length > 1 ? kv[1] : "true";
        }
        if (lfsExtension)
            foreach (var key in new[] { "filter.lfs.clean", "filter.lfs.process" })
                if (trusted.Remove(key)) repo.Add(key);
        var config = new List<(string, string)>();
        var off = new List<string>();
        foreach (var name in repo.Where(k => k.LastIndexOf('.') > "filter".Length).Select(k => k[..k.LastIndexOf('.')]).Distinct().Order(StringComparer.Ordinal))
        {
            var (clean, process, required) = (name + ".clean", name + ".process", name + ".required");
            string Trusted(string key) => trusted.GetValueOrDefault(key, "");
            foreach (var key in new[] { clean, process })
                if (repo.Contains(key)) config.Add((key, Trusted(key)));
            // process는 빈 값이어도 적혀 있으면 git이 clean을 쓰지 않는다 — 사용자 설정에 clean만 있어도 꺼진 것
            var isOff = Trusted(process) == "" && (repo.Contains(process) || repo.Contains(clean) && Trusted(clean) == "");
            if (isOff) off.Add(name["filter.".Length..]);
            if (isOff || repo.Contains(required)) config.Add((required, isOff || Trusted(required) == "" ? "false" : Trusted(required))); // 꺼진 필터가 필수면 git이 실패한다
        }
        return (config, off);
    }

    /// <summary>porcelain v1 -z 출력 → 줄들. 이름 바꿈(R · C)은 새 경로 다음에 옛 경로가 온다.</summary>
    public static IReadOnlyList<GitEntry> Parse(string z)
    {
        var parts = z.Split('\0');
        var list = new List<GitEntry>();
        for (var i = 0; i < parts.Length; i++)
        {
            var p = parts[i];
            if (p.Length < 4 || p[2] != ' ') continue;
            var (x, y, path) = (p[0], p[1], p[3..]);
            string? old = null;
            if ((x is 'R' or 'C' || y is 'R' or 'C') && i + 1 < parts.Length) old = parts[++i];
            list.Add(new GitEntry(x, y, path, old));
        }
        return list;
    }

    /// <summary>파일 목록을 기억하는 시간 · 받는 출력 상한 (넘으면 목록이 빠져 "하나뿐"을 알 수 없으므로 못 받은 것으로 친다).</summary>
    private static readonly TimeSpan FilesCache = TimeSpan.FromSeconds(30);
    private const int MaxFilesChars = 8 * 1024 * 1024;
    private (string Folder, DateTimeOffset At, Task<IReadOnlyList<string>?> Task)? _files; // 마지막으로 물은 폴더 하나만 (큰 저장소는 목록이 크다)

    /// <summary>폴더 아래 파일들 (추적 + 무시하지 않는 새 파일, 폴더 기준 '/' 경로 — 지운 파일도 있을 수 있다). 저장소가 아니거나 시간을 넘기면 null.</summary>
    public Task<IReadOnlyList<string>?> FilesAsync(string folder)
    {
        lock (_gate)
        {
            if (_files is { } hit && hit.Folder == folder && DateTimeOffset.Now - hit.At < FilesCache) return hit.Task;
            var task = ListAsync();
            _files = (folder, DateTimeOffset.Now, task);
            return task;
        }
        async Task<IReadOnlyList<string>?> ListAsync()
        {
            var (exit, output, _, cut) = await RunAsync(folder, ["ls-files", "-co", "--exclude-standard", "-z"], CancellationToken.None, MaxFilesChars);
            return exit == 0 && !cut ? output.Split('\0', StringSplitOptions.RemoveEmptyEntries) : null;
        }
    }

    /// <summary>마지막 실행에서 git을 찾지 못했는지.</summary>
    private volatile bool _missing;

    /// <summary>
    /// git 한 번. Exit &lt; 0이면 git이 답하지 않은 것(없음 · 시간 넘김). maxChars가 있으면 출력을 그만큼만 읽고 git을 끝낸다 (Cut = 잘림, Exit 0).
    /// config는 이번만 덮어쓸 git 설정. 부르는 쪽 ct가 취소되면 OperationCanceledException.
    /// </summary>
    private async Task<(int Exit, string Output, string Error, bool Cut)> RunAsync(string cwd, IReadOnlyList<string> args, CancellationToken ct, int? maxChars = null,
        IReadOnlyList<(string Key, string Value)>? config = null)
    {
        var psi = new ProcessStartInfo(_git)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // suppressBlankEmpty: 빈 문맥 줄도 ' '로 시작하게 — 변경 탭 줄 번호(DiffLines)가 사용자 전역 설정에 따라 밀리지 않게
        // fsmonitor · bareRepository: 화면이 저절로 부르는 git이 저장소 설정에 적힌 프로그램을 돌리지 않게, 저장소 모양만 갖춘 폴더의 설정도 읽지 않게
        // showSignature: log가 저장소 설정의 gpg.program을 돌리지 않게
        // autoRefreshIndex · hooksPath: diff가 인덱스를 다시 쓰며 저장소의 post-index-change 훅을 돌리지 않게
        foreach (var a in (string[])["-c", "core.fsmonitor=false", "-c", "safe.bareRepository=explicit", "-c", "log.showSignature=false", "-c", "diff.autoRefreshIndex=false", "-c", "core.hooksPath=", "-c", "core.quotepath=false", "-c", "color.ui=false", "-c", "diff.suppressBlankEmpty=false", .. args]) psi.ArgumentList.Add(a);
        psi.Environment["GIT_OPTIONAL_LOCKS"] = "0"; // status가 인덱스를 새로 쓰며 index.lock을 잡지 않게
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GIT_NO_LAZY_FETCH"] = "1"; // 부분 복제에서 빠진 개체를 받으러 가지 않게 (저장소 설정의 core.sshCommand 등이 돈다)
        if (config is { Count: > 0 })
        {
            // -c는 첫 '='에서 잘려 이름에 '='가 든 필터를 놓친다 — 환경 변수로, 이미 있던 것 뒤에
            var at = int.TryParse(psi.Environment.TryGetValue("GIT_CONFIG_COUNT", out var count) ? count : null, out var had) ? had : 0;
            foreach (var (key, value) in config)
            {
                psi.Environment[$"GIT_CONFIG_KEY_{at}"] = key;
                psi.Environment[$"GIT_CONFIG_VALUE_{at++}"] = value;
            }
            psi.Environment["GIT_CONFIG_COUNT"] = at.ToString();
        }
        Process process;
        try
        {
            process = Process.Start(psi)!;
            _missing = false;
        }
        catch (Win32Exception)
        {
            _missing = true;
            return (-1, "", "git을 찾지 못했어요.", false);
        }
        using (process)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                var (output, cut) = await ReadAsync(process.StandardOutput, maxChars, timeout.Token);
                if (cut)
                {
                    Kill(process);
                    return (0, output, "", true);
                }
                await process.WaitForExitAsync(timeout.Token);
                return (process.ExitCode, output, await error, false);
            }
            catch (OperationCanceledException)
            {
                Kill(process);
                ct.ThrowIfCancellationRequested();
                return (-1, "", "git이 시간 안에 끝나지 않았어요.", false);
            }
        }
    }

    private static void Kill(Process process)
    {
        try { process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
    }

    /// <summary>출력 읽기 — max가 있으면 그 글자 수를 넘는 순간 멈춘다 (잘린 앞부분, true).</summary>
    private static async Task<(string Text, bool Cut)> ReadAsync(StreamReader reader, int? max, CancellationToken ct)
    {
        if (max is not { } limit) return (await reader.ReadToEndAsync(ct), false);
        var text = new StringBuilder();
        var buffer = new char[8192];
        while (await reader.ReadAsync(buffer, ct) is var n and > 0)
        {
            text.Append(buffer, 0, n);
            if (text.Length > limit) return (text.ToString(0, limit), true);
        }
        return (text.ToString(), false);
    }

    private static string FirstLine(string s) => s.Split('\n', 2)[0].Trim() is { Length: > 0 } line ? line : "(오류 글 없음)";
}
