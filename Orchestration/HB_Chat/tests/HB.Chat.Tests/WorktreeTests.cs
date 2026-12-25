using HB.Chat;
using Microsoft.Extensions.Options;

namespace HB.Chat.Tests;

/// <summary>워크트리 방: 폴더 나누기 · 만들기(실제 git) · 지시 · 설정 사본 · 정리 · 되돌리기 · 같은 워크트리 이어받기 · 편집 금지 규칙.</summary>
public sealed class WorktreeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-wt-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _repo, _data, _trees;
    private readonly ChatOptions _options;
    private readonly RoomStore _store;
    private readonly WorktreeStateStore _state;
    private readonly WorktreeService _service;
    private readonly GitChanges _changes = new();

    public WorktreeTests()
    {
        _repo = TestGit.Init(Path.Combine(_dir, "repo"));
        _data = Directory.CreateDirectory(Path.Combine(_dir, "data")).FullName;
        _trees = Path.Combine(_dir, "trees");
        Directory.CreateDirectory(Path.Combine(_repo, "sub"));
        File.WriteAllText(Path.Combine(_repo, "sub", "code.txt"), "one\n");
        File.WriteAllText(Path.Combine(_repo, ".gitignore"), "CLAUDE.local.md\n");
        TestGit.Run(_repo, "add", ".");
        Commit(_repo, "first");
        // git 밖 지시 · 설정 (저장소 루트와 하위 폴더 — 훅은 실행 폴더 .claude만 읽는다)
        File.WriteAllText(Path.Combine(_repo, "CLAUDE.md"), "root rules\n");
        File.WriteAllText(Path.Combine(_repo, "CLAUDE.local.md"), "local\n");
        Directory.CreateDirectory(Path.Combine(_repo, ".claude", "commands"));
        File.WriteAllText(Path.Combine(_repo, ".claude", "commands", "x.md"), "cmd\n");
        Directory.CreateDirectory(Path.Combine(_repo, "sub", ".claude"));
        File.WriteAllText(Path.Combine(_repo, "sub", ".claude", "settings.json"), "{}");

        _options = new ChatOptions
        {
            DataDir = _data, WorktreeRoot = _trees,
            Workspaces = new(StringComparer.OrdinalIgnoreCase) { ["root"] = _repo, ["sub"] = Path.Combine(_repo, "sub") },
        };
        _store = new RoomStore(Path.Combine(_data, "rooms.json"));
        _state = new WorktreeStateStore(_data);
        _service = new WorktreeService(_store, Options.Create(_options), _state, new WorktreeOverlay(_data), new WorktreeGit(), _changes);
    }

    public void Dispose() => TestGit.Delete(_dir);

    private static void Commit(string dir, string message) =>
        TestGit.Run(dir, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", message);

    private async Task<Room> CreateAsync(string workspace = "sub")
    {
        var (room, error) = await _service.CreateRoomAsync(workspace, PermissionLevel.Command, "opus", "wt", null, codex: false);
        Assert.True(room is not null, error);
        return room!;
    }

    private void Trash(params Room[] rooms)
    {
        foreach (var r in rooms) _store.Update(r.Id, x => x with { DeletedAt = DateTimeOffset.Now });
        HB.Chat.Trash.DeleteNow(_store, _data, [.. rooms.Select(r => r.Id)], worktrees: _service);
    }

    private static bool BranchExists(string repo, string branch)
    {
        try { TestGit.Run(repo, "show-ref", "--verify", "-q", "refs/heads/" + branch); return true; }
        catch (Xunit.Sdk.TrueException) { return false; }
    }

    [Fact]
    public async Task Create_SubFolder_RunsInWorktreeSubFolder_CopiesInstructions_MemoryAtRepo()
    {
        var room = await CreateAsync();
        var wt = room.Worktree!;
        Assert.Equal($"hbchat/{room.Id}", wt.Branch);
        Assert.Equal("sub", wt.SubPath);
        Assert.True(WorkspaceStore.SameOrInside(wt.Root, Path.GetFullPath(_trees)));
        Assert.True(BranchExists(_repo, wt.Branch));

        Assert.Null(RoomPaths.WhyNotRunnable(_options, room, out var work));
        Assert.Equal(Path.Combine(wt.Root, "sub"), work, ignoreCase: true);
        Assert.Equal(Path.Combine(_repo, "sub"), RoomPaths.ConfigDir(_options, room), ignoreCase: true);
        Assert.Equal(Path.GetFullPath(_repo), Path.TrimEndingDirectorySeparator(RoomPaths.MemoryBase(room, work)), ignoreCase: true);

        // 루트 지시 · 무시된 지시 · 루트 명령 · 하위 폴더 훅 설정이 같은 자리에
        Assert.Equal("root rules\n", File.ReadAllText(Path.Combine(wt.Root, "CLAUDE.md")));
        Assert.Equal("local\n", File.ReadAllText(Path.Combine(wt.Root, "CLAUDE.local.md")));
        Assert.True(File.Exists(Path.Combine(wt.Root, ".claude", "commands", "x.md")));
        Assert.True(File.Exists(Path.Combine(wt.Root, "sub", ".claude", "settings.json")));
        Assert.True(File.Exists(Path.Combine(wt.Root, "sub", "code.txt")));
        Assert.Empty(_state.Creates());
    }

    /// <summary>Codex 워크트리 방을 준비(지시 사본 맞추기) 중에 멈추면 Claude 방처럼 "중지됨"으로 끝난다.</summary>
    [Fact]
    public async Task Codex_StopWhilePreparing_EndsAsStopped()
    {
        new CodexSettings(() => _data, _options.WorkspacePath).Save(["sub"]);
        var (room, error) = await _service.CreateRoomAsync("sub", PermissionLevel.Command, "gpt-test", "wt", null, codex: true);
        Assert.True(room is not null, error);
        using var hub = new RoomHub(_store, new ChatTranscripts(() => Path.Combine(_dir, "projects"), () => _data), Options.Create(_options))
        {
            Worktrees = _service,
            CodexAppServerFactory = (args, _, env) => new FakeAppServer(args, env) { Silent = true },
        };
        var cut = DateTimeOffset.Now.AddHours(-1);
        _store.Update(room!.Id, r => r with { LastError = "앞 실패", RunStartedAt = cut });
        var ch = hub.Subscribe(room.Id);
        Assert.Null(hub.Send(room.Id, "안녕"));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        LiveEvent? end = null;
        await foreach (var ev in ch.Reader.ReadAllAsync(limit.Token))
        {
            if (ev.Kind == "start") hub.Stop(room.Id); // git 확인이 끝나기 전에
            if (ev.Kind == "end") end = ev;
            if (ev.Kind == "idle") break;
        }
        Assert.Equal("중지됨", end!.Text);
        var saved = _store.Get(room.Id)!;
        Assert.Null(saved.LastError); // 앞 실행의 실패 표시도 걷힌다
        Assert.NotNull(saved.LastRunAt);
        Assert.Equal(cut, saved.RunStartedAt); // 앞 실행이 끊긴 것은 아직 알리지 않았다
    }

    [Fact]
    public async Task Create_NotARepo_Refused_NothingLeft()
    {
        var plain = Directory.CreateDirectory(Path.Combine(_dir, "plain")).FullName;
        _options.Workspaces["plain"] = plain;
        var (room, error) = await _service.CreateRoomAsync("plain", PermissionLevel.Command, "opus", null, null, codex: false);
        Assert.Null(room);
        Assert.False(string.IsNullOrEmpty(error));
        Assert.Empty(_store.All());
        Assert.Empty(_state.Creates());
    }

    [Fact]
    public async Task Sync_UpdatesUntouchedCopy_KeepsEditedCopy_RemovesCopyWhoseSourceIsGone()
    {
        var room = await CreateAsync();
        var wt = room.Worktree!;
        var config = RoomPaths.ConfigDir(_options, room)!;
        File.WriteAllText(Path.Combine(_repo, "CLAUDE.md"), "root rules v2\n");
        File.WriteAllText(Path.Combine(wt.Root, "CLAUDE.local.md"), "edited in worktree\n");
        File.WriteAllText(Path.Combine(_repo, "CLAUDE.local.md"), "local v2\n");
        File.Delete(Path.Combine(_repo, ".claude", "commands", "x.md"));

        var before = _service.Revision(room);
        var result = (await _service.SyncBeforeRunAsync(room, config, default))!;
        Assert.Equal("root rules v2\n", File.ReadAllText(Path.Combine(wt.Root, "CLAUDE.md")));
        Assert.Equal("edited in worktree\n", File.ReadAllText(Path.Combine(wt.Root, "CLAUDE.local.md")));
        Assert.Contains(result.Notices, n => n.StartsWith("CLAUDE.local.md:", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(wt.Root, ".claude", "commands", "x.md")));
        Assert.NotEqual(before, _service.Revision(room)); // 실행 열쇠가 바뀌어 다음 턴에 다시 띄운다
    }

    [Fact]
    public async Task Sync_CopyCommittedOnBranch_NotOverwrittenOrDeleted_DroppedFromManifest()
    {
        var room = await CreateAsync();
        var wt = room.Worktree!;
        var config = RoomPaths.ConfigDir(_options, room)!;
        TestGit.Run(wt.Root, "add", "CLAUDE.md");
        Commit(wt.Root, "keep rules on branch");
        File.WriteAllText(Path.Combine(_repo, "CLAUDE.md"), "root rules v2\n");

        var result = (await _service.SyncBeforeRunAsync(room, config, default))!;
        Assert.Equal("root rules\n", File.ReadAllText(Path.Combine(wt.Root, "CLAUDE.md")));
        Assert.Contains(result.Notices, n => n.StartsWith("CLAUDE.md:", StringComparison.Ordinal) && n.Contains("커밋된"));

        File.Delete(Path.Combine(_repo, "CLAUDE.md"));
        await _service.SyncBeforeRunAsync(room, config, default);
        Assert.True(File.Exists(Path.Combine(wt.Root, "CLAUDE.md"))); // 기록에서 빠졌으니 사본이 아님 — 지우지 않는다
    }

    [Fact]
    public async Task Sync_SourceScanIncomplete_DoesNotDeleteCopies()
    {
        var room = await CreateAsync();
        var wt = room.Worktree!;
        var config = RoomPaths.ConfigDir(_options, room)!;
        File.Delete(Path.Combine(_repo, ".claude", "commands", "x.md"));
        for (var i = 0; i <= WorktreeOverlay.MaxFolders; i++) Directory.CreateDirectory(Path.Combine(_repo, ".claude", "many", i.ToString()));

        var result = (await _service.SyncBeforeRunAsync(room, config, default))!;
        Assert.True(File.Exists(Path.Combine(wt.Root, ".claude", "commands", "x.md")));
        Assert.Contains(result.Notices, n => n.Contains($"{WorktreeOverlay.MaxFolders}개"));
    }

    [Fact]
    public async Task RemoveRooms_StateUnwritable_RoomsKept()
    {
        var room = await CreateAsync();
        var badData = Directory.CreateDirectory(Path.Combine(_dir, "bad-state", "worktrees")).Parent!.FullName;
        File.WriteAllText(Path.Combine(badData, "worktrees", "state.json"), "{ broken");
        var badState = new WorktreeStateStore(badData);
        Assert.NotNull(badState.LoadError);
        var service = new WorktreeService(_store, Options.Create(_options), badState, new WorktreeOverlay(_data), new WorktreeGit(), _changes);

        _store.Update(room.Id, x => x with { DeletedAt = DateTimeOffset.Now });
        Assert.Throws<InvalidOperationException>(() => HB.Chat.Trash.DeleteNow(_store, _data, [room.Id], worktrees: service));
        Assert.NotNull(_store.Get(room.Id)); // 정리 대기를 적지 못했으면 방도 빼지 않는다
        Assert.True(Directory.Exists(room.Worktree!.Root));
    }

    [Fact]
    public async Task RecoverCreates_ForkStillReferences_KeepsWorktree()
    {
        var room = await CreateAsync();
        var wt = room.Worktree!;
        _store.Create(room.Workspace, room.Level, room.Model, "fork", shape: r => r with { Worktree = wt });
        _store.RemoveWhere(r => r.Id == room.Id); // 원래 방 id는 없고 갈래만 같은 워크트리를 쓴다
        _state.AddCreate(new PendingCreate(wt.Id, wt.Root, wt.Branch, wt.BaseCommit, wt.RepoRoot, wt.RepoCommonDir, DateTimeOffset.Now));
        await _service.RecoverCreatesAsync(default);
        Assert.True(Directory.Exists(wt.Root));
        Assert.True(BranchExists(_repo, wt.Branch));
        Assert.Empty(_state.Creates());
    }

    [Fact]
    public async Task RecoverCreates_RoomIndexUnreadable_KeepsWorktreeAndRecord()
    {
        var room = await CreateAsync();
        var wt = room.Worktree!;
        var badIndex = Path.Combine(Directory.CreateDirectory(Path.Combine(_dir, "bad-index")).FullName, "rooms.json");
        File.WriteAllText(badIndex, "{ broken");
        var badStore = new RoomStore(badIndex);
        Assert.NotNull(badStore.LoadError);
        var service = new WorktreeService(badStore, Options.Create(_options), _state, new WorktreeOverlay(_data), new WorktreeGit(), _changes);
        _state.AddCreate(new PendingCreate(wt.Id, wt.Root, wt.Branch, wt.BaseCommit, wt.RepoRoot, wt.RepoCommonDir, DateTimeOffset.Now));
        await service.RecoverCreatesAsync(default);
        Assert.True(Directory.Exists(wt.Root));
        Assert.True(BranchExists(_repo, wt.Branch));
        Assert.Single(_state.Creates()); // 다음 켤 때 다시 본다
    }

    /// <summary>rooms.json이 깨져 직전 상태로 돌아가면 마지막 방이 목록에서 빠진다 — 그 방의 워크트리를 주인 없는 것으로 보고 지우지 않는다.</summary>
    [Fact]
    public async Task RestoredIndex_KeepsWorktreeAndRecords_UntilBrokenCopyIsGone()
    {
        _store.Create("sub", PermissionLevel.Command, "opus", "먼저 있던 방");
        var wt = (await CreateAsync()).Worktree!;
        var index = Path.Combine(_data, "rooms.json");
        File.WriteAllText(index, "{ broken");
        _state.AddCreate(new PendingCreate(wt.Id, wt.Root, wt.Branch, wt.BaseCommit, wt.RepoRoot, wt.RepoCommonDir, DateTimeOffset.Now));
        _state.AddDeletes([new PendingDelete(wt, DateTimeOffset.Now)]);

        for (var start = 0; start < 2; start++) // 되살린 때 · 그 뒤 다시 켠 때
        {
            var store = new RoomStore(index);
            Assert.DoesNotContain(store.All(), r => r.Worktree?.Id == wt.Id);
            var service = new WorktreeService(store, Options.Create(_options), _state, new WorktreeOverlay(_data), new WorktreeGit(), _changes);
            await service.RecoverCreatesAsync(default);
            var (done, errors) = await service.ProcessDeletesAsync(default);
            Assert.Equal(0, done);
            Assert.Contains("되살렸습니다", Assert.Single(errors));
            Assert.True(Directory.Exists(wt.Root));
            Assert.Single(_state.Creates());
            Assert.Single(_state.Deletes());
        }

        foreach (var broken in Directory.GetFiles(_data, "rooms.json.broken-*")) File.Delete(broken);
        var after = new WorktreeService(new RoomStore(index), Options.Create(_options), _state, new WorktreeOverlay(_data), new WorktreeGit(), _changes);
        Assert.Equal(1, (await after.ProcessDeletesAsync(default)).Done);
        Assert.False(Directory.Exists(wt.Root));
    }

    [Fact]
    public async Task Cleanup_LastRoomDeleted_RemovesWorktree_KeepsBranch()
    {
        var room = await CreateAsync();
        var wt = room.Worktree!;
        Trash(room);
        Assert.True(_state.IsPendingDelete(wt.Id));
        Assert.Equal(1, (await _service.ProcessDeletesAsync(default)).Done);
        Assert.False(Directory.Exists(wt.Root));
        Assert.True(BranchExists(_repo, wt.Branch)); // 브랜치 · 커밋은 늘 남긴다
        Assert.Empty(_state.Deletes());
        Assert.Empty(_state.Notices());
        Assert.True(File.Exists(Path.Combine(_repo, "CLAUDE.md"))); // 원래 폴더 지시는 그대로
    }

    [Fact]
    public async Task Cleanup_UncommittedChange_KeepsWorktree_WithNotice()
    {
        var room = await CreateAsync();
        var wt = room.Worktree!;
        File.WriteAllText(Path.Combine(wt.Root, "sub", "code.txt"), "changed\n");
        Trash(room);
        await _service.ProcessDeletesAsync(default);
        Assert.True(File.Exists(Path.Combine(wt.Root, ".git")));
        Assert.Equal("changed\n", File.ReadAllText(Path.Combine(wt.Root, "sub", "code.txt")));
        Assert.True(File.Exists(Path.Combine(wt.Root, "CLAUDE.md"))); // 걷어 낸 사본도 되돌림 (걷기 전에 멈춤)
        var notice = Assert.Single(_state.Notices());
        Assert.Contains("커밋 안 한 변경", notice.Text);
        Assert.Empty(_state.Deletes());
    }

    [Fact]
    public async Task Cleanup_EditedIgnoredCopy_KeepsWorktree()
    {
        var room = await CreateAsync();
        var wt = room.Worktree!;
        File.WriteAllText(Path.Combine(wt.Root, "CLAUDE.local.md"), "edited\n"); // git 무시 파일 — 상태에 안 나온다
        Trash(room);
        await _service.ProcessDeletesAsync(default);
        Assert.True(Directory.Exists(wt.Root));
        Assert.Contains("CLAUDE.local.md", Assert.Single(_state.Notices()).Text);
    }

    [Fact]
    public async Task Cleanup_CommittedOnBranch_RemovesWorktree_BranchKeepsCommit()
    {
        var room = await CreateAsync();
        var wt = room.Worktree!;
        File.WriteAllText(Path.Combine(wt.Root, "sub", "code.txt"), "committed\n");
        TestGit.Run(wt.Root, "add", "sub/code.txt");
        Commit(wt.Root, "work");
        Trash(room);
        await _service.ProcessDeletesAsync(default);
        Assert.False(Directory.Exists(wt.Root));
        Assert.True(BranchExists(_repo, wt.Branch));
    }

    [Theory]
    [InlineData(false)] // detached HEAD에 커밋이 있는 채로
    [InlineData(true)]  // detached에서 커밋한 뒤 브랜치로 돌아옴 — 지금 HEAD만 보면 놓친다
    public async Task Cleanup_CommitOnNoBranch_KeepsWorktree(bool backToBranch)
    {
        var room = await CreateAsync();
        var wt = room.Worktree!;
        TestGit.Run(wt.Root, "checkout", "-q", "--detach");
        TestGit.Run(wt.Root, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "--allow-empty", "-m", "lost");
        if (backToBranch) TestGit.Run(wt.Root, "checkout", "-q", wt.Branch);
        Trash(room);
        await _service.ProcessDeletesAsync(default);
        Assert.True(Directory.Exists(wt.Root));
        Assert.Contains("브랜치에 없는 커밋", Assert.Single(_state.Notices()).Text);
    }

    [Fact]
    public async Task Cleanup_BranchRenamedAndSwitched_RemovesWorktree()
    {
        var room = await CreateAsync();
        var wt = room.Worktree!;
        TestGit.Run(wt.Root, "branch", "-m", "renamed");
        TestGit.Run(wt.Root, "checkout", "-q", "-b", "other");
        File.WriteAllText(Path.Combine(wt.Root, "sub", "code.txt"), "other\n");
        TestGit.Run(wt.Root, "add", "sub/code.txt");
        Commit(wt.Root, "on other");
        Trash(room);
        await _service.ProcessDeletesAsync(default);
        Assert.False(Directory.Exists(wt.Root));
        Assert.Empty(_state.Notices());
    }

    [Theory]
    [InlineData(true)] // 깨짐
    [InlineData(false)] // 잠김
    public async Task UnreadableManifest_StopsSyncAndCleanup_WithoutOverwriting(bool broken)
    {
        var room = await CreateAsync();
        var manifest = Path.Combine(_data, "worktrees", $"overlay-{room.Worktree!.Id}.json");
        var good = File.ReadAllText(manifest);
        if (broken) File.WriteAllText(manifest, "{ broken");
        File.WriteAllText(Path.Combine(_repo, "CLAUDE.md"), "new rules\n"); // 읽혔으면 사본을 맞췄을 것
        var service = new WorktreeService(_store, Options.Create(_options), _state, new WorktreeOverlay(_data), new WorktreeGit(), _changes);
        using (var hold = broken ? null : new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal("", service.Revision(room)); // 실행 열쇠를 만들다 예외가 나지 않게
            var ex = await Assert.ThrowsAnyAsync<IOException>(() => service.SyncBeforeRunAsync(room, Path.Combine(_repo, "sub"), CancellationToken.None));
            Assert.Contains(manifest, ex.Message);
            Trash(room);
            var (done, errors) = await service.ProcessDeletesAsync(CancellationToken.None);
            if (broken) // 다시 해도 같으므로 화면 알림을 남기고 끝낸다
            {
                Assert.Equal(1, done);
                Assert.Contains(manifest, Assert.Single(_state.Notices()).Text);
                Assert.Empty(_state.Deletes());
            }
            else
            {
                Assert.Equal(0, done);
                Assert.Contains(manifest, Assert.Single(errors));
                Assert.True(_state.IsPendingDelete(room.Worktree.Id));
            }
        }
        Assert.Equal(broken ? "{ broken" : good, File.ReadAllText(manifest));
        Assert.Equal("root rules\n", File.ReadAllText(Path.Combine(room.Worktree.Root, "CLAUDE.md")));

        if (broken) return;
        Assert.Equal(1, (await service.ProcessDeletesAsync(CancellationToken.None)).Done); // 풀리면 이어서 정리한다
        Assert.False(Directory.Exists(room.Worktree.Root));
    }

    [Fact]
    public async Task Rollback_BrokenManifest_LeavesNotice()
    {
        var wt = (await CreateAsync()).Worktree!;
        _store.RemoveWhere(_ => true);
        _state.AddCreate(new PendingCreate(wt.Id, wt.Root, wt.Branch, wt.BaseCommit, wt.RepoRoot, wt.RepoCommonDir, DateTimeOffset.Now));
        var manifest = Path.Combine(_data, "worktrees", $"overlay-{wt.Id}.json");
        File.WriteAllText(manifest, "{ broken");
        await _service.RecoverCreatesAsync(default);
        Assert.Contains(manifest, Assert.Single(_state.Notices()).Text);
        Assert.Empty(_state.Creates());
        Assert.True(Directory.Exists(wt.Root));
    }

    [Fact]
    public async Task SharedWorktree_ForkKeepsIt_UntilEveryRoomIsDeleted()
    {
        var room = await CreateAsync();
        var (fork, refused) = _service.CreateShared(room,
            () => _store.Create(room.Workspace, room.Level, room.Model, "fork", shape: r => r with { Worktree = room.Worktree }));
        Assert.True(fork is not null, refused);
        Trash(room);
        Assert.False(_state.IsPendingDelete(room.Worktree!.Id)); // 갈래가 아직 쓴다
        Assert.Null(RoomPaths.WhyNotRunnable(_options, fork!, out _));
        Trash(fork!);
        Assert.True(_state.IsPendingDelete(room.Worktree.Id));
    }

    [Fact]
    public async Task CreateShared_RefusedWhenSourceDeletedOrPendingCleanup()
    {
        var room = await CreateAsync();
        Trash(room); // 정리 대기 (아직 처리 안 함)
        var (fork, refused) = _service.CreateShared(room, () => throw new InvalidOperationException("만들면 안 됨"));
        Assert.Null(fork);
        Assert.NotNull(refused);
    }

    [Fact]
    public async Task Cleanup_RoomReferencesAgain_DoesNothing()
    {
        var room = await CreateAsync();
        var wt = room.Worktree!;
        _store.Create(room.Workspace, room.Level, room.Model, "again", shape: r => r with { Worktree = wt });
        await _service.CleanupAsync(wt);
        Assert.True(Directory.Exists(wt.Root));
        Assert.Empty(_state.Notices());
    }

    /// <summary>워크트리 폴더를 화면에서 바꾸면 새 방만 새 자리로 — 옛 방은 그 자리에서 계속 돈다.</summary>
    [Fact]
    public async Task PickedWorktreeFolder_OnlyNewRooms_OldRoomsKeepRunning()
    {
        _options.WorktreeRoot = null;
        _options.AppPaths = new PathStore(Path.Combine(_data, "paths.json"));
        Assert.Null(_options.AppPaths.Set(PathStore.Worktrees, _trees));
        var old = await CreateAsync();
        var next = Path.Combine(_dir, "next");
        Assert.Null(_options.AppPaths.Set(PathStore.Worktrees, next));
        var fresh = await CreateAsync();
        Assert.True(WorkspaceStore.SameOrInside(old.Worktree!.Root, _trees));
        Assert.True(WorkspaceStore.SameOrInside(fresh.Worktree!.Root, next));
        foreach (var room in new[] { old, fresh })
        {
            Assert.Null(RoomPaths.WhyNotRunnable(_options, room, out var work));
            Assert.True(Directory.Exists(work));
        }
    }

    [Fact]
    public async Task Cleanup_OutsideCurrentWorktreeFolder_NotRemoved()
    {
        var room = await CreateAsync();
        var wt = room.Worktree!;
        _options.WorktreeRoot = Path.Combine(_dir, "elsewhere");
        Trash(room);
        await _service.ProcessDeletesAsync(default);
        Assert.True(Directory.Exists(wt.Root));
        Assert.Contains("Chat:WorktreeRoot", Assert.Single(_state.Notices()).Text);
    }

    [Fact]
    public async Task RecoverCreates_UnsavedRoom_RemovesWorktreeAndBranch()
    {
        var room = await CreateAsync();
        var wt = room.Worktree!;
        // 방 저장 전에 앱이 꺼진 것처럼: 방은 없고 만들기 기록만 남음
        _store.RemoveWhere(r => r.Id == room.Id);
        _state.AddCreate(new PendingCreate(wt.Id, wt.Root, wt.Branch, wt.BaseCommit, wt.RepoRoot, wt.RepoCommonDir, DateTimeOffset.Now));
        await _service.RecoverCreatesAsync(default);
        Assert.False(Directory.Exists(wt.Root));
        Assert.False(BranchExists(_repo, wt.Branch));
        Assert.Empty(_state.Creates());
        Assert.Empty(_state.Notices());
    }

    [Fact]
    public async Task RecoverCreates_BranchMoved_KeepsBranch_WithNotice()
    {
        var room = await CreateAsync();
        var wt = room.Worktree!;
        _store.RemoveWhere(r => r.Id == room.Id);
        File.WriteAllText(Path.Combine(wt.Root, "sub", "code.txt"), "moved\n");
        TestGit.Run(wt.Root, "add", "sub/code.txt");
        Commit(wt.Root, "moved");
        _state.AddCreate(new PendingCreate(wt.Id, wt.Root, wt.Branch, wt.BaseCommit, wt.RepoRoot, wt.RepoCommonDir, DateTimeOffset.Now));
        await _service.RecoverCreatesAsync(default);
        Assert.True(BranchExists(_repo, wt.Branch));
        Assert.Single(_state.Notices());
    }

    [Fact]
    public void RoomPaths_BrokenRecord_Unity_RemovedWorkspace_Refused()
    {
        var wt = new WorktreeRef("abcdefabcdef", Path.Combine(_dir, "nowhere"), null, "hbchat/abcdefabcdef", new string('0', 40), _repo, Path.Combine(_repo, ".git"));
        Room R(WorktreeRef w, string workspace = "root", string? unity = null) =>
            new() { Id = "abcdefabcdef", SessionId = "", Workspace = workspace, Level = PermissionLevel.Command, Model = "opus", CreatedAt = default, Worktree = w, UnityProject = unity };

        Assert.Null(RoomPaths.WorkDir(_options, R(wt with { SubPath = "../escape" })));
        Assert.Null(RoomPaths.WorkDir(_options, R(wt with { SubPath = @"C:\abs" })));
        Assert.Null(RoomPaths.WorkDir(_options, R(wt with { Root = "relative" })));
        Assert.Null(RoomPaths.WorkDir(_options, R(wt, workspace: "gone")));
        Assert.Contains("기록", RoomPaths.WhyNotRunnable(_options, R(wt with { SubPath = "../escape" }), out _));
        Assert.Contains("워크트리 폴더가 없", RoomPaths.WhyNotRunnable(_options, R(wt), out _));
        Assert.Contains("Unity", RoomPaths.WhyNotRunnable(_options, R(wt, unity: "u"), out _));
        Assert.Contains("허용 목록", RoomPaths.WhyNotRunnable(_options, R(wt, workspace: "gone"), out _));
        // 일반 방은 원래 작업 폴더 그대로
        var plain = R(wt) with { Worktree = null };
        Assert.Null(RoomPaths.WhyNotRunnable(_options, plain, out var work));
        Assert.Equal(_repo, work);
        Assert.Equal(_repo, RoomPaths.MemoryBase(plain, work));
    }

    [Fact]
    public async Task RepoPeers_WorktreeRoom_IsNotPeerOfOriginalRepoRooms()
    {
        var room = await CreateAsync();
        var plain = _store.Create("root", PermissionLevel.Command, "opus", "plain");
        var (root, peers) = await RepoPeers.FindAsync(plain, _store.All(), _changes, r => RoomPaths.WorkDir(_options, r), _ => RoomActivity.Busy);
        Assert.Equal(Path.GetFullPath(_repo), root, ignoreCase: true);
        Assert.Empty(peers);
        var (wtRoot, _) = await RepoPeers.FindAsync(room, _store.All(), _changes, r => RoomPaths.WorkDir(_options, r), _ => RoomActivity.Busy);
        Assert.Equal(room.Worktree!.Root, wtRoot, ignoreCase: true);
    }

    [Fact]
    public async Task GitChanges_InvalidateRoot_ForgetsFolderAndInside()
    {
        var plain = Directory.CreateDirectory(Path.Combine(_dir, "later", "inner")).FullName;
        Assert.Null(await _changes.RootAsync(plain));
        TestGit.Init(Path.Combine(_dir, "later"));
        Assert.Null(await _changes.RootAsync(plain)); // 기억한 '저장소 아님'
        _changes.InvalidateRoot(Path.Combine(_dir, "later"));
        Assert.Equal(Path.Combine(_dir, "later"), await _changes.RootAsync(plain), ignoreCase: true);
    }

    [Fact]
    public void ClaudeArgs_GitFileProtected_AllLevels_AndWorktreeFoldersAtAppLevel()
    {
        var spec = new RunSpec(PermissionLevel.App, "opus", "11111111-1111-1111-1111-111111111111", false, "C:/data/mcp.json", "hb-orchestration", "규칙")
        {
            ProtectedWorktreeFolders = [@"C:\Users\me\HB_Worktrees"],
        };
        var args = ClaudeArgs.Build(spec, ["opus"]);
        Assert.Contains("Edit(**/.git)", args);
        Assert.Contains("Edit(//c/Users/me/HB_Worktrees/**/.git)", args);
        Assert.Contains("Edit(//c/Users/me/HB_Worktrees/**/.claude/**)", args);
        Assert.Contains("Edit(//c/Users/me/HB_Worktrees/**/.mcp*.json)", args);
        Assert.Throws<ArgumentException>(() => ClaudeArgs.Build(spec with { ProtectedWorktreeFolders = [@"C:\odd (1)\trees"] }, ["opus"]));
        Assert.Contains("Edit(**/.git)", ClaudeArgs.Build(spec with { Level = PermissionLevel.Command, ProtectedWorktreeFolders = [] }, ["opus"]));
        Assert.Equal(".git", WorkspaceStore.InsideBlockedName(@"C:\w\.git")); // 앱 단계 쓰기 판정도 워크트리 .git 파일을 막는다
    }
}
