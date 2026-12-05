using System.Text;
using System.Text.Json;
using HB.Orchestration.Shared;

namespace HB.Orchestration.Agents.Work;

/// <summary>Codex 한 단계를 부른다 (ModeRunner가 프롬프트 · 호출 정보를 만들어 넘긴다). spec은 CallMeta.Work로 간다.</summary>
public delegate Task<StepResult> WorkStepRunner(string runId, WorkExecSpec spec, CancellationToken ct);

/// <summary>
/// work_main 실행 순서 전체: 환경 · 승인 · 서버 정의 · 작업 폴더 검사 → git 판별 → 잠금 → 만료 정리 → before 스냅샷 →
/// Codex 한 단계 → 마무리(자손 종료 확인 · after · diff · 호출 기록 · meta.json) → 결과 글.
/// 실행 전 검사에서 걸리면 아무것도 만들지 않는다. before가 실패하면 Codex를 띄우지 않고 마무리도 타지 않는다.
/// </summary>
/// <param name="dataRoot">작업 데이터 폴더 (기본 <see cref="WorkPaths.DataRoot"/>). 시험이 바꾼다.</param>
/// <param name="readHost">HB_Chat 방 환경 읽기 (기본 환경 변수). 시험이 바꾼다.</param>
public sealed class WorkRun(string? dataRoot = null, Func<WorkHost?>? readHost = null)
{
    private string DataRoot => dataRoot ?? WorkPaths.DataRoot;
    private const string Fail = "[work_main] ";

    /// <summary>before 스냅샷 상한 (확정 P4 이후 4).</summary>
    public static readonly TimeSpan BeforeLimit = TimeSpan.FromSeconds(45);

    /// <summary>마무리(after · diff · 기록) 상한. 취소된 토큰을 쓰지 않는다.</summary>
    public static readonly TimeSpan FinalizeLimit = TimeSpan.FromSeconds(60);

    public const int MaxListedFiles = 200;

    /// <summary>승인을 통과한 실행 (환경 · 서버 정의). <see cref="Admit"/>이 만든다.</summary>
    public sealed record Admission(WorkHost Host, IReadOnlyList<WorkServer> Servers, string ModeName);

    /// <summary>
    /// 환경 · 승인 파일 소비 · 서버 정의 검사. 모드 이름을 안 뒤 다른 검사보다 먼저 부른다 —
    /// 승인 파일은 여기서 읽자마자 지워져, 뒤 검사(입력 길이 · 첨부 등)에서 걸려도 남지 않는다.
    /// </summary>
    public (Admission? Admitted, string? Error) Admit(string modeName, WorkRequest? request)
    {
        if ((readHost ?? (() => WorkHost.Read()))() is not { } host) return (null, Fail + "HB_Chat 방(명령 이상 · 기본 서버 켬)에서만 돕니다.");
        var names = request?.McpServers?.Select(n => n?.Trim() ?? "").Where(n => n.Length > 0).ToList() ?? [];
        var (approval, approvalError) = WorkApproval.ConsumeRun(host.Approvals, host.RoomId, modeName, names, request?.Workdir, DateTimeOffset.UtcNow);
        if (approvalError is not null) return (null, Fail + approvalError);

        var (validated, serverError) = WorkServerRules.Validate(approval!.Servers!);
        if (serverError is not null) return (null, Fail + serverError);
        if (!validated!.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(names))
            return (null, Fail + "승인 파일의 서버 정의가 붙일 서버 목록과 다릅니다.");
        return (new Admission(host, validated!, modeName), null);
    }

    public async Task<string> ExecuteAsync(string modeName, WorkRequest? request, WorkStepRunner runStep, CancellationToken ct)
    {
        var (admitted, error) = Admit(modeName, request);
        return error ?? await ExecuteAsync(admitted!, request, runStep, ct);
    }

    public async Task<string> ExecuteAsync(Admission admitted, WorkRequest? request, WorkStepRunner runStep, CancellationToken ct)
    {
        var (host, servers, modeName) = admitted;
        string roomRoot;
        try { roomRoot = WorkPaths.RealPath(host.Root); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Fail + $"방 작업 폴더를 열지 못했습니다 ({ex.Message})."; }
        var (workdir, workdirError) = WorkPaths.ResolveWorkdir(roomRoot, request?.Workdir);
        if (workdirError is not null) return Fail + workdirError;

        var detected = await WorkSnapshot.DetectAsync(roomRoot, workdir!, ct);
        if (detected.Error is not null) return Fail + detected.Error;
        var lockTarget = detected.GitTop ?? roomRoot;

        // ── 잠금 ──
        var runId = Guid.NewGuid().ToString("N")[..10];
        var (held, lockError) = WorkLock.TryAcquire(lockTarget, runId, host.RoomId, DataRoot);
        if (lockError is not null) return Fail + lockError;
        using var _ = held;

        var warnings = new List<string>();
        try { warnings.AddRange(await WorkRecords.CleanupExpiredAsync(DataRoot, lockTarget, detected.GitTop, runId, DateTimeOffset.UtcNow, ct)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { warnings.Add($"만료 정리 실패 ({ex.Message})"); }

        var runDir = WorkRecords.RunDir(DataRoot, lockTarget, runId);
        var meta = new WorkMeta(runId, host.RoomId, roomRoot, workdir!, lockTarget, detected.IsGit, detected.GitTop, detected.Scope,
            null, null, false, false, false, null, [.. servers.Select(s => s.Name)], null, null, 0, DateTimeOffset.UtcNow, WorkMeta.Running);
        try
        {
            Directory.CreateDirectory(runDir);
            WorkRecords.WriteMeta(runDir, meta);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Fail + $"실행 기록 폴더를 만들지 못했습니다 ({ex.Message})."; }

        // ── 제어 파일 사본 (실패면 Codex를 띄우지 않는다) ──
        var control = new WorkControlFiles(roomRoot, runDir);
        try { control.Capture(); }
        catch (InvalidOperationException ex)
        {
            WorkRecords.WriteMeta(runDir, meta with { State = WorkMeta.Failed });
            return $"runId: {runId}\n{Fail}{ex.Message} — Codex를 부르지 않았습니다.";
        }

        // ── before 스냅샷 (전용 catch — 실패면 Codex를 띄우지 않고 마무리도 타지 않는다) ──
        WorkSnapshot? snapshot = null;
        if (detected.IsGit)
        {
            snapshot = new WorkSnapshot(detected.GitTop!, detected.Scope!, runDir, runId);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(BeforeLimit);
            try { await snapshot.CaptureBeforeAsync(limit.Token); }
            catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or IOException or UnauthorizedAccessException)
            {
                snapshot.DeleteIndex();
                await WorkSnapshot.DeleteRefAsync(detected.GitTop!, runId, "before", CancellationToken.None);
                var cancelled = ct.IsCancellationRequested;
                WorkRecords.WriteMeta(runDir, meta with { State = cancelled ? WorkMeta.Cancelled : WorkMeta.Failed });
                if (cancelled) throw;
                var why = ex is OperationCanceledException ? $"{BeforeLimit.TotalSeconds:0}초 안에 끝나지 않음" : ex.Message;
                return $"runId: {runId}\n{Fail}before 스냅샷 실패 — Codex를 부르지 않았습니다 ({why}).";
            }
        }

        // ── Codex 한 단계 → 마무리 (예외 · 취소여도 마무리는 돈다) ──
        var events = new CodexEventCollector();
        StepResult? result = null;
        var state = WorkMeta.Failed;
        Finalized? done = null;
        try
        {
            result = await runStep(runId, new WorkExecSpec(workdir!, servers, events), ct);
            state = result.Success ? WorkMeta.Completed : result.ErrorKind == nameof(ErrorKind.Timeout) ? WorkMeta.Timeout : WorkMeta.Failed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            state = WorkMeta.Cancelled;
            throw;
        }
        finally
        {
            done = await FinalizeAsync(meta, snapshot, control, runDir, events, state);
        }

        return Format(runId, modeName, result!, done!, detected.Note, warnings);
    }

    /// <summary>마무리 결과 (결과 글에 쓴다).</summary>
    private sealed record Finalized(WorkMeta Meta, IReadOnlyList<string> Names, WorkCalls Calls, string? DiffPath, IReadOnlyList<string> Problems,
        IReadOnlyList<string> ControlRestored);

    private static async Task<Finalized> FinalizeAsync(WorkMeta meta, WorkSnapshot? snapshot, WorkControlFiles control, string runDir, CodexEventCollector events, string state)
    {
        using var limit = new CancellationTokenSource(FinalizeLimit);
        var problems = new List<string>();
        var calls = events.Snapshot();
        // null = Codex를 띄우지 않음 (명령줄 길이 거절 등) — 남은 프로세스가 없다.
        var (afterIncomplete, reason) = calls.ProcessTreeEnded == false ? (true, "자손 프로세스 종료를 확인하지 못함") : (false, (string?)null);
        var diffIncomplete = false;
        IReadOnlyList<string> names = [];
        string? diffPath = null;

        if (snapshot is not null)
        {
            try { await snapshot.CaptureAfterAsync(limit.Token); }
            catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or IOException or UnauthorizedAccessException)
            {
                afterIncomplete = true;
                reason = ex is OperationCanceledException ? $"after 스냅샷이 {FinalizeLimit.TotalSeconds:0}초 안에 끝나지 않음" : $"after 스냅샷 실패: {ex.Message}";
            }
            if (snapshot.AfterCommit is not null)
            {
                diffPath = Path.Combine(runDir, "work.diff");
                try { names = await snapshot.WriteDiffAsync(diffPath, limit.Token); }
                catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or IOException or UnauthorizedAccessException)
                {
                    diffIncomplete = true;
                    problems.Add($"diff 실패: {(ex is OperationCanceledException ? "시간 초과" : ex.Message)}");
                }
            }
            snapshot.DeleteIndex();
        }

        // 제어 파일은 after · diff 뒤에 되돌린다 (diff에 바뀐 내용이 남고, work_revert는 그 경로를 '이미 되돌림'으로 본다).
        var controlRestored = control.Restore();

        try { File.WriteAllBytes(Path.Combine(runDir, "calls.json"), JsonSerializer.SerializeToUtf8Bytes(calls, WorkRecords.Json)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { problems.Add($"호출 기록(calls.json) 저장 실패 ({ex.Message})"); }

        var final = meta with
        {
            BeforeCommit = snapshot?.BeforeCommit,
            AfterCommit = snapshot?.AfterCommit,
            AfterIncomplete = afterIncomplete,
            DiffIncomplete = diffIncomplete,
            GitTampered = snapshot?.GitTampered ?? false,
            TamperDetail = snapshot?.TamperDetail,
            AfterRawSha256 = snapshot?.AfterRawSha256,
            AddedCreatedUtc = snapshot?.AddedCreatedUtc,
            UntrackedBytesAdded = snapshot?.UntrackedBytesAdded ?? 0,
            State = state,
            IncompleteReason = reason,
            GitConfigSha256 = snapshot?.ConfigFingerprint,
        };
        try { WorkRecords.WriteMeta(runDir, final); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { problems.Add($"meta.json 저장 실패 ({ex.Message}) — work_revert가 이 실행을 찾지 못할 수 있음"); }
        return new Finalized(final, names, calls, diffIncomplete ? null : diffPath, problems, controlRestored);
    }

    private static string Format(string runId, string modeName, StepResult result, Finalized done, string? detectNote, List<string> warnings)
    {
        var meta = done.Meta;
        var sb = new StringBuilder();
        sb.Append($"## 작업 결과 ({modeName})\n");
        if (done.ControlRestored.Count > 0)
        {
            sb.Append("- [제어 파일] Codex 실행 중 바뀐 설정 · 훅 · 지시 파일을 실행 전으로 되돌렸습니다 (다음 턴이 읽지 않게). 사용자에게 알리세요:\n");
            foreach (var line in done.ControlRestored) sb.Append("  - ").Append(line).Append('\n');
        }
        sb.Append($"- 상태: {meta.State}\n");
        sb.Append($"- 작업 폴더: {meta.Workdir}\n");
        sb.Append($"- 붙인 MCP 서버: {(meta.McpServers.Count == 0 ? "없음" : string.Join(", ", meta.McpServers))}\n");

        if (meta.IsGit && meta.AfterCommit is not null)
        {
            sb.Append($"- 바뀐 파일 {done.Names.Count}개{(meta.DiffIncomplete ? " (diff 불완전 — 목록이 없거나 모자랄 수 있음)" : "")}\n");
            foreach (var line in done.Names.Take(MaxListedFiles)) sb.Append("  ").Append(line).Append('\n');
            if (done.Names.Count > MaxListedFiles) sb.Append($"  … 외 {done.Names.Count - MaxListedFiles}개\n");
            if (done.DiffPath is not null) sb.Append($"- diff: {done.DiffPath}\n");
            // 작업 폴더 밖 diff 파일을 못 읽는 방도 git으로 볼 수 있게.
            sb.Append($"- diff 보기: git -C \"{meta.GitTop}\" diff refs/hb-work/{runId}/before refs/hb-work/{runId}/after\n");
        }

        var calls = done.Calls;
        var mcp = calls.McpCallCount == 0 ? "MCP 호출 0"
            : $"MCP 호출 {calls.McpCallCount} (" + string.Join(", ", calls.McpCalls.GroupBy(c => (c.Server, c.Tool, c.Status))
                .Select(g => $"{g.Key.Server}.{g.Key.Tool} {g.Key.Status} ×{g.Count()}")) + ")";
        sb.Append($"- 호출: 셸 명령 {calls.CommandCount} (실패 {calls.CommandFailures}) · {mcp} · file_change {calls.FileChangeCount}{(calls.Truncated ? " · 기록 잘림" : "")}\n");

        sb.Append("- 경고:\n");
        var all = new List<string>
        {
            "MCP 서버는 샌드박스 밖, 서버 도구는 묻지 않고 허용",
            "되돌리기 보장 밖: LFS 미캐시 · 서브모듈 내부 · 링크 · 빈 폴더 · gitignore 파일 · %TEMP% (셸이 쓸 수 있음) · 작업 폴더 밖 (MCP 서버가 쓴 것 포함) · mtime과 크기를 보존한 수정",
            "되돌려도 사용자 인덱스(staged)는 그대로",
            "방 루트의 제어 파일(.claude · .codex · .agents · .mcp.json · CLAUDE.md · CLAUDE.local.md · AGENTS.md · hb-modes.json)은 실행 뒤 자동 복원 — 훅이 부르는 다른 스크립트 · 하위 폴더 CLAUDE.md는 diff로 확인",
        };
        if (!meta.IsGit) all.Add(detectNote ?? "git 밖 폴더 — diff · 되돌리기 없음");
        else if (detectNote is not null) all.Add(detectNote);
        if (meta.GitTampered) all.Add($"실행 중 HEAD · 인덱스 · hb-work ref가 바뀜 ({meta.TamperDetail}) — 자동 복구하지 않음, 이 실행의 work_revert는 막힘");
        if (meta.AfterIncomplete) all.Add($"after 스냅샷 불완전 ({meta.IncompleteReason}) — work_revert 막힘");
        if (meta.DiffIncomplete) all.Add("diff 파일 불완전 — 되돌리기는 가능");
        if (meta.UntrackedBytesAdded > 0)
            all.Add($"이번 스냅샷이 .git/objects에 넣은 미추적 파일 {meta.UntrackedBytesAdded / (1024.0 * 1024):0.##} MB (ref를 지워도 gc 전까지 남음)");
        all.AddRange(warnings);
        all.AddRange(done.Problems);
        foreach (var w in all) sb.Append("  - ").Append(w).Append('\n');

        var revertable = meta.IsGit && !meta.GitTampered && !meta.AfterIncomplete && meta.AfterCommit is not null && WorkMeta.RevertableStates.Contains(meta.State);
        sb.Append(revertable
            ? $"- 되돌리기: work_revert(runId=\"{runId}\") — 승인 카드를 거친다. 그 뒤 고친 파일은 건너뛴다.\n"
            : "- 되돌리기: 이 실행은 work_revert를 쓸 수 없습니다.\n");

        var note = sb.ToString().TrimEnd();
        return ResultFormatter.Format(runId, [result], returnAll: true, note);
    }
}
