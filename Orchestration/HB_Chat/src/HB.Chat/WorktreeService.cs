using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Options;

namespace HB.Chat;

/// <summary>
/// 워크트리 방 (사용자 결정: Claude · Codex 지휘자 방만 · 갈래 · /clear는 같은 워크트리 공유 · room_open은 카드에서 켠 때만 · 정리는 커밋 안 한 변경만 보기).
/// 만들기: 원래 작업 폴더의 HEAD에서 새 브랜치 <c>hbchat/&lt;방 ID&gt;</c>로 <see cref="ChatOptions.WorktreeFolder"/> 아래에 저장소 전체 워크트리를 만들고,
/// git 밖 지시 · 설정을 복사한 뒤(<see cref="WorktreeOverlay"/>) 방을 저장한다. git보다 먼저 만들기 기록을 남겨, 중간에 끊기면 이번 시도가 만든 것만 되돌린다.
/// 정리: 그 워크트리를 쓰는 방(휴지통 포함)이 모두 지워지면 정리 대기에 적고, 백그라운드(<see cref="WorktreeCleanupWorker"/>)가 하나씩 처리한다 —
/// 커밋 안 한 변경 · 고친 사본 · 브랜치에 없는 커밋이 있으면 남기고 알린다. 브랜치 · 커밋은 늘 남긴다.
/// 잠금 순서: 저장소 잠금 → 워크트리 잠금 → <see cref="_life"/>(방 저장 · 참조 세기, 안에서 git · 파일 복사를 하지 않음).
/// </summary>
public sealed class WorktreeService(RoomStore store, IOptions<ChatOptions> options, WorktreeStateStore state, WorktreeOverlay overlay, WorktreeGit git,
    GitChanges changes)
{
    private readonly Lock _life = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _repoGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _treeGates = new(StringComparer.Ordinal);
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    // 지금 만들고 있는 워크트리 ID — 켤 때 되돌리기가 같은 순간 시작한 만들기를 되돌리지 않게
    private readonly ConcurrentDictionary<string, byte> _creating = new(StringComparer.Ordinal);

    public WorktreeStateStore State => state;

    /// <summary>
    /// 워크트리 방을 만든다. 실패하면 (null, 까닭) — 그때 이번 시도가 만든 워크트리 · 브랜치는 되돌린다 (되돌리지 못하면 남김 알림).
    /// 요청이 끊겨도 끝까지 간다 (git 도중 멈추면 반쯤 만든 상태가 남는다).
    /// </summary>
    /// <param name="shape">저장 전에 칸을 더 채운다. InvalidOperationException을 던지면 그 까닭으로 실패하고 되돌린다.</param>
    /// <param name="save">방 저장(shape 포함)을 감싸 부른다 — 부르는 쪽 잠금 안에서 저장하게. 비우면 그냥 저장한다.</param>
    public async Task<(Room? Room, string? Error)> CreateRoomAsync(string workspace, PermissionLevel level, string model, string? title, string? effort, bool codex,
        Func<Room, Room>? shape = null, Func<Func<Room>, Room>? save = null)
    {
        var o = options.Value;
        if (state.LoadError is not null) return (null, "워크트리 상태 파일을 읽지 못해 워크트리 방을 만들지 않습니다: " + state.LoadError);
        if (store.LoadError is not null) return (null, "방 색인을 읽지 못했습니다.");
        if (o.WorkspacePath(workspace) is not { } config || !Directory.Exists(config)) return (null, "허용 목록에 없거나 없는 작업 폴더입니다.");
        if (!o.Workspaces.ContainsKey(workspace) && o.AppWorkspaces?.WhyUnsafe(config) is { } unsafeWhy) return (null, $"작업 폴더를 지금은 쓸 수 없습니다: {unsafeWhy}");
        var (repo, repoError) = await git.InspectAsync(config, CancellationToken.None);
        if (repo is null) return (null, repoError);

        var id = RoomStore.NewId();
        var folder = o.WorktreeFolder;
        try { Directory.CreateDirectory(folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, $"워크트리 폴더를 만들지 못했습니다 ({folder}): {ex.Message}"); }
        if (o.AppWorkspaces?.WhyUnsafe(folder) is { } folderWhy) return (null, $"워크트리 폴더(설정 → 연결 → 경로, Chat:WorktreeRoot)를 쓸 수 없습니다: {folderWhy}");
        var target = Path.Combine(folder, $"{SafeName(Path.GetFileName(repo.Root))}-{id}");
        // 편집 금지 규칙(.git 보호)을 절대 경로로 달 수 없으면 만들지 않는다 — 조용히 보호 없이 돌지 않게
        if (!ClaudeArgs.IsRuleSafePath(target)) return (null, $"워크트리 경로에 괄호 · * ? [ ] {{ }} 글자가 있어 쓸 수 없습니다 — 설정 → 연결 → 경로(Chat:WorktreeRoot)를 바꾸세요: {target}");
        if (Directory.Exists(target) || File.Exists(target)) return (null, $"이미 있는 경로입니다: {target}");
        var branch = $"hbchat/{id}";
        if (await git.BranchExistsAsync(repo.Root, branch, CancellationToken.None) is not false) return (null, $"브랜치 {branch}가 이미 있거나 확인하지 못했습니다.");
        if (NoHooksFolder() is not { } noHooks) return (null, "훅을 끄는 빈 폴더를 준비하지 못했습니다.");

        var wt = new WorktreeRef(id, target, repo.SubPath, branch, repo.Head, repo.Root, repo.CommonDir);
        var pending = new PendingCreate(id, target, branch, repo.Head, repo.Root, repo.CommonDir, DateTimeOffset.Now);
        _creating.TryAdd(id, 0);
        try
        {
            try { state.AddCreate(pending); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { return (null, "만들기 기록을 남기지 못해 만들지 않았습니다: " + ex.Message); }

            string? failure;
            var repoGate = Gate(_repoGates, repo.CommonDir);
            await repoGate.WaitAsync();
            try
            {
                var add = await git.AddAsync(repo.Root, target, branch, repo.Head, noHooks, CancellationToken.None);
                failure = add.Ok ? null : "git worktree add 실패: " + add.FirstError;
            }
            finally { repoGate.Release(); }
            changes.InvalidateRoot(target);

            Room? room = null;
            if (failure is null)
            {
                var probe = new Room { Id = id, SessionId = "", Workspace = workspace, Level = level, Model = model, CreatedAt = default, Worktree = wt };
                failure = RoomPaths.WhyNotRunnable(o, probe, out _);
            }
            if (failure is null)
            {
                var treeGate = Gate(_treeGates, id);
                await treeGate.WaitAsync();
                try { await overlay.SyncAsync(wt, config, specs => git.TrackedAsync(target, specs, CancellationToken.None), CancellationToken.None); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failure = "지시 · 설정을 복사하지 못했습니다: " + ex.Message; }
                finally { treeGate.Release(); }
            }
            if (failure is null)
            {
                try
                {
                    Room Create() => store.Create(workspace, level, model, title, effort: effort,
                        shape: r => (shape?.Invoke(r) ?? r) with { Engine = codex ? RoomEngines.Codex : null, Worktree = wt }, id: id);
                    lock (_life) room = save is null ? Create() : save(Create);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { failure = "방을 저장하지 못했습니다: " + ex.Message; }
            }
            if (room is null)
            {
                await RollbackAsync(pending);
                return (null, failure);
            }
            try { state.RemoveCreate(id); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { } // 켤 때 방이 있으면 기록만 지운다
            return (room, null);
        }
        finally { _creating.TryRemove(id, out _); }
    }

    /// <summary>
    /// 갈래 · /clear 방 만들기: 원래 방을 잠금 안에서 다시 보고(지워지지 않았는지, 같은 워크트리인지) 만든다 — 마지막 참조 세기와 겹쳐
    /// 정리 대기에 들어간 워크트리를 새 방이 이어받지 않게. 일반 방이면 그냥 만든다.
    /// </summary>
    public (Room? Room, string? Error) CreateShared(Room source, Func<Room> create)
    {
        lock (_life)
        {
            var latest = store.Get(source.Id);
            if (latest is null || latest.DeletedAt is not null) return (null, "원래 방이 없거나 휴지통에 있습니다.");
            if (latest.Worktree?.Id != source.Worktree?.Id) return (null, "원래 방의 워크트리가 바뀌었습니다 — 화면을 새로 고치세요.");
            if (latest.Worktree is { } wt && state.IsPendingDelete(wt.Id)) return (null, "워크트리가 정리 대기 중이라 이어받을 수 없습니다.");
            return (create(), null);
        }
    }

    /// <summary>
    /// 마지막 방이 지워지는 워크트리를 정리 대기에 먼저 적고(<paramref name="which"/>로 미리 셈) 방 색인에서 뺀다(<paramref name="remove"/> — 뺀 방 ID).
    /// 둘 사이에 앱이 꺼져도 워크트리가 기록 없이 남지 않게. 대기를 적지 못하면 방도 빼지 않는다(예외 — 부르는 쪽이 실패로 알림).
    /// 미리 센 방이 그사이 되살아나 남으면 정리가 참조를 보고 대기만 지운다. 둘은 같은 잠금 안 — 갈래 · /clear가 같은 순간 참조를 더하지 못한다.
    /// git은 여기서 돌리지 않는다 (백그라운드).
    /// </summary>
    public List<string> RemoveRooms(Func<Room, bool> which, Func<List<string>> remove)
    {
        List<string> removed;
        var scheduled = false;
        lock (_life)
        {
            var all = store.All();
            var gone = all.Where(which).Select(r => r.Worktree).OfType<WorktreeRef>().DistinctBy(w => w.Id).ToList();
            if (gone.Count > 0)
            {
                var alive = all.Where(r => !which(r)).Select(r => r.Worktree?.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
                var deletes = gone.Where(w => !alive.Contains(w.Id)).Select(w => new PendingDelete(w, DateTimeOffset.Now)).ToList();
                if (deletes.Count > 0)
                {
                    state.AddDeletes(deletes);
                    scheduled = true;
                }
            }
            removed = remove();
        }
        if (scheduled) Signal();
        return removed;
    }

    /// <summary>
    /// 실행 전: 원래 폴더의 지시 · 설정을 워크트리 사본에 맞춘다 (워크트리마다 차례로). 일반 방이면 null.
    /// </summary>
    public async Task<WorktreeOverlay.SyncResult?> SyncBeforeRunAsync(Room room, string configDir, CancellationToken ct)
    {
        if (room.Worktree is not { } wt) return null;
        var gate = Gate(_treeGates, wt.Id);
        await gate.WaitAsync(ct);
        try { return await overlay.SyncAsync(wt, configDir, specs => git.TrackedAsync(wt.Root, specs, ct), ct); }
        finally { gate.Release(); }
    }

    /// <summary>사본 지문 (실행 열쇠 — 바뀌면 쉬는 실행을 새로 띄워 새 지시 · 훅을 읽게). 일반 방이면 빈 글.</summary>
    public string Revision(Room room) => room.Worktree is { } wt ? overlay.Revision(wt.Id) : "";

    /// <summary>정리 대기가 생겼다고 백그라운드를 깨운다.</summary>
    public void Signal() => _wake.Writer.TryWrite(true);

    /// <summary>다음 깨움까지 기다린다 (백그라운드).</summary>
    public async Task WaitSignalAsync(CancellationToken ct) => await _wake.Reader.ReadAsync(ct);

    /// <summary>켤 때: 끝나지 않은 만들기를 되돌린다 (방이 저장됐으면 기록만 지운다).</summary>
    public async Task RecoverCreatesAsync(CancellationToken ct)
    {
        foreach (var pending in state.Creates())
        {
            ct.ThrowIfCancellationRequested();
            if (_creating.ContainsKey(pending.Id)) continue; // 지금 만드는 중 — 끝나면 스스로 기록을 지운다
            await RollbackAsync(pending);
        }
    }

    /// <summary>
    /// 정리 대기를 하나씩 처리한다 (같은 저장소는 저장소 잠금으로 차례로). 처리한 수와 처리하지 못한 것의 까닭 —
    /// 한 건이 실패해도(상태 파일 쓰기 등) 뒤 항목은 처리하고, 실패한 것은 대기에 남아 다음 깨움 · 켤 때 다시 한다.
    /// </summary>
    public async Task<(int Done, IReadOnlyList<string> Errors)> ProcessDeletesAsync(CancellationToken ct)
    {
        var done = 0;
        var errors = new List<string>();
        foreach (var pending in state.Deletes())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await CleanupAsync(pending.Worktree);
                done++;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                errors.Add($"{pending.Worktree.Root}: {ex.Message}");
            }
        }
        return (done, errors);
    }

    /// <summary>
    /// 정리 하나. 남기면 알림을 적는다. 어느 쪽이든 대기에서 뺀다 (같은 실패를 계속 되풀이하지 않게 — 알림을 보고 사람이 정리한다).
    /// 다시 참조하는 방이 있으면 아무것도 하지 않는다. 지금 워크트리 폴더 설정 밖(옛 루트)이면 자동으로 치우지 않는다.
    /// </summary>
    public async Task CleanupAsync(WorktreeRef wt)
    {
        var o = options.Value;
        var repoGate = Gate(_repoGates, wt.RepoCommonDir);
        await repoGate.WaitAsync();
        var treeGate = Gate(_treeGates, wt.Id);
        await treeGate.WaitAsync();
        try
        {
            if (store.All().Any(r => r.Worktree?.Id == wt.Id)) { state.RemoveDelete(wt.Id); return; }
            // 목록에서 빠진 방이 아직 쓰는 워크트리일 수 있다 — 대기를 남겨 다음 켤 때 다시
            if (store.Untrusted is { } untrusted) throw new InvalidOperationException(untrusted);
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(wt.Root));
            string? why;
            if (!WorkspaceStore.SameOrInside(root, o.WorktreeFolder) || string.Equals(root, o.WorktreeFolder, StringComparison.OrdinalIgnoreCase))
                why = $"워크트리 폴더(설정 → 연결 → 경로, Chat:WorktreeRoot)가 바뀌어 자동으로 치우지 않았습니다 (지금 {o.WorktreeFolder}).";
            else why = await RemoveWorktreeAsync(wt);
            if (why is not null) state.AddNotice(wt.Id, wt.Root, $"워크트리를 남겼습니다 — {why} 브랜치 {wt.Branch}.");
            state.RemoveDelete(wt.Id);
        }
        finally
        {
            treeGate.Release();
            repoGate.Release();
        }
    }

    /// <summary>
    /// 만들기 되돌리기: 방이 저장됐으면 기록만 지운다. 아니면 이번 시도가 만든 워크트리를 정리와 같은 검사로 지우고, 그게 됐을 때만
    /// 브랜치를 그 커밋에서 안 바뀌었으면 지운다. 되돌리지 못한 것은 남김 알림.
    /// </summary>
    private async Task RollbackAsync(PendingCreate c)
    {
        var wt = new WorktreeRef(c.Id, c.Root, null, c.Branch, c.BaseCommit, c.RepoRoot, c.RepoCommonDir);
        var repoGate = Gate(_repoGates, c.RepoCommonDir);
        await repoGate.WaitAsync();
        var treeGate = Gate(_treeGates, c.Id);
        await treeGate.WaitAsync();
        try
        {
            // 저장된 방이 있으면(갈래 · /clear 방만 남았어도) 기록만 지운다
            if (!store.All().Any(r => r.Worktree?.Id == c.Id))
            {
                // 방 색인을 못 읽었거나 되살린 것이면 판단하지 않는다 — 기록은 남아 다음 켤 때 다시
                if (store.Untrusted is not null) return;
                var why = await RemoveWorktreeAsync(wt);
                if (why is null && Directory.Exists(c.RepoRoot) && await git.BranchExistsAsync(c.RepoRoot, c.Branch, CancellationToken.None) is true)
                {
                    var deleted = await git.DeleteBranchIfAtAsync(c.RepoRoot, c.Branch, c.BaseCommit, CancellationToken.None);
                    if (!deleted.Ok) why = "브랜치가 만든 커밋에서 바뀌었거나 지우지 못해 남겼습니다 (" + deleted.FirstError + ").";
                }
                if (why is not null) state.AddNotice(c.Id, c.Root, $"만들다 만 워크트리 방을 되돌리지 못했습니다 — {why} 브랜치 {c.Branch}.");
            }
            state.RemoveCreate(c.Id);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { } // 상태 파일을 못 쓰면 다음 켤 때 다시
        finally
        {
            treeGate.Release();
            repoGate.Release();
        }
    }

    /// <summary>
    /// 워크트리를 지운다 (부르는 쪽이 저장소 · 워크트리 잠금을 쥔다). 지웠거나 이미 없으면 null, 남겼으면 까닭.
    /// 신원(.git 파일 · 최상위 · 공통 git 폴더) → 전체 상태(무시 파일은 안 나옴) → 사본 대조 → HEAD → 사본 걷어 내기 → 다시 상태 → force 없는 remove.
    /// git이 지우지 못하면 걷어 낸 사본을 되돌린다. 폴더가 이미 없으면 저장소 전체 prune 없이 기록만 지운다.
    /// </summary>
    private async Task<string?> RemoveWorktreeAsync(WorktreeRef wt)
    {
        var none = CancellationToken.None;
        overlay.RecoverStaged(wt.Id, wt.Root);
        if (!Directory.Exists(wt.Root))
        {
            overlay.Forget(wt.Id);
            return null;
        }
        try
        {
            if (File.GetAttributes(wt.Root).HasFlag(FileAttributes.ReparsePoint)) return "워크트리 폴더가 링크입니다.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "워크트리 폴더 속성을 읽지 못했습니다."; }
        if (await git.WhyNotSameAsync(wt.Root, wt.RepoCommonDir, none) is { } notSame) return notSame;
        var (entries, statusError) = await git.StatusAsync(wt.Root, none);
        if (entries is null) return statusError;
        var (keep, untouched) = overlay.Classify(wt.Id, wt.Root, entries);
        if (keep is not null) return keep;
        if (await git.WhyKeepHeadAsync(wt.Root, none) is { } head) return head;
        if (!Directory.Exists(wt.RepoRoot)) return $"원래 저장소 폴더가 없어 git으로 지우지 못했습니다 ({wt.RepoRoot}).";
        if (NoHooksFolder() is not { } noHooks) return "훅을 끄는 빈 폴더를 준비하지 못했습니다.";
        WorktreeOverlay.Staged staged;
        try { staged = overlay.Stage(wt.Id, wt.Root, untouched); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "복사한 사본을 걷어 내지 못했습니다: " + ex.Message; }
        var (again, againError) = await git.StatusAsync(wt.Root, none);
        if (again is not { Count: 0 })
            return (againError ?? "사본을 걷어 낸 뒤에도 변경이 남았습니다.") + RestoreNote(staged);
        var removed = await git.RemoveAsync(wt.RepoRoot, wt.Root, noHooks, none);
        changes.InvalidateRoot(wt.Root);
        if (File.Exists(Path.Combine(wt.Root, ".git")))
            return "git이 워크트리를 지우지 못했습니다 (" + removed.FirstError + ")." + RestoreNote(staged);
        overlay.Forget(wt.Id);
        return Directory.Exists(wt.Root) ? $"git 등록은 지웠지만 폴더 일부가 남았습니다 (잠긴 파일?) — {(removed.Ok ? "" : removed.FirstError)}" : null;
    }

    /// <summary>걷어 낸 사본을 되돌리고, 못 되돌린 것이 있으면 알림에 붙일 말.</summary>
    private string RestoreNote(WorktreeOverlay.Staged staged) =>
        overlay.Restore(staged) ? "" : $" 걷어 낸 지시 · 설정 사본 일부를 되돌리지 못해 {staged.Folder}에 남겼습니다 (다음 정리 때 다시 되돌림).";

    /// <summary>훅을 끄는 빈 폴더 (데이터 폴더 worktrees/no-hooks). 비어 있지 않으면 쓰지 않는다 (null).</summary>
    private string? NoHooksFolder()
    {
        var folder = Path.Combine(options.Value.DataFolder, "worktrees", "no-hooks");
        try
        {
            Directory.CreateDirectory(folder);
            return Directory.EnumerateFileSystemEntries(folder).Any() ? null : folder;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static SemaphoreSlim Gate(ConcurrentDictionary<string, SemaphoreSlim> gates, string key) =>
        gates.GetOrAdd(Path.TrimEndingDirectorySeparator(key), _ => new SemaphoreSlim(1, 1));

    /// <summary>폴더 이름에 쓸 저장소 이름: 글자 · 숫자 · - _ . 만, 32자, 비면 repo (편집 금지 규칙 · Windows에서 뜻이 달라지는 글자를 뺀다).</summary>
    public static string SafeName(string name)
    {
        var clean = new string([.. name.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')]).Trim('.');
        return clean.Length == 0 ? "repo" : clean.Length > 32 ? clean[..32] : clean;
    }
}
