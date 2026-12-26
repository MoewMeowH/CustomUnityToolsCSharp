using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace HB.Chat;

/// <summary>
/// 워크트리 방의 git 만들기 · 정리 (<see cref="WorktreeService"/>). git CLI를 인자 목록으로(셸 없이) 부른다.
/// 바꾸는 명령(worktree add · remove)은 훅을 끄고(core.hooksPath를 빈 폴더로 — git 2.53 실측: 빈 폴더 · 빈 값 · NUL 모두 post-checkout이 안 돎) fsmonitor도 끈다.
/// 정리는 force를 쓰지 않고, 저장소 전체 <c>worktree prune</c>은 하지 않는다.
/// </summary>
public sealed class WorktreeGit(string? git = null)
{
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ChangeTimeout = TimeSpan.FromSeconds(120);

    private readonly string _git = git ?? "git";

    /// <summary>git 한 번의 결과. Exit &lt; 0이면 git이 답하지 않음(없음 · 시간 넘김) — 실패로 단정하지 말고 상태를 다시 본다.</summary>
    public sealed record Result(int Exit, string Output, string Error)
    {
        public bool Ok => Exit == 0;
        public string FirstError => Error.Split('\n', 2)[0].Trim() is { Length: > 0 } line ? line : Exit < 0 ? "git이 답하지 않았어요." : "(오류 글 없음)";
    }

    /// <summary>원래 작업 폴더의 저장소: 루트 · 공통 git 폴더(절대) · 루트 기준 하위 경로('/', 루트면 null) · HEAD 커밋(40자).</summary>
    public sealed record Repo(string Root, string CommonDir, string? SubPath, string Head);

    /// <summary>원래 작업 폴더가 든 저장소를 읽는다. 저장소가 아니거나 커밋이 없으면 까닭.</summary>
    public async Task<(Repo? Repo, string? Error)> InspectAsync(string workspace, CancellationToken ct)
    {
        var top = await RunAsync(workspace, ["rev-parse", "--show-toplevel"], ReadTimeout, ct);
        if (!top.Ok || top.Output.Trim().Length == 0) return (null, "작업 폴더가 git 저장소가 아니에요 (" + top.FirstError + ").");
        var common = await RunAsync(workspace, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ReadTimeout, ct);
        if (!common.Ok || common.Output.Trim().Length == 0) return (null, "공통 git 폴더를 읽지 못했어요 (" + common.FirstError + ").");
        var head = await RunAsync(workspace, ["rev-parse", "--verify", "HEAD^{commit}"], ReadTimeout, ct);
        if (!head.Ok || head.Output.Trim() is not { Length: 40 } sha) return (null, "커밋이 없는 저장소에서는 워크트리를 만들 수 없어요.");
        var root = Normal(top.Output.Trim());
        var ws = Normal(workspace);
        string? sub = null;
        if (!string.Equals(ws, root, StringComparison.OrdinalIgnoreCase))
        {
            if (!WorkspaceStore.SameOrInside(ws, root)) return (null, "작업 폴더가 저장소 루트 밖으로 풀려요 (링크?).");
            sub = Path.GetRelativePath(root, ws).Replace('\\', '/');
        }
        return (new Repo(root, Normal(common.Output.Trim()), sub, sha), null);
    }

    /// <summary>새 브랜치로 워크트리를 만든다 (<c>worktree add -b branch target commit</c>, 훅 끔).</summary>
    public Task<Result> AddAsync(string repoRoot, string target, string branch, string commit, string noHooks, CancellationToken ct) =>
        RunAsync(repoRoot, ["-c", "core.hooksPath=" + noHooks, "-c", "core.fsmonitor=false", "worktree", "add", "-b", branch, target, commit], ChangeTimeout, ct, write: true);

    /// <summary>
    /// 정리해도 되는 워크트리인지 신원부터: <c>.git</c>이 파일이고, 최상위가 그 폴더이고, 공통 git 폴더가 만들 때 적은 것과 같아야 한다. 아니면 까닭.
    /// </summary>
    public async Task<string?> WhyNotSameAsync(string root, string expectedCommonDir, CancellationToken ct)
    {
        var dotGit = Path.Combine(root, ".git");
        if (Directory.Exists(dotGit) || !File.Exists(dotGit)) return ".git이 파일이 아니에요 (워크트리 모양이 아님).";
        var top = await RunAsync(root, ["rev-parse", "--show-toplevel"], ReadTimeout, ct);
        if (!top.Ok || !string.Equals(Normal(top.Output.Trim()), Normal(root), StringComparison.OrdinalIgnoreCase))
            return "워크트리 최상위 폴더가 기록과 달라요 (" + top.FirstError + ").";
        var common = await RunAsync(root, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ReadTimeout, ct);
        if (!common.Ok || !string.Equals(Normal(common.Output.Trim()), Normal(expectedCommonDir), StringComparison.OrdinalIgnoreCase))
            return "공통 git 폴더가 만들 때와 달라요.";
        return null;
    }

    /// <summary>
    /// 워크트리 전체 변경 (porcelain v1 -z, 미추적 파일 하나하나 — .hbchatignore를 적용하지 않음). git이 끝까지 답하지 않으면 Entries null과 까닭.
    /// git 무시 파일은 나오지 않는다 (정리 기준: 무시 파일은 변경으로 세지 않음).
    /// </summary>
    public async Task<(IReadOnlyList<GitEntry>? Entries, string? Error)> StatusAsync(string root, CancellationToken ct)
    {
        // fsmonitor: 저장소 설정에 적힌 프로그램을 돌리지 않게
        var status = await RunAsync(root, ["-c", "core.fsmonitor=false", "status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignore-submodules=none"], ReadTimeout, ct);
        return status.Ok ? (GitChanges.Parse(status.Output), null) : (null, "git status 실패: " + status.FirstError);
    }

    /// <summary>워크트리 HEAD가 시작 커밋보다 앞선 커밋 수. git이 답하지 않으면 null.</summary>
    public async Task<int?> AheadAsync(string root, string baseCommit, CancellationToken ct)
    {
        var count = await RunAsync(root, ["rev-list", "--count", baseCommit + "..HEAD", "--"], ReadTimeout, ct);
        return count.Ok && int.TryParse(count.Output.Trim(), out var n) ? n : null;
    }

    /// <summary>
    /// HEAD를 남겨야 하는 까닭: 지금 HEAD와 이 워크트리 HEAD가 지나간 커밋(HEAD 기록 — 워크트리마다 따로) 중 어느 로컬 브랜치에도 없는 것이 있으면
    /// 커밋 ID와 함께 까닭, 없으면 null. 브랜치 이름을 바꿨거나 다른 브랜치로 옮긴 것은 남길 까닭이 아니다.
    /// detached HEAD에서 커밋한 뒤 브랜치로 돌아간 경우도 잡는다 (워크트리를 지우면 그 HEAD 기록도 지워진다).
    /// </summary>
    public async Task<string?> WhyKeepHeadAsync(string root, CancellationToken ct)
    {
        var head = await RunAsync(root, ["rev-parse", "--verify", "HEAD"], ReadTimeout, ct);
        if (!head.Ok || head.Output.Trim() is not { Length: 40 } sha) return "HEAD 커밋을 읽지 못했어요.";
        // 기록 줄은 상한만큼만 읽는다 — 다 읽었으면(더 있을 수 있음) 확인하지 못한 것으로 남긴다
        // showSignature: 저장소 설정에 적힌 gpg.program을 돌리지 않게
        var log = await RunAsync(root, ["-c", "log.showSignature=false", "log", "-g", "--format=%H", $"--max-count={MaxHeadEntries}", "HEAD"], ReadTimeout, ct);
        if (!log.Ok) return "HEAD 기록을 읽지 못했어요.";
        var entries = log.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        List<string> commits = [.. entries.Append(sha).Distinct()];
        // 명령 줄 길이 (Windows 32K) 안에서 — 넘으면 확인하지 못한 것으로 남긴다
        if (entries.Length >= MaxHeadEntries || commits.Count > MaxHeadHistory)
            return $"HEAD 기록이 길어(커밋 {MaxHeadHistory}개 · 기록 {MaxHeadEntries}줄 상한) 브랜치에 없는 커밋을 확인하지 못했어요.";
        var lost = await RunAsync(root, ["rev-list", "--max-count=1", .. commits, "--not", "--branches"], ReadTimeout, ct);
        if (!lost.Ok) return "브랜치가 그 커밋들을 품는지 읽지 못했어요.";
        return lost.Output.Trim() is { Length: >= 12 } commit ? $"브랜치에 없는 커밋({commit[..12]})이 있어요." : null;
    }

    /// <summary><see cref="WhyKeepHeadAsync"/>가 보는 HEAD 기록 커밋 수 상한.</summary>
    public const int MaxHeadHistory = 500;

    /// <summary><see cref="WhyKeepHeadAsync"/>가 읽는 HEAD 기록 줄 수 상한 (같은 커밋이 되풀이돼도 출력이 끝없이 늘지 않게).</summary>
    public const int MaxHeadEntries = 5000;

    /// <summary>
    /// pathspec들 안에서 브랜치에 추적된 파일 (워크트리 루트 기준 '/', 대소문자 무시). git이 답하지 않으면 null.
    /// 사본 맞추기가 커밋된 사본을 덮거나 지우지 않게 묻는다.
    /// </summary>
    public async Task<IReadOnlySet<string>?> TrackedAsync(string root, IReadOnlyList<string> pathspecs, CancellationToken ct)
    {
        var result = await RunAsync(root, ["ls-files", "-z", "--full-name", "--", .. pathspecs.Select(p => ":(literal)" + p)], ReadTimeout, ct);
        return result.Ok ? result.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
    }

    /// <summary>워크트리를 지운다 (force 없음 — 커밋 안 한 변경 · 미추적 파일이 있으면 git이 거절한다, 훅 끔).</summary>
    public Task<Result> RemoveAsync(string repoRoot, string root, string noHooks, CancellationToken ct) =>
        RunAsync(repoRoot, ["-c", "core.hooksPath=" + noHooks, "-c", "core.fsmonitor=false", "worktree", "remove", root], ChangeTimeout, ct, write: true);

    /// <summary>
    /// 브랜치가 아직 그 커밋일 때만 지운다 (<c>update-ref -d refs/heads/브랜치 커밋</c> — git이 비교와 지우기를 한 번에 한다). 만들기 되돌리기 전용.
    /// </summary>
    public Task<Result> DeleteBranchIfAtAsync(string repoRoot, string branch, string commit, CancellationToken ct) =>
        RunAsync(repoRoot, ["update-ref", "-d", "refs/heads/" + branch, commit], ReadTimeout, ct, write: true);

    /// <summary>브랜치가 있는지 (만들기 실패 뒤 이번 시도가 만들었는지 볼 때).</summary>
    public async Task<bool?> BranchExistsAsync(string repoRoot, string branch, CancellationToken ct)
    {
        var r = await RunAsync(repoRoot, ["show-ref", "--verify", "--quiet", "refs/heads/" + branch], ReadTimeout, ct);
        return r.Exit switch { 0 => true, 1 => false, _ => null };
    }

    private static string Normal(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>git 한 번. 부르는 쪽 ct가 취소되면 OperationCanceledException, 시간 넘김 · git 없음은 Exit -1.</summary>
    private async Task<Result> RunAsync(string cwd, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, bool write = false)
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
        foreach (var a in (string[])["-c", "core.quotepath=false", .. args]) psi.ArgumentList.Add(a);
        if (!write)
        {
            psi.Environment["GIT_OPTIONAL_LOCKS"] = "0"; // 읽기는 인덱스 잠금을 잡지 않게 (같은 저장소에서 지휘자가 git을 돌리는 중일 수 있다)
            psi.Environment["GIT_NO_LAZY_FETCH"] = "1"; // 부분 복제에서 빠진 개체를 받으러 가지 않게 (저장소 설정의 core.sshCommand 등이 돈다) — 워크트리 만들기는 받아야 한다
        }
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        Process process;
        try { process = Process.Start(psi)!; }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { return new(-1, "", "git을 띄우지 못했어요: " + ex.Message); }
        using (process)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(limit.Token);
                var error = process.StandardError.ReadToEndAsync(limit.Token);
                await process.WaitForExitAsync(limit.Token);
                return new(process.ExitCode, await output, await error);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
                ct.ThrowIfCancellationRequested();
                return new(-1, "", "git이 시간 안에 끝나지 않았어요.");
            }
        }
    }
}
