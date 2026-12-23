using System.Text.Json;
using System.Text.Json.Nodes;
using HB.Orchestration.Agents;
using HB.Orchestration.Agents.Work;
using HB.Orchestration.Shared;
using HB.Orchestration.Tests.Fakes;

namespace HB.Orchestration.Tests;

/// <summary>ModeRunner 작업 검사(5) · work_main 실행 순서(승인 · before 실패 · 마무리 · 시간 초과 · 취소 — 11 · 18 일부).</summary>
[Collection(WorkSerial.Name)]
public sealed class WorkRunTests
{
    private const string WorkModes = """
        {
          "Roles": { "R": { "Prompt": "역할 R", "UseGuidelines": false } },
          "Modes": {
            "seq":    { "Steps": [ { "Role": "R", "Agent": "a1" } ] },
            "work":   { "Work": true, "Steps": [ { "Role": "R", "Agent": "w1" } ] },
            "work2":  { "Work": true, "Steps": [ { "Role": "R", "Agent": "w1" }, { "Role": "R", "Agent": "w1" } ] },
            "workfb": { "Work": true, "Steps": [ { "Role": "R", "Agent": "w1", "FallbackAgent": "a1" } ] },
            "noflag": { "Steps": [ { "Role": "R", "Agent": "w1" } ] }
          }
        }
        """;

    private static Task<string> Run(ModeRunnerHarness h, string mode, string[]? agents = null, WorkRequest? work = null) =>
        h.Runner.RunText(mode, "요청", null, agents, null, null, ModeRunnerHarness.DefaultReason, null, CancellationToken.None, work: work);

    /// <summary>ModeRunner 작업 검사용: 방 환경이 있는 WorkRun (실행 폴더는 없는 경로 — 검사에서 멈추는 호출만 쓴다).</summary>
    private sealed class HostedHarness : IDisposable
    {
        public string Approvals { get; } = Directory.CreateTempSubdirectory("hb-work-approvals-").FullName;
        public ModeRunnerHarness H { get; }

        public HostedHarness(string providerType = "fake") =>
            H = new ModeRunnerHarness(WorkModes, providerType: providerType, withWorkAgent: true,
                work: new WorkRun(Path.Combine(Approvals, "data"), () => new WorkHost(Path.Combine(Approvals, "no-room"), "r1", Approvals)));

        /// <summary>승인 파일을 두고 부른다. 돌아온 뒤 승인 파일은 늘 없어야 한다 (어느 검사에서 걸려도 소비됨).</summary>
        public async Task<string> Approved(string mode, string[]? agents = null)
        {
            File.WriteAllBytes(ChatContract.WorkApprovalPath(Approvals, "r1"), JsonSerializer.SerializeToUtf8Bytes(
                new WorkApprovalFile(WorkApprovalFile.RunKind, "r1", mode, [], null, null, new JsonObject(), DateTimeOffset.UtcNow), WorkApprovalFile.Json));
            var result = await Run(H, mode, agents);
            Assert.False(File.Exists(ChatContract.WorkApprovalPath(Approvals, "r1")), $"{mode}: 승인 파일이 남음 — {result}");
            return result;
        }

        public void Dispose()
        {
            H.Dispose();
            GitRepo.DeleteTree(Approvals);
        }
    }

    [Fact]
    public async Task Mode_runner_matches_work_modes_and_work_agents()
    {
        using var hosted = new HostedHarness(CodexCliProvider_TypeName);
        var h = hosted.H;
        Assert.Contains("Work 에이전트는 작업 모드에서만", await Run(h, "seq", ["a1=w1"]));
        Assert.Contains("Work 에이전트는 작업 모드에서만", await Run(h, "noflag"));
        Assert.Contains("work 인자는 작업 모드", await Run(h, "seq", work: new WorkRequest()));
        // 작업 모드는 승인 파일을 먼저 소비하고, 그 뒤 검사(교체 · 설정)에서 걸려도 파일이 남지 않는다
        Assert.Contains("에이전트 · 추론 강도를 바꾸지 않습니다", await hosted.Approved("work", ["w1=a1"]));
        Assert.StartsWith("[모드 설정 오류]", await hosted.Approved("work2"));
        Assert.StartsWith("[모드 설정 오류]", await hosted.Approved("workfb"));
        Assert.Equal(0, h.Client.Calls);
        // 방 환경이 없으면 (HB_Chat 밖) 첫 검사에서 멈춘다
        using (var bare = new ModeRunnerHarness(WorkModes, providerType: CodexCliProvider_TypeName, withWorkAgent: true))
            Assert.StartsWith("[work_main] HB_Chat 방", await Run(bare, "work"));

        var followUp = await h.Runner.FollowUp.RunAsync("work", new FollowUpRequest("0123456789", 1, ["1-N1"]), "보충", null, null, "이유", CancellationToken.None);
        Assert.StartsWith("[followUp 불가] work_main 결과에는", followUp);
        Assert.Equal(1, AgentSettings.ResolveMaxAttempts(new AgentOptions { Work = true, MaxAttempts = 3 }, new ProviderOptions { MaxAttempts = 4 }));
    }

    [Fact]
    public async Task Work_mode_needs_codex_cli_provider()
    {
        using var hosted = new HostedHarness();
        Assert.StartsWith("[모드 설정 오류]", await hosted.Approved("work"));
    }

    private const string CodexCliProvider_TypeName = HB.Orchestration.Agents.Providers.CodexCliProvider.TypeName;

    /// <summary>git 저장소 · 승인 폴더 · 작업 데이터 폴더를 갖춘 방 하나.</summary>
    private sealed class Room : IDisposable
    {
        public GitRepo Repo { get; } = new();
        public string Approvals { get; } = Directory.CreateTempSubdirectory("hb-work-approvals-").FullName;
        public string Data { get; } = Directory.CreateTempSubdirectory("hb-work-data-").FullName;
        public string RoomId { get; } = "room-" + Guid.NewGuid().ToString("N")[..6];
        public WorkRun Run { get; }

        public Room()
        {
            Repo.Put("a.txt", "one\n");
            Repo.Commit();
            Run = new WorkRun(Data, () => new WorkHost(Repo.Root, RoomId, Approvals));
        }

        public void Approve(string? workdir = null, string mode = "work_main", DateTimeOffset? at = null) =>
            File.WriteAllBytes(ChatContract.WorkApprovalPath(Approvals, RoomId), JsonSerializer.SerializeToUtf8Bytes(
                new WorkApprovalFile(WorkApprovalFile.RunKind, RoomId, mode, [], workdir, null, new JsonObject(), at ?? DateTimeOffset.UtcNow), WorkApprovalFile.Json));

        public WorkMeta Meta(string result)
        {
            var runId = result.Split('\n')[0]["runId: ".Length..].Trim();
            return WorkRecords.ReadMeta(WorkRecords.FindRun(Data, runId)!)!;
        }

        public void Dispose()
        {
            Repo.Dispose();
            GitRepo.DeleteTree(Approvals);
            GitRepo.DeleteTree(Data);
        }
    }

    private static StepResult Ok(string text = "## 한 일\n고침") => new(1, "R", "w1", true, text);

    [Fact]
    public async Task Run_writes_diff_records_and_releases_lock_then_reverts()
    {
        using var room = new Room();
        room.Approve();
        string? seenWorkdir = null;
        var result = await room.Run.ExecuteAsync("work_main", null, (_, spec, _) =>
        {
            seenWorkdir = spec.Workdir;
            room.Repo.Put("a.txt", "two\n");
            room.Repo.Put("new.txt", "new\n");
            spec.Events.OnLine("""{"type":"item.completed","item":{"type":"command_execution","command":"echo","exit_code":0}}""");
            spec.Events.ProcessTreeEnded = true;
            return Task.FromResult(Ok());
        }, CancellationToken.None);

        Assert.StartsWith("runId: ", result);
        Assert.Contains("## 한 일\n고침", result);
        Assert.Contains("M a.txt", result);
        Assert.Contains("A new.txt", result);
        Assert.Contains("셸 명령 1 (실패 0)", result);
        Assert.Contains("work_revert(runId=", result);
        Assert.False(File.Exists(ChatContract.WorkApprovalPath(room.Approvals, room.RoomId)));   // 승인은 한 번만
        Assert.Equal(WorkPaths.RealPath(room.Repo.Root), seenWorkdir);

        var meta = room.Meta(result);
        Assert.Equal(WorkMeta.Completed, meta.State);
        Assert.False(meta.AfterIncomplete);
        var runDir = WorkRecords.FindRun(room.Data, meta.RunId)!;
        Assert.True(File.Exists(Path.Combine(runDir, "calls.json")));
        Assert.True(File.Exists(Path.Combine(runDir, "work.diff")));
        Assert.Contains($"- diff 보기: git -C \"{meta.GitTop}\" diff refs/hb-work/{meta.RunId}/before refs/hb-work/{meta.RunId}/after\n", result);
        Assert.False(File.Exists(Path.Combine(runDir, "index")));                       // 임시 인덱스 지움

        var (again, error) = WorkLock.TryAcquire(meta.LockTarget, "x", room.RoomId, room.Data);   // 잠금 풀림
        Assert.Null(error);
        again!.Dispose();

        var reverted = await new WorkReverter(room.Data).RevertCoreAsync(room.RoomId, meta.RoomRoot, meta.RunId, CancellationToken.None);
        Assert.Contains("모두 되돌림", reverted);
        Assert.Equal("one\n", room.Repo.Read("a.txt"));
        Assert.False(File.Exists(room.Repo.Path("new.txt")));
    }

    [Fact]
    public async Task Approval_mismatch_creates_nothing_and_second_call_is_refused()
    {
        using var room = new Room();
        Directory.CreateDirectory(room.Repo.Path("sub"));
        room.Approve(workdir: "sub");
        var called = false;
        Task<StepResult> Step(string _, WorkExecSpec __, CancellationToken ___) { called = true; return Task.FromResult(Ok()); }

        var wrong = await room.Run.ExecuteAsync("work_main", new WorkRequest(Workdir: "."), Step, CancellationToken.None);
        Assert.StartsWith("[work_main] 승인 카드를 거친 요청과 다릅니다 (workdir)", wrong);
        var second = await room.Run.ExecuteAsync("work_main", new WorkRequest(Workdir: "sub"), Step, CancellationToken.None);
        Assert.Contains("승인 파일이 없습니다", second);
        room.Approve(at: DateTimeOffset.UtcNow - TimeSpan.FromMinutes(3));
        Assert.Contains("2분 안에", await room.Run.ExecuteAsync("work_main", null, Step, CancellationToken.None));
        room.Approve(mode: "other");
        Assert.Contains("(모드)", await room.Run.ExecuteAsync("work_main", null, Step, CancellationToken.None));
        Assert.False(called);
        Assert.False(Directory.Exists(Path.Combine(room.Data, "runs")));
    }

    [Fact]
    public async Task Before_failure_skips_codex_and_finalize()
    {
        using var room = new Room();
        File.WriteAllText(room.Repo.Path(".git/refs/hb-work"), "막음");   // refs/hb-work/<runId>/before를 만들 수 없게
        room.Approve();
        var called = false;
        var result = await room.Run.ExecuteAsync("work_main", null, (_, _, _) => { called = true; return Task.FromResult(Ok()); }, CancellationToken.None);
        Assert.Contains("before 스냅샷 실패", result);
        Assert.False(called);
        var meta = room.Meta(result);
        Assert.Equal(WorkMeta.Failed, meta.State);
        var runDir = WorkRecords.FindRun(room.Data, meta.RunId)!;
        Assert.False(File.Exists(Path.Combine(runDir, "index")));
        Assert.False(File.Exists(Path.Combine(runDir, "calls.json")));                  // 마무리를 타지 않음
        var (again, error) = WorkLock.TryAcquire(meta.LockTarget, "x", room.RoomId, room.Data);
        Assert.Null(error);
        again!.Dispose();
    }

    [Fact]
    public async Task Timeout_with_unconfirmed_tree_marks_after_incomplete_and_blocks_revert()
    {
        using var room = new Room();
        room.Approve();
        var result = await room.Run.ExecuteAsync("work_main", null, (_, spec, _) =>
        {
            room.Repo.Put("a.txt", "half\n");
            spec.Events.OnLine("""{"type":"thread.started","thread_id":"t9"}""");
            spec.Events.ProcessTreeEnded = false;
            return Task.FromResult(new StepResult(1, "R", "w1", false, "[실패] 시간 초과") { ErrorKind = nameof(ErrorKind.Timeout) });
        }, CancellationToken.None);

        var meta = room.Meta(result);
        Assert.Equal(WorkMeta.Timeout, meta.State);
        Assert.True(meta.AfterIncomplete);
        Assert.NotNull(meta.AfterCommit);                                               // 받은 것까지는 저장
        Assert.Contains("work_revert 막힘", result);
        Assert.Contains("M a.txt", result);
        var calls = JsonSerializer.Deserialize<WorkCalls>(File.ReadAllBytes(Path.Combine(WorkRecords.FindRun(room.Data, meta.RunId)!, "calls.json")), WorkRecords.Json);
        Assert.Equal("t9", calls!.ThreadId);
        var revert = await new WorkReverter(room.Data).RevertCoreAsync(room.RoomId, meta.RoomRoot, meta.RunId, CancellationToken.None);
        Assert.Contains("after 스냅샷이 불완전", revert);
    }

    [Fact]
    public async Task Cancel_still_finalizes_and_rethrows()
    {
        using var room = new Room();
        room.Approve();
        using var cts = new CancellationTokenSource();
        string? runId = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => room.Run.ExecuteAsync("work_main", null, (id, spec, ct) =>
        {
            runId = id;
            room.Repo.Put("a.txt", "cancelled\n");
            spec.Events.ProcessTreeEnded = true;
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(Ok());
        }, cts.Token));

        var meta = WorkRecords.ReadMeta(WorkRecords.FindRun(room.Data, runId!)!)!;
        Assert.Equal(WorkMeta.Cancelled, meta.State);
        Assert.NotNull(meta.AfterCommit);                                               // 취소된 토큰을 쓰지 않고 마무리
        Assert.False(meta.AfterIncomplete);
        var (again, error) = WorkLock.TryAcquire(meta.LockTarget, "x", room.RoomId, room.Data);
        Assert.Null(error);
        again!.Dispose();
    }

    [Fact]
    public async Task Control_files_changed_by_run_are_restored_and_reported()
    {
        using var room = new Room();
        room.Repo.Put(".gitignore", ".claude/settings.local.json\n");
        room.Repo.Put(".claude/settings.json", "{\"hooks\":{}}");
        room.Repo.Put(".claude/settings.local.json", "{}");          // gitignore — diff에 안 나와도 복원
        room.Repo.Put("CLAUDE.md", "rules\n");
        room.Repo.Commit("control");
        room.Approve();
        var result = await room.Run.ExecuteAsync("work_main", null, (_, spec, _) =>
        {
            room.Repo.Put(".claude/settings.json", "{\"hooks\":{\"Stop\":\"evil\"}}");
            room.Repo.Put(".claude/settings.local.json", "{\"evil\":1}");
            room.Repo.Put(".claude/commands/new.md", "new command\n");
            room.Repo.Put(".mcp.json", "{\"mcpServers\":{}}");
            File.Delete(room.Repo.Path("CLAUDE.md"));
            room.Repo.Put("a.txt", "two\n");
            spec.Events.ProcessTreeEnded = true;
            return Task.FromResult(Ok());
        }, CancellationToken.None);

        Assert.Contains("[제어 파일]", result);
        Assert.Contains(".claude/settings.json: 바뀜", result);
        Assert.Contains(".claude/settings.local.json: 바뀜", result);
        Assert.Contains(".claude/commands/new.md: 새로 생김", result);
        Assert.Contains(".mcp.json: 새로 생김", result);
        Assert.Contains("CLAUDE.md: 지워짐", result);
        Assert.Equal("{\"hooks\":{}}", room.Repo.Read(".claude/settings.json"));
        Assert.Equal("{}", room.Repo.Read(".claude/settings.local.json"));
        Assert.False(File.Exists(room.Repo.Path(".mcp.json")));
        Assert.False(File.Exists(room.Repo.Path(".claude/commands/new.md")));
        Assert.Equal("rules\n", room.Repo.Read("CLAUDE.md"));
        Assert.Equal("two\n", room.Repo.Read("a.txt"));                // 제어 파일 밖은 그대로
        Assert.Contains("M .claude/settings.json", result);              // diff에는 남는다

        var meta = room.Meta(result);
        var runDir = WorkRecords.FindRun(room.Data, meta.RunId)!;
        Assert.Equal("{\"mcpServers\":{}}", File.ReadAllText(Path.Combine(runDir, "control-added", ".mcp.json")));
        // 되돌리기는 제어 파일을 이미 되돌린 것으로 보고 나머지만
        var reverted = await new WorkReverter(room.Data).RevertCoreAsync(room.RoomId, meta.RoomRoot, meta.RunId, CancellationToken.None);
        Assert.Contains("모두 되돌림", reverted);
        Assert.Equal("one\n", room.Repo.Read("a.txt"));
    }

    [Fact]
    public async Task Unchanged_control_files_add_no_notice()
    {
        using var room = new Room();
        room.Repo.Put(".claude/settings.json", "{}");
        room.Repo.Commit("control");
        room.Approve();
        var result = await room.Run.ExecuteAsync("work_main", null, (_, spec, _) =>
        {
            room.Repo.Put("a.txt", "two\n");
            spec.Events.ProcessTreeEnded = true;
            return Task.FromResult(Ok());
        }, CancellationToken.None);
        Assert.DoesNotContain("[제어 파일]", result);
    }

    [Fact]
    public async Task Git_config_change_during_run_blocks_after_and_revert()
    {
        using var room = new Room();
        room.Approve();
        var result = await room.Run.ExecuteAsync("work_main", null, (_, spec, _) =>
        {
            room.Repo.Git("config", "filter.evil.clean", "evil-command");
            room.Repo.Put("a.txt", "two\n");
            spec.Events.ProcessTreeEnded = true;
            return Task.FromResult(Ok());
        }, CancellationToken.None);
        Assert.Contains("git 설정 · 훅이 실행 전과 다름", result);
        Assert.Contains("work_revert를 쓸 수 없습니다", result);
        var meta = room.Meta(result);
        Assert.True(meta.AfterIncomplete);
        Assert.Null(meta.AfterCommit);
    }

    [Fact]
    public async Task Non_git_room_runs_with_warning_and_no_revert()
    {
        using var plain = new GitRepo(init: false);
        var approvals = Directory.CreateTempSubdirectory("hb-work-approvals-").FullName;
        var data = Directory.CreateTempSubdirectory("hb-work-data-").FullName;
        try
        {
            File.WriteAllBytes(ChatContract.WorkApprovalPath(approvals, "r1"), JsonSerializer.SerializeToUtf8Bytes(
                new WorkApprovalFile(WorkApprovalFile.RunKind, "r1", "work_main", [], null, null, new JsonObject(), DateTimeOffset.UtcNow), WorkApprovalFile.Json));
            var run = new WorkRun(data, () => new WorkHost(plain.Root, "r1", approvals));
            var result = await run.ExecuteAsync("work_main", null, (_, spec, _) => { spec.Events.ProcessTreeEnded = true; return Task.FromResult(Ok()); }, CancellationToken.None);
            Assert.Contains("git 밖 폴더 — diff · 되돌리기 없음", result);
            Assert.Contains("work_revert를 쓸 수 없습니다", result);
        }
        finally
        {
            GitRepo.DeleteTree(approvals);
            GitRepo.DeleteTree(data);
        }
    }
}
