using HB.Orchestration.Agents.Providers;
using HB.Orchestration.Agents.Work;
using System.Text;
using HB.Orchestration.Shared;

namespace HB.Orchestration.Agents;

/// <summary>
/// modes.json의 모드를 실행한다.
/// MAF 내장 순차 워크플로는 대화 전체를 다음 에이전트에 넘기므로, 토큰을 아끼려고
/// 단계마다 무엇을 넘길지(Sees)를 직접 제어하는 얇은 실행기를 둔다. 각 단계 자체는 MAF 에이전트다.
/// </summary>
public sealed class ModeRunner
{
    private readonly AgentCatalog _catalog;
    private readonly AgentRunner _runner;
    private readonly SessionTracker _sessions;
    private readonly WorkRun _workRun;
    private readonly ModePlanner _planner;
    private readonly ModeFlows _flows;

    public ModeRunner(ModeStore store, AgentCatalog catalog, AgentRunner runner, SessionTracker sessions, WorkRun workRun)
    {
        (_catalog, _runner, _sessions, _workRun) = (catalog, runner, sessions, workRun);
        _planner = new ModePlanner(store, catalog, runner);
        _flows = new ModeFlows(_planner, runner);
        FollowUp = new FollowUpRunner(store, catalog, _planner, runner);
        Fixed = new FixedPromptRunner(_planner, catalog, runner);
        Listing = new ModeListing(store, catalog, sessions);
    }

    /// <summary>run_mode followUp.</summary>
    public FollowUpRunner FollowUp { get; }

    /// <summary>골든 세트의 고정 실행.</summary>
    public FixedPromptRunner Fixed { get; }

    /// <summary>list_modes · server_info.</summary>
    public ModeListing Listing { get; }

    /// <summary>지침 읽기 (테스트가 바꿔 끼운다).</summary>
    internal Func<OrchestrationOptions, GuidelinesLoader.Result> LoadGuidelines { set => _planner.LoadGuidelines = value; }

    /// <summary>호출 기록 파일 (골든 결과에 provenance를 붙일 때 같은 파일을 읽도록).</summary>
    public string LogPath => _runner.LogPath;

    /// <inheritdoc cref="AgentRunner.MarkRun"/>
    internal IDisposable MarkRun(string mode, string tool) => _runner.MarkRun(mode, tool);

    // 설정은 appsettings.json이 바뀌면 자동으로 다시 읽힌다 (AgentCatalog). 항상 최신 값을 쓰도록 매번 가져온다.
    private OrchestrationOptions Options => _catalog.Options;

    /// <param name="agentOverrides">
    /// 이번 실행에서만 에이전트를 바꾼다. "원래이름=새이름" 또는 "*=새이름"(모든 단계).
    /// modes.json은 그대로 두고, 같은 모드를 다른 모델로 한 번 돌려볼 때 쓴다.
    /// </param>
    /// <param name="reasoningOverrides">이번 실행에서만 추론 강도를 바꾼다. "에이전트=강도" 또는 "*=강도" (에이전트는 교체 뒤 이름).</param>
    /// <param name="context">서버가 디스크에서 읽어 프롬프트 맨 앞(input 앞)에 둘 코드 범위. Claude가 코드를 input에 다시 쓰지 않게 한다.</param>
    /// <param name="images">서버가 읽어 보낼 이미지 경로 (프로젝트 루트 기준, image_prep.py shrink 결과). 입력을 받는 단계에만 붙는다.</param>
    /// <param name="reason">지휘자가 이 모드를 부른 이유 (필수). 기록에만 남고 에이전트에게는 보내지 않는다.</param>
    /// <param name="ownReview">결과를 보기 전의 자체 검토 (RequireOwnReview 모드에서 필수). 기록에만 남는다.</param>
    /// <param name="kind">모드의 종류 (modes.json Kinds가 있는 모드만). null이면 모드에 적힌 역할 그대로.</param>
    /// <param name="second">둘째 검토자(modes.json Second 단계)도 함께 돌릴지.</param>
    public async Task<ModeRunResult> RunAsync(
        string modeName, string input, IReadOnlyList<string>? files, IReadOnlyList<string>? agentOverrides,
        IReadOnlyList<ContextRange>? context, IReadOnlyList<string>? images, string? reason, string? ownReview, CancellationToken ct,
        IReadOnlyList<string>? reasoningOverrides = null, string? rootDir = null, string? tool = null, string? fallbackNote = null,
        WorkRequest? work = null, string? kind = null, bool second = false)
    {
        // fallbackNote: 대체 에이전트로 다시 부른 실행이면 그 이유 (결과 끝에 붙고, 다시 대체하지 않는다).
        // rootDir: context · images 경로의 기준 (기본 = 현재 폴더). 골든 리플레이는 사례의 files/ 폴더를 준다.
        // tool: 호출 기록의 Tool (기본 run_mode). 골든은 GoldenCli.Tool로 남겨 대시보드 집계와 구분한다.
        var root = rootDir ?? Environment.CurrentDirectory;
        // ── 1. 실행 전 검증: 여기서 걸리면 토큰을 한 개도 쓰지 않는다 ──────────────
        var called = modeName; // 대체 실행은 부른 이름 · 인자 그대로 다시 부른다
        var (found, findError) = _planner.Find(modeName, kind, second);
        if (findError is not null) return ModeRunResult.Refused(findError);
        var (loaded, mode) = (found!.Loaded, found.Mode);
        modeName = found.Name;
        using var running = _runner.MarkRun(modeName, tool);

        // 작업 모드: 승인 파일을 다른 검사보다 먼저 소비한다 (뒤 검사에서 걸려도 파일이 남아 다음 요청을 막지 않게).
        WorkRun.Admission? admitted = null;
        if (mode.Work)
        {
            var (admission, admitError) = _workRun.Admit(modeName, work);
            if (admitError is not null) return ModeRunResult.Refused(admitError);
            if (agentOverrides is { Count: > 0 } || reasoningOverrides is { Count: > 0 })
                return ModeRunResult.Refused($"[모드 '{modeName}'] 작업 모드는 에이전트 · 추론 강도를 바꾸지 않습니다 — agents · reasoning 없이 다시 호출하세요.");
            admitted = admission;
        }

        if (mode.Steps.Count == 0)
            return ModeRunResult.Refused($"[모드 '{modeName}'] Steps가 비어 있습니다.");

        if (mode.Flow == ModeFlow.Debate && mode.Steps.Count is not (2 or 3))
            return ModeRunResult.Refused($"[모드 '{modeName}'] Debate는 Steps가 2개(토론자 둘) 또는 3개(+판정자)여야 합니다.");

        // 단계 연결(무엇을 기다리고 볼지)을 푼다. Id · From 설정이 틀리면 여기서 거절한다.
        var (nodes, graphError) = ModeGraph.Resolve(mode);
        if (graphError is not null) return ModeRunResult.Refused($"[모드 '{modeName}'] {graphError}");

        // 지휘자의 판단 근거: 기록에만 남긴다 (CallMeta → CallRecord). 프롬프트·시스템 프롬프트 조립에는 넘기지 않는다.
        if (CheckConductorNotes(modeName, mode, reason, ownReview) is { } notesError) return ModeRunResult.Refused(notesError);

        var maxChars = _planner.MaxInputChars(mode);
        if (maxChars > 0 && input.Length > maxChars)
            return ModeRunResult.Refused($"[입력이 너무 깁니다] {input.Length:N0}자 / 상한 {maxChars:N0}자. " +
                   "코드는 input 대신 context(경로·줄 범위)로 넘기고, 꼭 필요한 범위만 남겨 다시 호출하세요.");

        // 실행 계획을 첨부보다 먼저 만든다: 저장소 사본 단계는 첨부 본문을 보내지 않으므로 그 길이로 상한을 재지 않는다
        // (복사 총량은 ReviewWorkFolder가 막는다 — /self-review C9 · sub_self C8).
        var (prepared, planError) = _planner.Build(loaded, modeName, mode, agentOverrides, reasoningOverrides: reasoningOverrides);
        if (planError is not null) return ModeRunResult.Refused(planError);
        var (swap, plan) = (prepared!.Swap, prepared.Steps);

        // 작업 모드 (work_main): 사본 · 빈 폴더 · 한도 소진 대체 경로를 타지 않고 WorkRun으로 넘긴다.
        if (WorkPlanError(modeName, mode, plan, work) is { } workError) return ModeRunResult.Refused(workError);
        if (mode.Work)
            return await RunWorkModeAsync(modeName, prepared, admitted!, work, input, files, context, images, reason, ownReview, root, maxChars, tool, ct);

        // 단계마다 자료를 받는 길 (StepKind). 작업 폴더 제공사(codex-cli)와 다른 제공사는 한 모드에 섞을 수 있다 —
        // 단계마다 프롬프트 입력 · 호출 정보를 따로 만든다.
        // 제공사 Type은 AgentCatalog처럼 대소문자를 무시한다 (/self-review C4 · sub_self C6).
        var cliPlan = plan.Where(p => StepRouting.UsesWorkFolder(p.Agent.ProviderOptions?.Type)).ToList();
        var hasContext = context is { Count: > 0 };
        if (mode.RequireContext && !hasContext)
            return ModeRunResult.Refused($"[모드 '{modeName}'] 이 모드는 context가 필요합니다 — 검토할 파일(변경이면 diff 파일 먼저)과 판단용 파일을 넘기세요.");
        var seesInput = plan.Select((_, i) => mode.Flow == ModeFlow.Debate || nodes![i].SeesInput).ToList();
        var kinds = plan.Select((p, i) => StepRouting.KindOf(p, seesInput[i], hasContext)).ToList();
        // 빈 폴더 Codex는 자료 도구를 붙여 셸을 끈 실행만 — 자료 도구가 꺼져 있으면 셸이 켜진 채 돈다.
        if (plan.Where((_, i) => kinds[i] == StepKind.CodexEmpty).FirstOrDefault(p => p.Agent.ProviderOptions?.CodexEvidenceTools != true) is { } noTools)
            return ModeRunResult.Refused($"[모드 '{modeName}'] {noTools.Def.Role}@{noTools.Agent.Name}: context 없는 · 첨부 본문 방식 codex-cli 단계는 제공사 CodexEvidenceTools=true가 필요합니다 (셸을 끈 실행만 허용).");
        // 첨부 본문을 프롬프트로 받는 단계(agy · 빈 폴더 Codex)가 있을 때만 그 길이로 상한을 잰다 — 작업 폴더 단계만이면 복사 총량은 ReviewWorkFolder가 막는다 (/self-review C9 · sub_self C8).
        var bodySteps = kinds.Where((k, i) => seesInput[i] && k is StepKind.Api or StepKind.CodexEmpty).Any();

        var (attached, contextError) = ContextLoader.Load(context, Options.Context, root, bodySteps ? maxChars : 0, ct);
        if (contextError is not null) return ModeRunResult.Refused($"[첨부 코드 오류] {contextError}");

        // 상한은 에이전트가 실제로 받는 양(input + 첨부) 기준이다.
        if (bodySteps && maxChars > 0 && input.Length + attached!.Text.Length > maxChars)
            return ModeRunResult.Refused($"[입력이 너무 깁니다] input {input.Length:N0}자 + 첨부 코드 {attached!.Text.Length:N0}자 / 상한 {maxChars:N0}자. " +
                   "context 범위를 줄여 다시 호출하세요.");

        var (loadedImages, imageError) = ImageLoader.Load(images, Options.Images, Options.Context, root, ct);
        if (imageError is not null) return ModeRunResult.Refused($"[첨부 이미지 오류] {imageError}");

        // 결과 머리말의 첨부 여유 (작업 폴더 단계는 첨부 본문을 보내지 않아 이 상한과 무관 — 본문 단계가 있을 때만)
        var headroom = bodySteps ? ResultFormatter.AttachmentHeadroom(attached!.Text.Length, input.Length, maxChars) : null;

        // 이미지는 요청을 받는 단계에만 붙는다 (ModePrompt.ForStep). Graph에서는 요청을 보지 않는 단계의 에이전트에 Vision을 요구하지 않는다.
        var imageSteps = mode.Flow == ModeFlow.Graph ? plan.Where((_, i) => nodes![i].SeesInput) : plan;
        if (loadedImages!.Count > 0 && imageSteps.Where(p => !p.Agent.Options.Vision).Select(p => p.Agent.Name).Distinct().ToList() is { Count: > 0 } blind)
            return ModeRunResult.Refused($"[모드 '{modeName}'] 이미지를 받지 않는 에이전트(Vision=false): {string.Join(", ", blind)}. images 없이 호출하거나 agents로 바꾸세요.");

        // 작업 폴더 단계: context 파일을 통째로 작업 폴더에 복사하고, 프롬프트의 첨부 본문 대신 "주목할 범위"만 넣는다
        // (저장소 추적 파일 사본 + diff 본문).
        // 빈 폴더 Codex 단계는 agy 단계처럼 첨부 본문을 프롬프트로 받고, 따로 만든 빈 폴더에서 돈다.
        if (cliPlan.Count > 0)
        {
            // 크레딧 · 한도 소진 대체 규칙: 직전 판정 가능한 기록이 가까운 Quota면 부르지 않는다 (작업 폴더 제공사만).
            // 단계에 대체 에이전트가 있으면 그 에이전트로 실행하고, 없으면 지휘자가 대신한다 (self-review.md).
            if (CliQuota.Recent(cliPlan.Select(p => p.Agent.Provider).Distinct(), _runner.LogPath, CliQuota.Hold, DateTimeOffset.Now) is { } quotaAt)
            {
                if (fallbackNote is null && FallbackOverrides(plan, agentOverrides) is { } fallback)
                    return await RunFallbackAsync(fallback, reasoningOverrides,
                        $"({CodexCliProvider.TypeName} 한도 소진 기록 {quotaAt.ToLocalTime():MM-dd HH:mm} — {CliQuota.Hold.TotalHours:0}시간 동안은 부르지 않고 대체 에이전트로 실행)");
                return new ModeRunResult(CliQuota.Refusal(quotaAt), ModeFailure.Quota, null);
            }
        }

        // 부를 수 없는 제공사(agy를 켜지 않은 방 등)는 어느 단계도 시작하기 전에 거절한다 — 뒤 단계에서 실패하면 앞 단계에 쓴 한도를 버린다.
        foreach (var step in plan.DistinctBy(p => p.Agent.Provider, StringComparer.OrdinalIgnoreCase))
            if (await _catalog.WhyNotNowAsync(step.Agent, ct) is { } notNow)
                return ModeRunResult.Refused($"[모드 '{modeName}'] {step.Def.Role}@{step.Agent.Name}을(를) 지금 쓸 수 없어 어느 단계도 시작하지 않았습니다.\n{notNow}");

        // 첨부 자료는 input과 따로 들고 다니다가 프롬프트 맨 앞에 둔다 (같은 자료로 다시 물을 때 앞부분이 같아야 캐시에 걸린다).
        var bodyInput = new PromptInput(input, attached!.Text, loadedImages!);
        var meta = new CallMeta(files, attached.Sources)
        {
            ContextRoots = MergeRoots(attached.Roots, loadedImages!),
            Reason = reason,
            OwnReview = string.IsNullOrWhiteSpace(ownReview) ? null : ownReview,
        };

        string? workFolder = null, emptyFolder = null;
        var folderNotes = new List<string>();
        string? note = null;
        List<StepResult> results;
        string runId;
        try
        {
            var focusInput = bodyInput;
            var folderMeta = meta;
            if (kinds.Contains(StepKind.CodexRepo))
            {
                // 저장소 사본(git · 복사)은 동기 작업이라 스레드 풀 밖으로 (/cross-review 90978dee2f C2).
                var made = await Task.Run(() => ReviewWorkFolder.Prepare(ReviewWorkFolder.BaseFor(_runner.LogPath), context, Options.Context, root, ct, folderNotes.Add), ct);
                if (made.Error is not null) return ModeRunResult.Refused($"[첨부 코드 오류] {made.Error}");
                workFolder = made.Folder;
                // diff 본문이 프롬프트에 들어간다 — 그 길이로 입력 상한을 다시 잰다.
                if (maxChars > 0 && input.Length + made.Focus!.Length > maxChars)
                    return ModeRunResult.Refused($"[입력이 너무 깁니다] input {input.Length:N0}자 + 작업 폴더 안내 · diff {made.Focus.Length:N0}자 / 상한 {maxChars:N0}자. diff를 나눠 다시 호출하세요.");
                focusInput = bodyInput with { Context = made.Focus! };
                // 원본 자료 모드는 저장소 사본이 만들어졌을 때만 (git 목록이 있어야 범위를 정한다) — 아니면 사본 모드로 고른 파일만 (/cross-review 9d03bc8d2b).
                folderMeta = meta with { WorkFolder = workFolder, EvidenceSource = made.RepoCopied ? StepRouting.EvidenceSourceFor(Options.Context, root, context!) : null };
            }
            var emptyMeta = meta;
            if (kinds.Contains(StepKind.CodexEmpty))
            {
                var (folder, emptyError) = ReviewWorkFolder.CreateEmpty(ReviewWorkFolder.BaseFor(_runner.LogPath));
                if (emptyError is not null) return ModeRunResult.Refused($"[첨부 코드 오류] {emptyError}");
                emptyFolder = folder;
                emptyMeta = meta with { WorkFolder = emptyFolder, EmptyWorkFolder = true };
            }

            // 세션별 실행 횟수 (대시보드 '세션' 화면 표시용, 한도 없음): 검증을 다 통과한 실행만 센다. 대체로 다시 부른 실행은 한 번으로 (90978dee2f C5).
            if (fallbackNote is null) _sessions.Count(modeName);

            // ── 2. 실행 ──────────────────────────────────────────────────────────
            runId = Guid.NewGuid().ToString("N")[..10];
            var provenance = _planner.Provenance(prepared);
            List<StepMaterial> materials = [.. kinds.Select(k => k switch
            {
                StepKind.CodexRepo => new StepMaterial(focusInput, folderMeta with { Provenance = provenance }),
                StepKind.CodexEmpty => new StepMaterial(bodyInput, emptyMeta with { Provenance = provenance }),
                _ => new StepMaterial(bodyInput, meta with { Provenance = provenance }),
            })];

            if (mode.Flow == ModeFlow.Debate)
                (results, note) = await _flows.RunDebateAsync(runId, modeName, mode, plan, materials, ct);
            else
            {
                (results, var skipped) = await _flows.RunGraphAsync(runId, modeName, plan, nodes!, materials, ct, tool);
                if (skipped.Count > 0)
                    note = mode.Flow == ModeFlow.Graph
                        // 실패와 건너뜀을 나눠 적는다 — 다른 갈래의 실패가 건너뛴 단계의 원인처럼 읽히지 않게.
                        ? $"(실패: 단계 {string.Join(", ", results.Where(r => !r.Success).Select(r => r.Step))} · 실행하지 않음: 단계 {string.Join(", ", skipped)})"
                        : $"(단계 {results.Count}에서 실패해 이후 {skipped.Count}단계는 실행하지 않음)";
            }
        }
        finally
        {
            ReviewWorkFolder.TryDelete(workFolder);
            ReviewWorkFolder.TryDelete(emptyFolder);
        }

        // 한도 소진으로 실패한 단계에 대체 에이전트가 있으면 같은 입력으로 한 번 다시 (실패한 호출은 기록에 남는다).
        if (fallbackNote is null && mode.Flow != ModeFlow.Debate
            && results.FirstOrDefault(r => r.IsQuota && plan[r.Step - 1].Def.FallbackAgent is not null) is { } quotaFailed
            && FallbackOverrides(plan, agentOverrides) is { } retry)
            return await RunFallbackAsync(retry, reasoningOverrides,
                $"(runId {runId}: {plan[quotaFailed.Step - 1].Agent.ProviderOptions?.Type} 한도 소진으로 실패 → 대체 에이전트로 다시 실행)");

        // ── 3. 반환: Last면 끝 단계만 (Claude 쪽 토큰 절약) ─────────────────────
        // 맨 위 runId와 단계 제목의 토큰·시간은 항상 붙인다 (save_result에 넘길 값, 서버 로그를 뒤지지 않도록).
        // Last에서 보이는 것 = 끝 단계(다른 단계가 기다리지 않는 단계) 중 실행된 것 + 실패한 단계.
        // 순차는 마지막 단계(실패면 그 단계) 하나, 동시는 전부가 된다. Debate는 턴 목록의 마지막 하나 (ResultFormatter 기본).
        var returnAll = mode.Return == ModeReturn.All;
        IReadOnlySet<int>? shownSteps = null;
        if (!returnAll && mode.Flow != ModeFlow.Debate)
        {
            var terminals = ModeGraph.Terminals(nodes!);
            shownSteps = results.Where(r => !r.Success || terminals.Contains(r.Step)).Select(r => r.Step).ToHashSet();
        }

        if (swap.Count > 0)
        {
            var swapNote = "(에이전트 교체: " + string.Join(", ", swap.Select(kv => $"{kv.Key}→{kv.Value}")) + ")";
            note = note is null ? swapNote : $"{note}\n{swapNote}";
        }
        if (prepared.ReasoningNote is { } reasoningNote)
            note = note is null ? reasoningNote : $"{note}\n{reasoningNote}";
        if (fallbackNote is not null)
            note = note is null ? fallbackNote : $"{fallbackNote}\n{note}";
        if (folderNotes.Count > 0)
        {
            var folderNote = string.Join("\n", folderNotes);
            note = note is null ? folderNote : $"{folderNote}\n{note}";
        }
        // 보충 재질문을 못 하는 것은 agy-cli 단계다 (codex-cli는 앞 기록을 한 user 글로 합쳐 다시 묻는다).
        if (mode.Flow != ModeFlow.Debate
            && results.Where(r => r.Structured?.Requests is { Count: > 0 }).Select(r => StepRouting.NoFollowUpHint(plan[r.Step - 1].Agent.ProviderOptions?.Type))
                .OfType<string>().Distinct().ToList() is { Count: > 0 } hints)
        {
            var noFollowUp = string.Join("\n", hints.Select(h => $"(followUp 불가: {h})"));
            note = note is null ? noFollowUp : $"{noFollowUp}\n{note}";
        }

        // 겹침 후보: 서로 다른 단계가 같은 위치를 지적했으면 끝에 한 줄씩 (판단은 지휘자).
        if (FindingOverlap.Lines(results.SelectMany(r => r.Structured?.Findings ?? [])) is { Count: > 0 } overlaps)
            note = note is null ? string.Join("\n", overlaps) : $"{string.Join("\n", overlaps)}\n{note}";
        if (found.MergedNote is { } mergedNote)
            note = note is null ? mergedNote : $"{note}\n{mergedNote}";

        return new ModeRunResult(ResultFormatter.Format(runId, results, returnAll, note, headroom, shownSteps), ModeRunResult.FailureOf(results), runId);

        // 대체 에이전트로 같은 입력을 다시 부른다. 추론 강도 덮어쓰기는 교체 뒤 이름으로 옮기고 (b476ab3099 1-F1 · 90978dee2f C1),
        // 대체 실행이 실행 전 검증에서 걸리면 왜 대체했는지를 앞에 붙인다 — 지휘자가 요청하지 않은 교체 · 상한 오류만 보지 않게.
        async Task<ModeRunResult> RunFallbackAsync(List<string> swaps, IReadOnlyList<string>? efforts, string why)
        {
            var map = swaps.Select(s => s.Split('=', 2)).ToDictionary(p => p[0], p => p[1], StringComparer.Ordinal);
            var moved = efforts?.Select(e => e.Split('=', 2) is [var agent, var level] && map.TryGetValue(agent.Trim(), out var to) ? $"{to}={level}" : e).ToList();
            var result = await RunAsync(called, input, files, swaps, context, images, reason, ownReview, ct, moved, rootDir, tool, why, kind: kind, second: second);
            return result.RunId is null ? result with { Text = $"{why}\n{result.Text}" } : result;
        }
    }

    /// <summary>
    /// 작업 모드 검사: 모드 Work ↔ 모든 단계 에이전트 Work (1:1, 교체 반영 뒤), 작업 모드는 단계 하나 · 순차 · FallbackAgent 없음 · codex-cli,
    /// work 인자는 작업 모드에서만. 걸리면 '['로 시작하는 문구.
    /// </summary>
    private static string? WorkPlanError(string modeName, ModeDefinition mode, List<PlannedStep> plan, WorkRequest? work)
    {
        if (plan.Any(p => p.Agent.Options.Work != mode.Work))
            return $"[모드 '{modeName}'] 작업 모드에는 Work 에이전트만, Work 에이전트는 작업 모드에서만 쓸 수 있습니다.";
        if (work is not null && !mode.Work)
            return $"[모드 '{modeName}'] work 인자는 작업 모드(work_main)에서만 씁니다.";
        if (mode.Work && (mode.Steps.Count != 1 || mode.Flow != ModeFlow.Sequential || mode.Steps[0].FallbackAgent is not null
            || !string.Equals(plan[0].Agent.ProviderOptions?.Type, CodexCliProvider.TypeName, StringComparison.OrdinalIgnoreCase)))
            return $"[모드 설정 오류] '{modeName}': 작업 모드는 단계 하나 · Sequential · FallbackAgent 없음 · codex-cli 에이전트여야 합니다.";
        return null;
    }

    /// <summary>
    /// work_main: context는 사본 없이 첨부 본문으로 (기준 폴더 = root, 지금처럼 방 루트), images는 Codex 경로 그대로.
    /// 실행 순서 · 마무리 · 결과 글은 <see cref="WorkRun"/>이 하고, 여기서는 Codex 한 단계 호출(CallMeta.Work)만 만들어 넘긴다.
    /// </summary>
    private async Task<ModeRunResult> RunWorkModeAsync(string modeName, PreparedPlan prepared, WorkRun.Admission admitted, WorkRequest? work, string input, IReadOnlyList<string>? files,
        IReadOnlyList<ContextRange>? context, IReadOnlyList<string>? images, string? reason, string? ownReview, string root, int maxChars, string? tool,
        CancellationToken ct)
    {
        var step = prepared.Steps[0];
        var (attached, contextError) = ContextLoader.Load(context, Options.Context, root, maxChars, ct);
        if (contextError is not null) return ModeRunResult.Refused($"[첨부 코드 오류] {contextError}");
        if (maxChars > 0 && input.Length + attached!.Text.Length > maxChars)
            return ModeRunResult.Refused($"[입력이 너무 깁니다] input {input.Length:N0}자 + 첨부 코드 {attached.Text.Length:N0}자 / 상한 {maxChars:N0}자. " +
                   "context 범위를 줄여 다시 호출하세요.");
        var (loadedImages, imageError) = ImageLoader.Load(images, Options.Images, Options.Context, root, ct);
        if (imageError is not null) return ModeRunResult.Refused($"[첨부 이미지 오류] {imageError}");
        if (loadedImages!.Count > 0 && !step.Agent.Options.Vision)
            return ModeRunResult.Refused($"[모드 '{modeName}'] 이미지를 받지 않는 에이전트(Vision=false): {step.Agent.Name}. images 없이 호출하세요.");

        var prompt = ModePrompt.ForStep(new PromptInput(input, attached!.Text, loadedImages), [], includeInput: true);
        var meta = new CallMeta(files, attached.Sources)
        {
            ContextRoots = MergeRoots(attached.Roots, loadedImages),
            Reason = reason,
            OwnReview = string.IsNullOrWhiteSpace(ownReview) ? null : ownReview,
            Provenance = _planner.Provenance(prepared),
        };
        string? startedRun = null;
        StepResult? done = null;
        var text = await _workRun.ExecuteAsync(admitted, work, async (runId, spec, stepCt) =>
        {
            _sessions.Count(modeName); // 실행 전 검사 · before를 다 통과한 실행만 센다
            startedRun = runId;
            return done = await _runner.RunStepAsync(_planner.NewCall(runId, modeName, 1, step, step.Instructions, prompt, meta with { Work = spec }) with { Tool = tool }, stepCt);
        }, ct);
        return startedRun is null ? ModeRunResult.Refused(text)
            : new ModeRunResult(text, done is null ? ModeFailure.StepFailed : ModeRunResult.FailureOf([done]), startedRun);
    }

    /// <summary>
    /// 대체 에이전트로 바꾸는 이번 실행의 덮어쓰기 ("원래=대체"). 지휘자가 agents로 바꾼 실행이거나 대체가 있는 단계가 없으면 null.
    /// </summary>
    private static List<string>? FallbackOverrides(List<PlannedStep> plan, IReadOnlyList<string>? agentOverrides)
    {
        if (agentOverrides is { Count: > 0 }) return null;
        var swaps = plan.Where(p => !string.IsNullOrWhiteSpace(p.Def.FallbackAgent))
            .Select(p => $"{p.Def.Agent}={p.Def.FallbackAgent}").Distinct(StringComparer.Ordinal).ToList();
        return swaps.Count == 0 ? null : swaps;
    }

    /// <summary>reason · ownReview 검사. 문제가 있으면 '['로 시작하는 문구.</summary>
    private string? CheckConductorNotes(string modeName, ModeDefinition mode, string? reason, string? ownReview)
    {
        var records = Options.Records;
        if (string.IsNullOrWhiteSpace(reason))
            return "[reason 필요] 이 모드를 부른 이유를 reason에 한 줄로 넣어 다시 호출하세요. 기록용이며 에이전트에게 가지 않습니다.";
        if (records.MaxReasonChars > 0 && reason.Length > records.MaxReasonChars)
            return $"[reason이 너무 깁니다] {reason.Length:N0}자 / 상한 {records.MaxReasonChars:N0}자. 한 줄로 줄여 다시 호출하세요.";

        if (mode.RequireOwnReview && string.IsNullOrWhiteSpace(ownReview))
            return $"[ownReview 필요] '{modeName}'은(는) 결과를 보기 전에 완성한 자체 검토가 필수입니다. ownReview에 원문을 넣어 다시 호출하세요. " +
                   "기록용이며 에이전트에게 가지 않습니다.";
        if (ownReview is not null && records.MaxOwnReviewChars > 0 && ownReview.Length > records.MaxOwnReviewChars)
            return $"[ownReview가 너무 깁니다] {ownReview.Length:N0}자 / 상한 {records.MaxOwnReviewChars:N0}자. 잘라서 남기지 않으니 줄여서 다시 호출하세요.";

        return null;
    }

    /// <summary>context와 images가 읽은 추가 루트를 합친다. 둘 다 안 썼으면 null (기록에서 필드 생략).</summary>
    private static IReadOnlyDictionary<string, string>? MergeRoots(IReadOnlyDictionary<string, string>? contextRoots, IReadOnlyList<AttachedImage> images)
    {
        if (images.All(i => i.Root is null)) return contextRoots;
        var merged = contextRoots is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(contextRoots, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, path) in images.Where(i => i.Root is not null).Select(i => i.Root!.Value)) merged[name] = path;
        return merged;
    }

    /// <summary>
    /// Debug.DumpToolResults가 켜져 있으면 도구가 반환하는 문자열을 그대로 파일로 남긴다 (UTF-8, BOM 없음, 변환 없음).
    /// 덤프 실패는 결과 전달을 막지 않는다.
    /// </summary>
    public string? DumpToolResult(string tool, string mode, string result)
    {
        try
        {
            if (!Options.Debug.DumpToolResults) return null;
            var dir = Path.Combine(Path.GetDirectoryName(CallLog.DefaultPath)!, "dumps");
            Directory.CreateDirectory(dir);
            var safeMode = string.Concat(mode.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_'));
            var path = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}_{tool}_{safeMode}.txt");
            File.WriteAllBytes(path, new UTF8Encoding(false).GetBytes(result));
            return path;
        }
        catch (Exception)
        {
            return null; // 조사용 부가 기능: 실패해도 무시
        }
    }

    /// <summary>save_result: 기록의 응답 원문을 파일로. 쓰기 금지 = context 전송 금지 목록(비밀) + 쓰기 전용 금지 목록(실행·설정 파일).</summary>
    public string SaveResult(string runId, int step, string path, int? codeBlock, bool overwrite) =>
        ResultSaver.Save(runId, step, path, codeBlock, overwrite, Options.Context.AllDenyPatterns, writeDenyPatterns: Options.Context.AllWriteDenyPatterns);

    /// <summary>record_verdicts: 지적마다 판정을 호출 기록 옆 verdicts.jsonl에. reason 상한은 run_mode reason과 같다.</summary>
    public string RecordVerdicts(string runId, IReadOnlyList<VerdictItem>? items) =>
        VerdictRecorder.Record(runId, items, Options.Records.MaxReasonChars, _runner.LogPath);

    /// <summary>/self-review: self-reviewer 실행 기록을 만들고 판정을 남긴다 (record_verdicts에 runId 대신 selfReview).</summary>
    public Task<string> RecordSelfReviewAsync(SelfReviewInfo? info, IReadOnlyList<VerdictItem>? items) =>
        VerdictRecorder.RecordSelfReviewAsync(info, items, Options.Records.MaxReasonChars, _runner.LogPath, Options.Records.MaxOwnReviewChars);
}
