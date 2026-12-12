using System.ComponentModel;
using HB.Orchestration.Agents.Providers;
using HB.Orchestration.Agents.Work;
using System.Text;
using HB.Orchestration.Shared;
using Microsoft.Extensions.AI;

namespace HB.Orchestration.Agents;

/// <summary>run_mode followUp: 앞 실행의 자료 요청에 보충 자료를 붙여 같은 에이전트에게 1회 다시 묻는다. MCP 스키마에 그대로 나간다.</summary>
public sealed record FollowUpRequest(
    [property: Description("보충할 실행의 runId")] string RunId,
    [property: Description("자료 요청을 낸 단계 번호 (결과의 '### N.')")] int Step,
    [property: Description("보충하는 요청 ID들 (예: 1-N1). 보내지 않은 요청은 결과에 표시된다")] string[] Requests);

/// <summary>
/// modes.json의 모드를 실행한다.
/// MAF 내장 순차 워크플로는 대화 전체를 다음 에이전트에 넘기므로, 토큰을 아끼려고
/// 단계마다 무엇을 넘길지(Sees)를 직접 제어하는 얇은 실행기를 둔다. 각 단계 자체는 MAF 에이전트다.
/// </summary>
public sealed class ModeRunner(ModeStore store, AgentCatalog catalog, AgentRunner runner, SessionTracker sessions, WorkRun workRun)
{
    // 설정은 appsettings.json이 바뀌면 자동으로 다시 읽힌다 (AgentCatalog). 항상 최신 값을 쓰도록 매번 가져온다.
    private OrchestrationOptions Options => catalog.Options;

    /// <param name="agentOverrides">
    /// 이번 실행에서만 에이전트를 바꾼다. "원래이름=새이름" 또는 "*=새이름"(모든 단계).
    /// modes.json은 그대로 두고, 같은 모드를 다른 모델로 한 번 돌려볼 때 쓴다.
    /// </param>
    /// <param name="reasoningOverrides">이번 실행에서만 추론 강도를 바꾼다. "에이전트=강도" 또는 "*=강도" (에이전트는 교체 뒤 이름).</param>
    /// <param name="context">서버가 디스크에서 읽어 프롬프트 맨 앞(input 앞)에 둘 코드 범위. Claude가 코드를 input에 다시 쓰지 않게 한다.</param>
    /// <param name="images">서버가 읽어 보낼 이미지 경로 (프로젝트 루트 기준, image_prep.py shrink 결과). 입력을 받는 단계에만 붙는다.</param>
    /// <param name="reason">지휘자가 이 모드를 부른 이유 (필수). 기록에만 남고 에이전트에게는 보내지 않는다.</param>
    /// <param name="ownReview">결과를 보기 전의 자체 검토 (RequireOwnReview 모드에서 필수). 기록에만 남는다.</param>
    public async Task<string> RunAsync(
        string modeName, string input, IReadOnlyList<string>? files, IReadOnlyList<string>? agentOverrides,
        IReadOnlyList<ContextRange>? context, IReadOnlyList<string>? images, string? reason, string? ownReview, CancellationToken ct,
        IReadOnlyList<string>? reasoningOverrides = null, string? rootDir = null, string? tool = null, string? fallbackNote = null,
        WorkRequest? work = null)
    {
        // fallbackNote: 대체 에이전트로 다시 부른 실행이면 그 이유 (결과 끝에 붙고, 다시 대체하지 않는다).
        // rootDir: context · images 경로의 기준 (기본 = 현재 폴더). 골든 리플레이는 사례의 files/ 폴더를 준다.
        // tool: 호출 기록의 Tool (기본 run_mode). 골든은 GoldenCli.Tool로 남겨 대시보드 집계와 구분한다.
        var root = rootDir ?? Environment.CurrentDirectory;
        // ── 1. 실행 전 검증: 여기서 걸리면 토큰을 한 개도 쓰지 않는다 ──────────────
        ModeStore.Loaded loaded;
        try { loaded = store.Load(); }
        catch (ModeConfigException ex) { return $"[모드 설정 오류] {ex.Message}"; }

        if (!loaded.File.Modes.TryGetValue(modeName, out var mode))
            return UnknownMode(modeName, loaded);

        // 작업 모드: 승인 파일을 다른 검사보다 먼저 소비한다 (뒤 검사에서 걸려도 파일이 남아 다음 요청을 막지 않게).
        WorkRun.Admission? admitted = null;
        if (mode.Work)
        {
            var (admission, admitError) = workRun.Admit(modeName, work);
            if (admitError is not null) return admitError;
            if (agentOverrides is { Count: > 0 } || reasoningOverrides is { Count: > 0 })
                return $"[모드 '{modeName}'] 작업 모드는 에이전트 · 추론 강도를 바꾸지 않습니다 — agents · reasoning 없이 다시 호출하세요.";
            admitted = admission;
        }

        if (mode.Steps.Count == 0)
            return $"[모드 '{modeName}'] Steps가 비어 있습니다.";

        if (mode.Flow == ModeFlow.Debate && mode.Steps.Count is not (2 or 3))
            return $"[모드 '{modeName}'] Debate는 Steps가 2개(토론자 둘) 또는 3개(+판정자)여야 합니다.";

        // 단계 연결(무엇을 기다리고 볼지)을 푼다. Id · From 설정이 틀리면 여기서 거절한다.
        var (nodes, graphError) = ModeGraph.Resolve(mode);
        if (graphError is not null) return $"[모드 '{modeName}'] {graphError}";

        // 지휘자의 판단 근거: 기록에만 남긴다 (CallMeta → CallRecord). 프롬프트·시스템 프롬프트 조립에는 넘기지 않는다.
        if (CheckConductorNotes(modeName, mode, reason, ownReview) is { } notesError) return notesError;

        var maxChars = mode.MaxInputChars ?? Options.Budget.MaxInputChars;
        if (maxChars > 0 && input.Length > maxChars)
            return $"[입력이 너무 깁니다] {input.Length:N0}자 / 상한 {maxChars:N0}자. " +
                   "코드는 input 대신 context(경로·줄 범위)로 넘기고, 꼭 필요한 범위만 남겨 다시 호출하세요.";

        // 실행 계획을 첨부보다 먼저 만든다: claude-cli 단계는 첨부 본문을 보내지 않으므로 그 길이로 상한을 재지 않는다
        // (복사 총량은 ReviewWorkFolder가 막는다 — /self-review C9 · sub_self C8).
        var (prepared, planError) = BuildPlan(loaded, modeName, mode, agentOverrides, reasoningOverrides: reasoningOverrides);
        if (planError is not null) return planError;
        var (swap, plan) = (prepared!.Swap, prepared.Steps);

        // 작업 모드 (work_main): 사본 · 빈 폴더 · 한도 소진 대체 경로를 타지 않고 WorkRun으로 넘긴다.
        if (WorkPlanError(modeName, mode, plan, work) is { } workError) return workError;
        if (mode.Work)
            return await RunWorkModeAsync(modeName, prepared, admitted!, work, input, files, context, images, reason, ownReview, root, maxChars, tool, ct);

        // 단계마다 자료를 받는 길 (StepKind). 작업 폴더 제공사(claude-cli · codex-cli)와 API 제공사는 한 모드에 섞을 수 있다 —
        // 단계마다 프롬프트 입력 · 호출 정보를 따로 만든다. 작업 폴더 제공사끼리는 폴더 모양이 달라 섞지 않는다.
        // 제공사 Type은 AgentCatalog처럼 대소문자를 무시한다 (/self-review C4 · sub_self C6).
        var cliPlan = plan.Where(p => UsesWorkFolder(p.Agent.ProviderOptions?.Type)).ToList();
        var cliType = cliPlan.FirstOrDefault()?.Agent.ProviderOptions?.Type;
        if (cliPlan.Any(p => !string.Equals(p.Agent.ProviderOptions?.Type, cliType, StringComparison.OrdinalIgnoreCase)))
            return $"[모드 '{modeName}'] claude-cli 에이전트와 codex-cli 에이전트를 한 모드에 섞을 수 없습니다.";
        var hasContext = context is { Count: > 0 };
        if (mode.RequireContext && !hasContext)
            return $"[모드 '{modeName}'] 이 모드는 context가 필요합니다 — 검토할 파일(변경이면 diff 파일 먼저)과 판단용 파일을 넘기세요.";
        var seesInput = plan.Select((_, i) => mode.Flow == ModeFlow.Debate || nodes![i].SeesInput).ToList();
        var kinds = plan.Select((p, i) => KindOf(p, seesInput[i], hasContext)).ToList();
        // 빈 폴더 Codex는 자료 도구를 붙여 셸을 끈 실행만 — 자료 도구가 꺼져 있으면 셸이 켜진 채 돈다.
        if (plan.Where((_, i) => kinds[i] == StepKind.CodexEmpty).FirstOrDefault(p => p.Agent.ProviderOptions?.CodexEvidenceTools != true) is { } noTools)
            return $"[모드 '{modeName}'] {noTools.Def.Role}@{noTools.Agent.Name}: context 없는 · 첨부 본문 방식 codex-cli 단계는 제공사 CodexEvidenceTools=true가 필요합니다 (셸을 끈 실행만 허용).";
        // 첨부 본문을 프롬프트로 받는 단계(API · 빈 폴더 Codex)가 있을 때만 그 길이로 상한을 잰다 — 작업 폴더 단계만이면 복사 총량은 ReviewWorkFolder가 막는다 (/self-review C9 · sub_self C8).
        var bodySteps = kinds.Where((k, i) => seesInput[i] && k is StepKind.Api or StepKind.CodexEmpty).Any();

        var (attached, contextError) = ContextLoader.Load(context, Options.Context, root, bodySteps ? maxChars : 0, ct);
        if (contextError is not null) return $"[첨부 코드 오류] {contextError}";

        // 상한은 에이전트가 실제로 받는 양(input + 첨부) 기준이다.
        if (bodySteps && maxChars > 0 && input.Length + attached!.Text.Length > maxChars)
            return $"[입력이 너무 깁니다] input {input.Length:N0}자 + 첨부 코드 {attached!.Text.Length:N0}자 / 상한 {maxChars:N0}자. " +
                   "context 범위를 줄여 다시 호출하세요.";

        var (loadedImages, imageError) = ImageLoader.Load(images, Options.Images, Options.Context, root, ct);
        if (imageError is not null) return $"[첨부 이미지 오류] {imageError}";

        // 결과 머리말의 첨부 여유 (작업 폴더 단계는 첨부 본문을 보내지 않아 이 상한과 무관 — 본문 단계가 있을 때만)
        var headroom = bodySteps ? ResultFormatter.AttachmentHeadroom(attached!.Text.Length, input.Length, maxChars) : null;

        // 이미지는 요청을 받는 단계에만 붙는다 (BuildPrompt). Graph에서는 요청을 보지 않는 단계의 에이전트에 Vision을 요구하지 않는다.
        var imageSteps = mode.Flow == ModeFlow.Graph ? plan.Where((_, i) => nodes![i].SeesInput) : plan;
        if (loadedImages!.Count > 0 && imageSteps.Where(p => !p.Agent.Options.Vision).Select(p => p.Agent.Name).Distinct().ToList() is { Count: > 0 } blind)
            return $"[모드 '{modeName}'] 이미지를 받지 않는 에이전트(Vision=false): {string.Join(", ", blind)}. images 없이 호출하거나 agents로 바꾸세요.";

        // 작업 폴더 단계: context 파일을 통째로 작업 폴더에 복사하고, 프롬프트의 첨부 본문 대신 "주목할 범위"만 넣는다
        // (codex-cli는 저장소 추적 파일 사본 + diff 본문, RepoCopy 모드의 claude-cli는 저장소 추적 파일 사본).
        // 빈 폴더 Codex 단계는 API 단계처럼 첨부 본문을 프롬프트로 받고, 따로 만든 빈 폴더에서 돈다.
        if (cliType is not null)
        {
            if (loadedImages.Count > 0 && string.Equals(cliType, ClaudeCliProvider.TypeName, StringComparison.OrdinalIgnoreCase))
                return $"[모드 '{modeName}'] {cliType} 단계는 images를 받지 않습니다.";
            // 크레딧 · 한도 소진 대체 규칙: 직전 판정 가능한 기록이 가까운 Quota면 부르지 않는다 (작업 폴더 제공사만 — API 제공사는 매 호출의 결과로 본다).
            // 단계에 대체 에이전트가 있으면 그 에이전트로 실행하고, 없으면 지휘자가 대신한다 (self-review.md).
            if (RecentQuota(cliPlan.Select(p => p.Agent.Provider).Distinct(), runner.LogPath, ClaudeCliQuotaHold, DateTimeOffset.Now) is { } quotaAt)
            {
                if (fallbackNote is null && FallbackOverrides(plan, agentOverrides) is { } fallback)
                    return await RunFallbackAsync(fallback, reasoningOverrides,
                        $"({cliType} 한도 소진 기록 {quotaAt.ToLocalTime():MM-dd HH:mm} — {ClaudeCliQuotaHold.TotalHours:0}시간 동안은 부르지 않고 대체 에이전트로 실행)");
                return $"{AgentRunner.QuotaFailurePrefix} (최근) — {cliType} 크레딧 · 한도 소진 기록 {quotaAt.ToLocalTime():MM-dd HH:mm}. " +
                       $"{ClaudeCliQuotaHold.TotalHours:0}시간 동안은 호출하지 않는다 — " +
                       (string.Equals(cliType, ClaudeCliProvider.TypeName, StringComparison.OrdinalIgnoreCase) ? "서브에이전트로 대신하라" : "다른 에이전트로 대신하라") + " (그 뒤 한 번 다시 시도).";
            }
        }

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
            if (kinds.Any(k => k is StepKind.ClaudeFolder or StepKind.CodexRepo))
            {
                var style = string.Equals(cliType, CodexCliProvider.TypeName, StringComparison.OrdinalIgnoreCase) ? ReviewWorkFolder.Style.Codex
                    : mode.RepoCopy ? ReviewWorkFolder.Style.ClaudeRepo : ReviewWorkFolder.Style.ClaudeRead;
                // 저장소 사본(git · 복사)은 동기 작업이라 스레드 풀 밖으로 (/cross-review 90978dee2f C2).
                var made = await Task.Run(() => ReviewWorkFolder.Prepare(ReviewWorkFolder.BaseFor(runner.LogPath), context, Options.Context, root, ct, style, folderNotes.Add), ct);
                if (made.Error is not null) return $"[첨부 코드 오류] {made.Error}";
                workFolder = made.Folder;
                // Codex는 diff 본문이 프롬프트에 들어간다 — 그 길이로 입력 상한을 다시 잰다.
                if (style == ReviewWorkFolder.Style.Codex && maxChars > 0 && input.Length + made.Focus!.Length > maxChars)
                    return $"[입력이 너무 깁니다] input {input.Length:N0}자 + 작업 폴더 안내 · diff {made.Focus.Length:N0}자 / 상한 {maxChars:N0}자. diff를 나눠 다시 호출하세요.";
                focusInput = bodyInput with { Context = made.Focus! };
                // 원본 자료 모드는 저장소 사본이 만들어졌을 때만 (git 목록이 있어야 범위를 정한다) — 아니면 사본 모드로 고른 파일만 (/cross-review 9d03bc8d2b).
                folderMeta = meta with { WorkFolder = workFolder, EvidenceSource = made.RepoCopied ? EvidenceSourceFor(root, context!) : null };
            }
            var emptyMeta = meta;
            if (kinds.Contains(StepKind.CodexEmpty))
            {
                var (folder, emptyError) = ReviewWorkFolder.CreateEmpty(ReviewWorkFolder.BaseFor(runner.LogPath));
                if (emptyError is not null) return $"[첨부 코드 오류] {emptyError}";
                emptyFolder = folder;
                emptyMeta = meta with { WorkFolder = emptyFolder, EmptyWorkFolder = true };
            }

            // 세션별 실행 횟수 (대시보드 '세션' 화면 표시용, 한도 없음): 검증을 다 통과한 실행만 센다. 대체로 다시 부른 실행은 한 번으로 (90978dee2f C5).
            if (fallbackNote is null) sessions.Count(modeName);

            // ── 2. 실행 ──────────────────────────────────────────────────────────
            runId = Guid.NewGuid().ToString("N")[..10];
            var provenance = RunProvenance(prepared);
            List<StepMaterial> materials = [.. kinds.Select(k => k switch
            {
                StepKind.ClaudeFolder or StepKind.CodexRepo => new StepMaterial(focusInput, folderMeta with { Provenance = provenance }),
                StepKind.CodexEmpty => new StepMaterial(bodyInput, emptyMeta with { Provenance = provenance }),
                _ => new StepMaterial(bodyInput, meta with { Provenance = provenance }),
            })];

            if (mode.Flow == ModeFlow.Debate)
                (results, note) = await RunDebateAsync(runId, modeName, mode, plan, materials, ct);
            else
            {
                (results, var skipped) = await RunGraphAsync(runId, modeName, plan, nodes!, materials, ct, tool);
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
            && results.FirstOrDefault(r => !r.Success && r.Text.StartsWith(AgentRunner.QuotaFailurePrefix, StringComparison.Ordinal) && plan[r.Step - 1].Def.FallbackAgent is not null) is { } quotaFailed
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
        // 보충 재질문을 못 하는 것은 claude-cli · agy-cli 단계다 (codex-cli는 앞 기록을 한 user 글로 합쳐 다시 묻는다).
        if (mode.Flow != ModeFlow.Debate
            && results.Where(r => r.Structured?.Requests is { Count: > 0 }).Select(r => NoFollowUpHint(plan[r.Step - 1].Agent.ProviderOptions?.Type))
                .OfType<string>().Distinct().ToList() is { Count: > 0 } hints)
        {
            var noFollowUp = string.Join("\n", hints.Select(h => $"(followUp 불가: {h})"));
            note = note is null ? noFollowUp : $"{noFollowUp}\n{note}";
        }

        // 겹침 후보: 서로 다른 단계가 같은 위치를 지적했으면 끝에 한 줄씩 (판단은 지휘자).
        if (FindingOverlap.Lines(results.SelectMany(r => r.Structured?.Findings ?? [])) is { Count: > 0 } overlaps)
            note = note is null ? string.Join("\n", overlaps) : $"{string.Join("\n", overlaps)}\n{note}";

        return ResultFormatter.Format(runId, results, returnAll, note, headroom, shownSteps);

        // 대체 에이전트로 같은 입력을 다시 부른다. 추론 강도 덮어쓰기는 교체 뒤 이름으로 옮기고 (b476ab3099 1-F1 · 90978dee2f C1),
        // 대체 실행이 실행 전 검증에서 걸리면 왜 대체했는지를 앞에 붙인다 — 지휘자가 요청하지 않은 교체 · 상한 오류만 보지 않게.
        async Task<string> RunFallbackAsync(List<string> swaps, IReadOnlyList<string>? efforts, string why)
        {
            var map = swaps.Select(s => s.Split('=', 2)).ToDictionary(p => p[0], p => p[1], StringComparer.Ordinal);
            var moved = efforts?.Select(e => e.Split('=', 2) is [var agent, var level] && map.TryGetValue(agent.Trim(), out var to) ? $"{to}={level}" : e).ToList();
            var result = await RunAsync(modeName, input, files, swaps, context, images, reason, ownReview, ct, moved, rootDir, tool, why);
            return result.StartsWith('[') ? $"{why}\n{result}" : result;
        }
    }

    private const string WorkNoFollowUp = "work_main 결과에는 followUp을 쓸 수 없습니다 — 더 시킬 일은 새 work_main으로.";

    /// <summary>modes.json에서 그 모드가 작업 모드인지. 읽기 실패 · 없는 모드면 false (뒤 검사가 그 오류를 돌려준다).</summary>
    private bool IsWorkMode(string modeName)
    {
        try { return store.Load().File.Modes.TryGetValue(modeName, out var mode) && mode.Work; }
        catch (ModeConfigException) { return false; }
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
    private async Task<string> RunWorkModeAsync(string modeName, PreparedPlan prepared, WorkRun.Admission admitted, WorkRequest? work, string input, IReadOnlyList<string>? files,
        IReadOnlyList<ContextRange>? context, IReadOnlyList<string>? images, string? reason, string? ownReview, string root, int maxChars, string? tool,
        CancellationToken ct)
    {
        var step = prepared.Steps[0];
        var (attached, contextError) = ContextLoader.Load(context, Options.Context, root, maxChars, ct);
        if (contextError is not null) return $"[첨부 코드 오류] {contextError}";
        if (maxChars > 0 && input.Length + attached!.Text.Length > maxChars)
            return $"[입력이 너무 깁니다] input {input.Length:N0}자 + 첨부 코드 {attached.Text.Length:N0}자 / 상한 {maxChars:N0}자. " +
                   "context 범위를 줄여 다시 호출하세요.";
        var (loadedImages, imageError) = ImageLoader.Load(images, Options.Images, Options.Context, root, ct);
        if (imageError is not null) return $"[첨부 이미지 오류] {imageError}";
        if (loadedImages!.Count > 0 && !step.Agent.Options.Vision)
            return $"[모드 '{modeName}'] 이미지를 받지 않는 에이전트(Vision=false): {step.Agent.Name}. images 없이 호출하세요.";

        var prompt = BuildPrompt(new PromptInput(input, attached!.Text, loadedImages), [], includeInput: true);
        var meta = new CallMeta(files, attached.Sources)
        {
            ContextRoots = MergeRoots(attached.Roots, loadedImages),
            Reason = reason,
            OwnReview = string.IsNullOrWhiteSpace(ownReview) ? null : ownReview,
            Provenance = RunProvenance(prepared),
        };
        var result = await workRun.ExecuteAsync(admitted, work, (runId, spec, stepCt) =>
        {
            sessions.Count(modeName); // 실행 전 검사 · before를 다 통과한 실행만 센다
            return runner.RunStepAsync(NewCall(runId, modeName, 1, step, step.Instructions, prompt, meta with { Work = spec }) with { Tool = tool }, stepCt);
        }, ct);
        return result;
    }

    /// <summary>
    /// claude-cli Quota 뒤 호출을 쉬는 시간. 계속 막으면 성공 기록이 생길 수 없어 크레딧을 채워도 풀리지 않는다 —
    /// 이 시간이 지나면 한 번 시도한다 (크레딧이 없으면 실패 호출 비용은 0). 충전한 뒤 풀릴 때까지의 최대 대기라 짧게 둔다
    /// (12시간 → 1시간, 2차 리뷰 9ea51e562a 뒤 결정).
    /// </summary>
    public static readonly TimeSpan ClaudeCliQuotaHold = TimeSpan.FromHours(1);

    /// <summary>claude-cli는 앞 응답을 이어 받는 호출을 받지 않는다 (codex-cli는 앞 기록을 user 글에 합쳐 보낸다).</summary>
    private const string CliFollowUpHint = "claude-cli 에이전트는 앞 응답을 이어 받지 못합니다. 코드 자료가 더 필요하면 context를 넓혀 새로 run_mode를 부르세요.";

    /// <summary>agy-cli는 한 번 묻고 받기만 한다 (앞 응답을 assistant 메시지로 받지 않음).</summary>
    private const string AgyFollowUpHint = "agy_cli_* 에이전트(agy -p)는 앞 응답을 이어 받지 못합니다. 코드 자료가 더 필요하면 context를 넓혀 새로 run_mode를 부르세요.";

    /// <summary>보충 재질문(followUp)을 받지 않는 제공사면 그 안내, 받으면 null.</summary>
    private static string? NoFollowUpHint(string? type) =>
        string.Equals(type, ClaudeCliProvider.TypeName, StringComparison.OrdinalIgnoreCase) ? CliFollowUpHint
        : string.Equals(type, AgyCliProvider.TypeName, StringComparison.OrdinalIgnoreCase) ? AgyFollowUpHint
        : null;

    /// <summary>작업 폴더를 쓰는 제공사 Type (claude-cli · codex-cli, 대소문자 무시 — /self-review C4 · sub_self C6).</summary>
    public static bool UsesWorkFolder(string? type) =>
        string.Equals(type, ClaudeCliProvider.TypeName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, CodexCliProvider.TypeName, StringComparison.OrdinalIgnoreCase);

    /// <summary>단계가 자료를 받는 길.</summary>
    private enum StepKind
    {
        /// <summary>API 제공사: 첨부 본문을 프롬프트로, 작업 폴더 없음.</summary>
        Api,
        /// <summary>claude-cli: 작업 폴더 + 주목 범위.</summary>
        ClaudeFolder,
        /// <summary>codex-cli 저장소 방식: 저장소 사본 작업 폴더 + 주목 범위 · diff.</summary>
        CodexRepo,
        /// <summary>codex-cli 빈 폴더: 첨부 본문을 프롬프트로 (입력을 보지 않는 단계 · context 없는 실행 · Prompt 방식).</summary>
        CodexEmpty,
    }

    /// <param name="seesInput">이 단계가 요청과 첨부를 받는지 (Debate는 모두 받는다).</param>
    private static StepKind KindOf(PlannedStep p, bool seesInput, bool hasContext)
    {
        var type = p.Agent.ProviderOptions?.Type;
        if (string.Equals(type, ClaudeCliProvider.TypeName, StringComparison.OrdinalIgnoreCase)) return StepKind.ClaudeFolder;
        if (!string.Equals(type, CodexCliProvider.TypeName, StringComparison.OrdinalIgnoreCase)) return StepKind.Api;
        return seesInput && hasContext && (p.Def.CodexMaterial ?? CodexMaterial.Repository) == CodexMaterial.Repository
            ? StepKind.CodexRepo : StepKind.CodexEmpty;
    }

    /// <summary>
    /// 원본 자료 정책: 지휘자가 넘긴 메인 루트 경로는 무시 · 사본 제외 파일이어도 읽게 넘긴다 (추가 루트 '@이름/…'은 원본 도구가 읽지 않음).
    /// 저장소 사본이 만들어졌을 때만 쓴다 (git 목록이 있어야 범위를 정한다 — /cross-review 9d03bc8d2b).
    /// </summary>
    private ReviewEvidenceSource EvidenceSourceFor(string root, IReadOnlyList<ContextRange> context) =>
        new(Path.GetFullPath(root), Options.Context.AllDenyPatterns.ToArray(),
            [.. context.Where(r => !(ContextLoader.TrySplitRootPrefix(r.Path, out var name, out _) && Options.Context.TryGetExtraRoot(name, out _, out _)))
                .Select(r => r.Path).Distinct(StringComparer.Ordinal)]);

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

    /// <summary>
    /// providers 중 하나라도, hold 안에서 가장 최근의 판정 가능한 기록(성공 또는 Quota)이 Quota면 그 시각. 아니면 null.
    /// Timeout · Network 같은 실패는 크레딧 상태를 알려 주지 않아 건너뛴다 (GoldenCli.QuotaProviders와 같은 규칙). 기록을 못 읽으면 막지 않는다.
    /// </summary>
    public static DateTimeOffset? RecentQuota(IEnumerable<string> providers, string logPath, TimeSpan hold, DateTimeOffset now)
    {
        var wanted = providers.ToHashSet(StringComparer.Ordinal);
        var decided = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            // ReadSince는 최신 기록이 앞에 온다.
            foreach (var r in CallLog.ReadSince(now - hold, logPath))
            {
                if (r.Provider is not { } provider || !wanted.Contains(provider) || decided.Contains(provider)) continue;
                var isQuota = r.ErrorKind == nameof(ErrorKind.Quota);
                if (!r.Success && !isQuota) continue;
                decided.Add(provider);
                if (isQuota && r.Timestamp >= now - hold) return r.Timestamp;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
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
        VerdictRecorder.Record(runId, items, Options.Records.MaxReasonChars, runner.LogPath);

    /// <summary>/self-review: self-reviewer 실행 기록을 만들고 판정을 남긴다 (record_verdicts에 runId 대신 selfReview).</summary>
    public Task<string> RecordSelfReviewAsync(SelfReviewInfo? info, IReadOnlyList<VerdictItem>? items) =>
        VerdictRecorder.RecordSelfReviewAsync(info, items, Options.Records.MaxReasonChars, runner.LogPath, Options.Records.MaxOwnReviewChars);

    /// <summary>모드 하나의 실행 계획: 읽은 modes.json · 지침 · 에이전트 교체 · 단계별 에이전트와 시스템 프롬프트.</summary>
    private sealed record PreparedPlan(ModeStore.Loaded Loaded, GuidelinesLoader.Result Guidelines, Dictionary<string, string> Swap, List<PlannedStep> Steps)
    {
        /// <summary>추론 강도를 덮어썼으면 결과 끝에 붙일 한 줄. 없으면 null.</summary>
        public string? ReasoningNote { get; init; }
    }

    /// <summary>
    /// 단계마다 에이전트(교체 반영)·시스템 프롬프트를 정한다. run_mode와 --golden이 같은 조립을 쓴다
    /// (평가가 실제 실행과 다른 프롬프트로 돌면 의미가 없으므로). 문제가 있으면 Plan은 null, Error는 '['로 시작하는 문구.
    /// </summary>
    /// <param name="withoutGuidelines">골든 --no-guidelines: 지침을 쓰는 역할이어도 붙이지 않는다 (지침 있음·없음 비교용).</param>
    /// <param name="reasoningOverrides">이번 실행의 추론 강도 덮어쓰기 ("에이전트=강도" · "*=강도", 에이전트는 교체 뒤 이름).</param>
    private (PreparedPlan? Plan, string? Error) BuildPlan(ModeStore.Loaded loaded, string modeName, ModeDefinition mode, IReadOnlyList<string>? agentOverrides,
        bool withoutGuidelines = false, IReadOnlyList<string>? reasoningOverrides = null)
    {
        var (swap, swapError) = ParseOverrides(agentOverrides, mode);
        if (swapError is not null) return (null, $"[모드 '{modeName}'] {swapError}");

        GuidelinesLoader.Result guidelines;
        try { guidelines = LoadGuidelines(Options); }
        // 골든 --no-guidelines는 파일이 있어도 지침을 빼므로 지정 경로 오류로 막지 않는다
        catch (GuidelinesPathMissingException) when (withoutGuidelines) { guidelines = new GuidelinesLoader.Result("", null, null, null); }
        catch (GuidelinesPathMissingException ex) { return (null, $"[리뷰 지침 경로 없음] {ex.Message}"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 지침이 빠진 채 보내면 리뷰 결과가 달라지므로 조용히 넘어가지 않고 거절한다 (실행 횟수 차감 전).
            return (null, $"[리뷰 지침 읽기 실패] {ex.GetType().Name}: {ex.Message} 파일을 닫거나 확인한 뒤 다시 호출하세요.");
        }

        var (appendRoot, appendRootError) = PromptAppendLoader.ResolveRoot(Options.PromptsPath, AppContext.BaseDirectory, loaded.Path);
        if (appendRootError is not null) return (null, $"[모델별 덧붙임 폴더 오류] {appendRootError}");

        var plan = new List<PlannedStep>();
        foreach (var step in mode.Steps)
        {
            var agentName = swap.TryGetValue(step.Agent, out var to) ? to
                          : swap.TryGetValue("*", out var all) ? all
                          : step.Agent;

            if (!catalog.TryGet(agentName, out var agent))
                return (null, $"[모드 '{modeName}'] 에이전트 '{agentName}' 사용 불가: {catalog.WhyUnavailable(agentName)}");

            (string Prompt, bool UseGuidelines, FindingFormat? Output) role;
            try { role = ModeStore.ResolveRole(loaded, step.Role); }
            catch (ModeConfigException ex) { return (null, $"[모드 '{modeName}'] {ex.Message}"); }

            if (step.WebSearch is { } search)
            {
                if (search.Problem() is { } searchProblem) return (null, $"[모드 '{modeName}'] {step.Role}@{agentName}: {searchProblem}");
                if (!string.Equals(agent.ProviderOptions?.Type, OpenAIResponsesProvider.TypeName, StringComparison.OrdinalIgnoreCase))
                    return (null, $"[모드 '{modeName}'] {step.Role}@{agentName}: WebSearch는 제공사 Type이 '{OpenAIResponsesProvider.TypeName}'인 에이전트에서만 됩니다 " +
                                  $"(지금 '{agent.ProviderOptions?.Type}'). appsettings의 웹검색용 에이전트로 바꾸세요.");
            }

            if (role.Output is not null && step.WebSearch is not null)
                return (null, $"[모드 '{modeName}'] {step.Role}@{agentName}: 구조화 출력(Output)과 WebSearch는 함께 쓸 수 없습니다 (웹검색 경로는 구조화 출력을 지원하지 않음).");

            // 모델별 덧붙임 (교체 뒤 에이전트 이름). 골든 --no-guidelines여도 붙인다 — 프로젝트 지침이 아니라 모델 버릇.
            PromptAppendLoader.Result? append;
            try { append = PromptAppendLoader.Load(appendRoot!, step.Role, agent.Name); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return (null, $"[모델별 덧붙임 읽기 실패] {step.Role}@{agent.Name}: {ex.GetType().Name}: {ex.Message} 파일을 닫거나 확인한 뒤 다시 호출하세요.");
            }

            // 시스템 프롬프트 = 역할 + 출력 형식(구조화 출력) + 공통 규칙 (+ 웹검색 규칙) (+ 지침). 매번 같은 앞부분이라 제공사 프롬프트 캐시에 걸린다.
            // 모델별 덧붙임은 여기 넣지 않고 NewCall이 맨 마지막에 붙인다 (Debate 토론 규칙보다도 뒤 — /self-review f3ecfed5ff C3).
            var attach = role.UseGuidelines && !withoutGuidelines;
            plan.Add(new PlannedStep(step, agent,
                role.Prompt + (role.Output?.PromptText ?? "") + Prompts.CommonRules + (step.WebSearch is null ? "" : Prompts.WebSearchRules) + (attach ? guidelines.Text : ""),
                ProvenanceBuilder.ForStep(guidelines, role.UseGuidelines, skipped: withoutGuidelines), mode.PromptCache, role.Output)
                { Append = append, OutputSections = ModeStore.OutputSections(loaded, step.Role) });
        }

        var (efforts, effortError) = ParseReasoningOverrides(reasoningOverrides, plan);
        if (effortError is not null) return (null, $"[모드 '{modeName}'] {effortError}");
        if (efforts.Count > 0)
            plan = [.. plan.Select(p => efforts.TryGetValue(p.Agent.Name, out var e) || efforts.TryGetValue("*", out e) ? p with { Reasoning = e } : p)];
        var reasoningNote = efforts.Count == 0 ? null
            : "(추론 강도: " + string.Join(", ", efforts.Select(kv => $"{kv.Key}={AgentSettings.EffortName(kv.Value)}")) + ")";
        return (new PreparedPlan(loaded, guidelines, swap, plan) { ReasoningNote = reasoningNote }, null);
    }

    /// <summary>이 실행의 modes.json · 서버 설정 · 지침 해시와 원문 저장. 실패는 기록에만 남기고 실행은 계속한다.</summary>
    private CallProvenance RunProvenance(PreparedPlan plan)
    {
        try
        {
            return ProvenanceBuilder.ForRun(
                plan.Loaded, plan.Guidelines, plan.Steps.Any(p => p.Guidelines.Attached),
                catalog.SettingsPath, catalog.SettingsBytes, catalog.ReloadError, Options.Records, runner.LogPath,
                [.. plan.Steps.Where(p => p.Append is not null).Select(p => (p.Append!.Sha256, p.Append.Bytes))]);
        }
        catch (Exception ex)
        {
            return new CallProvenance { StoreErrors = [$"provenance: {ex.GetType().Name}: {ex.Message}"] };
        }
    }

    /// <summary>
    /// 골든 세트 실행 (--golden run): 고정된 프롬프트 원문을 run_mode와 같은 시스템 프롬프트·에이전트로 보낸다.
    /// ownReview·context 첨부는 쓰지 않는다 (첨부는 프롬프트 원문에 이미 들어 있음).
    /// 호출 기록의 Tool은 <paramref name="tool"/>, Mode는 원래 모드 이름이다.
    /// </summary>
    /// <param name="expectedGuidelines">실행 전 확인 때의 지침. 주면 호출 직전에 다시 읽은 지침(붙음 여부·해시)과 비교해 다르면 호출하지 않는다
    /// (사례를 차례로 도는 수 분 사이에 지침 파일이 바뀌거나 사라지면 뒤쪽 사례가 말없이 다른 조건으로 돌지 않게).</param>
    public async Task<(string? RunId, StepResult? Result, string? Error)> RunFixedPromptAsync(
        string modeName, string prompt, IReadOnlyList<string>? agentOverrides, string tool, string reason, CancellationToken ct,
        bool withoutGuidelines = false, GuidelinesProvenance? expectedGuidelines = null, IReadOnlyList<string>? reasoningOverrides = null,
        string? expectedAppendSha256 = null)
    {
        var (plan, error) = PlanFixedPrompt(modeName, agentOverrides, prompt.Length, withoutGuidelines, reasoningOverrides);
        if (error is not null) return (null, null, error);

        var now = plan!.Steps[0].Guidelines;
        if (expectedGuidelines is not null && (now.Attached != expectedGuidelines.Attached || now.Sha256 != expectedGuidelines.Sha256))
            return (null, null, $"{GuidelinesChanged} 실행 전 확인: {Describe(expectedGuidelines)} / 지금: {Describe(now)}");
        // 실행 전 확인을 줬으면(골든) 모델별 덧붙임도 같아야 한다 — 없음 → 없음 포함
        if (expectedGuidelines is not null && plan.Steps[0].Append?.Sha256 != expectedAppendSha256)
            return (null, null, $"{GuidelinesChanged} 모델별 덧붙임: 실행 전 확인 {expectedAppendSha256?[..12] ?? "없음"} / 지금 {plan.Steps[0].Append?.Sha256[..12] ?? "없음"}");

        var runId = Guid.NewGuid().ToString("N")[..10];
        var meta = new CallMeta(null, []) { Reason = reason, Provenance = RunProvenance(plan!) };
        // 골든은 같은 입력을 몇 분 간격으로 되풀이하므로 저장 지점을 둔다 — 모드 · 제공사 설정이 Off여도 Context로 (run_mode는 다시 읽히는 일이 드물어
        // 제공사 기본을 Off로 둔다: 2026-11-04 집계 run_mode 읽기/쓰기 2% · 골든 82%). 정책이 없는 제공사(ProviderDefault)거나 첨부가 짧으면 AgentRunner가 그대로 · Off.
        var step = plan!.Steps[0] with { PromptCache = PromptCacheMode.Context };
        var call = NewCall(runId, modeName, 1, step, step.Instructions, new BuiltPrompt(prompt, RepeatCachePrefix(prompt)), meta) with { Tool = tool };
        return (runId, await runner.RunStepAsync(call, ct), null);
    }

    /// <summary>
    /// --golden의 crash 사례: Sequential 모드 전체를 run_mode와 같은 계획·프롬프트 조립(Sees)으로 돌린다.
    /// input은 run_mode의 input과 같고 첨부(context)·이미지는 없다. ownReview는 쓰지 않는다. 기록 Tool은 tool.
    /// expected를 주면 단계 수 · 단계마다 에이전트와 지침(붙음·해시)을 실행 전 확인과 비교해 다르면 호출하지 않는다
    /// (사례를 차례로 도는 사이 modes.json·지침이 바뀌면 결과 줄의 에이전트·모델과 실제 실행이 어긋나므로).
    /// </summary>
    public async Task<(string? RunId, List<StepResult>? Results, string? Error)> RunFixedModeAsync(
        string modeName, string input, IReadOnlyList<string>? agentOverrides, string tool, string reason, CancellationToken ct,
        bool withoutGuidelines = false, IReadOnlyList<(string Agent, GuidelinesProvenance Guidelines, string? AppendSha256)>? expected = null, bool requireSearchLast = false,
        IReadOnlyList<string>? reasoningOverrides = null)
    {
        var (plan, nodes, error) = PlanFixedMode(modeName, agentOverrides, input.Length, withoutGuidelines, requireSearchLast, reasoningOverrides);
        if (error is not null) return (null, null, error);

        if (expected is not null)
        {
            if (expected.Count != plan!.Steps.Count)
                return (null, null, $"{GuidelinesChanged} 단계 수: 실행 전 확인 {expected.Count} / 지금 {plan.Steps.Count} (modes.json이 바뀜)");
            for (var i = 0; i < expected.Count; i++)
            {
                var (was, now) = (expected[i], plan.Steps[i]);
                if (was.Agent != now.Agent.Name)
                    return (null, null, $"{GuidelinesChanged} 단계 {i + 1} 에이전트: 실행 전 확인 {was.Agent} / 지금 {now.Agent.Name} (modes.json이 바뀜)");
                if (now.Guidelines.Attached != was.Guidelines.Attached || now.Guidelines.Sha256 != was.Guidelines.Sha256)
                    return (null, null, $"{GuidelinesChanged} 단계 {i + 1}: 실행 전 확인: {Describe(was.Guidelines)} / 지금: {Describe(now.Guidelines)}");
                if (now.Append?.Sha256 != was.AppendSha256)
                    return (null, null, $"{GuidelinesChanged} 단계 {i + 1} 모델별 덧붙임: 실행 전 확인 {was.AppendSha256?[..12] ?? "없음"} / 지금 {now.Append?.Sha256[..12] ?? "없음"}");
            }
        }

        var runId = Guid.NewGuid().ToString("N")[..10];
        var meta = new CallMeta(null, []) { Reason = reason, Provenance = RunProvenance(plan!) };
        var (results, _) = await RunGraphAsync(runId, modeName, plan!.Steps, nodes!, [.. plan.Steps.Select(_ => new StepMaterial(new PromptInput(input, "", []), meta))], ct, tool);
        return (runId, results, null);
    }

    /// <summary>RunFixedModeAsync의 실행 전 확인: 단계마다 역할·에이전트·모델·지침. 외부 호출 없음.</summary>
    public (IReadOnlyList<(string Role, string Agent, string Model, GuidelinesProvenance Guidelines, string? Effort, string? AppendSha256)>? Steps, string? Error) PreviewFixedMode(
        string modeName, IReadOnlyList<string>? agentOverrides, int inputLength, bool withoutGuidelines = false, bool requireSearchLast = false,
        IReadOnlyList<string>? reasoningOverrides = null)
    {
        var (plan, _, error) = PlanFixedMode(modeName, agentOverrides, inputLength, withoutGuidelines, requireSearchLast, reasoningOverrides);
        return error is not null ? (null, error) : ([.. plan!.Steps.Select(s => (s.Def.Role, s.Agent.Name, s.Agent.Model, s.Guidelines, s.EffortName, s.Append?.Sha256))], null);
    }

    /// <summary>
    /// Sequential 모드만 (crash처럼 단계마다 앞 결과를 받는 흐름). 구조화 출력은 요구하지 않는다 (텍스트·웹검색 기록으로 채점).
    /// requireSearchLast: 단계 2개 이상이고 마지막 단계에 WebSearch가 있어야 한다 (crash 채점은 1단계 = 분류, 마지막 = 검색으로 읽으므로).
    /// </summary>
    /// <returns>계획과 그 단계 연결(실행기에 함께 넘긴다). 문제가 있으면 둘 다 null이고 Error.</returns>
    private (PreparedPlan? Plan, IReadOnlyList<GraphNode>? Nodes, string? Error) PlanFixedMode(string modeName, IReadOnlyList<string>? agentOverrides, int inputLength, bool withoutGuidelines,
        bool requireSearchLast, IReadOnlyList<string>? reasoningOverrides = null)
    {
        ModeStore.Loaded loaded;
        try { loaded = store.Load(); }
        catch (ModeConfigException ex) { return (null, null, $"[모드 설정 오류] {ex.Message}"); }

        if (!loaded.File.Modes.TryGetValue(modeName, out var mode))
            return (null, null, UnknownMode(modeName, loaded));
        if (mode.Steps.Count == 0 || mode.Flow != ModeFlow.Sequential)
            return (null, null, $"[모드 '{modeName}'] 골든 다단계 실행은 Sequential 모드만 됩니다 (지금 {mode.Steps.Count}단계, {mode.Flow}).");
        if (requireSearchLast && (mode.Steps.Count < 2 || mode.Steps[^1].WebSearch is null))
            return (null, null, $"[모드 '{modeName}'] crash 사례는 단계가 2개 이상이고 마지막 단계에 WebSearch가 있는 모드여야 합니다 " +
                          $"(1단계 = 분류, 마지막 = 검색으로 채점. 지금 {mode.Steps.Count}단계, 마지막 WebSearch {(mode.Steps[^1].WebSearch is null ? "없음" : "있음")}). case.json의 mode·--mode를 확인하세요.");
        var (nodes, graphError) = ModeGraph.Resolve(mode);
        if (graphError is not null) return (null, null, $"[모드 '{modeName}'] {graphError}");

        var maxChars = mode.MaxInputChars ?? Options.Budget.MaxInputChars;
        if (maxChars > 0 && inputLength > maxChars)
            return (null, null, $"[입력이 너무 깁니다] {inputLength:N0}자 / 상한 {maxChars:N0}자 (모드 '{modeName}').");

        var (plan, error) = BuildPlan(loaded, modeName, mode, agentOverrides, withoutGuidelines, reasoningOverrides);
        if (error is not null) return (null, null, error);
        if (FixedCodexWithoutEvidence(modeName, plan!) is { } codexError) return (null, null, codexError);
        return (plan, nodes, null);
    }

    /// <summary>
    /// 같은 프롬프트를 통째로 되풀이할 때의 저장 지점: 마지막 줄 앞까지 (줄이 하나뿐이면 null).
    /// 골든 input.md는 형식이 둘이다 (첨부가 앞 · 요청이 앞인 예전 기록). 회차마다 전체가 같으므로 어디서 나눠도 캐시에 걸리고,
    /// 끝 가까이에서 나눠야 캐시되는 부분이 가장 크다. 두 블록을 이어 붙이면 원문 그대로다 (AgentRunner가 Prompt[prefix.Length..]로 자름).
    /// </summary>
    internal static string? RepeatCachePrefix(string prompt)
    {
        var body = prompt.TrimEnd();
        var lastBreak = body.LastIndexOf('\n');
        return lastBreak <= 0 ? null : prompt[..(lastBreak + 1)];
    }

    /// <summary>
    /// 자료 보충 재질문 (run_mode followUp): 원래 단계의 에이전트에게
    /// [원래 프롬프트, 원래 응답]을 앞 대화로 두고 지휘자가 찾은 보충 자료(context + input)를 이어 보낸다.
    /// - 같은 runId에 성공한 보충 1회만 (실패·취소는 다시 할 수 있음, 동시 호출은 예약으로 막음). reason은 필수, ownReview는 받지 않는다.
    /// - 결과는 같은 runId의 새 단계 번호로 남는다 (지적·요청 ID와 save_result가 원래 응답과 섞이지 않게).
    /// - 보충하지 않은 요청은 결과 끝과 기록(FollowUpSkipped)에 남는다 — 지휘자는 그 이유를 사용자에게 알린다.
    /// </summary>
    public async Task<string> RunFollowUpAsync(
        string modeName, FollowUpRequest followUp, string input, IReadOnlyList<string>? files,
        IReadOnlyList<ContextRange>? context, string? reason, CancellationToken ct)
    {
        const string Fail = "[followUp 불가] ";
        // 작업 모드는 실제 폴더에 쓴 실행이라 보충 재질문으로 다시 돌리지 않는다 (요청한 모드 · 원래 실행의 에이전트 둘 다 본다 — 아래).
        if (IsWorkMode(modeName)) return Fail + WorkNoFollowUp;
        var records = Options.Records;
        if (string.IsNullOrWhiteSpace(reason))
            return "[reason 필요] 보충 재질문을 부른 이유를 reason에 한 줄로 넣어 다시 호출하세요.";
        if (records.MaxReasonChars > 0 && reason.Length > records.MaxReasonChars)
            return $"[reason이 너무 깁니다] {reason.Length:N0}자 / 상한 {records.MaxReasonChars:N0}자.";
        var ids = (followUp.Requests ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (string.IsNullOrWhiteSpace(followUp.RunId) || ids.Count == 0)
            return Fail + "followUp에는 runId, step, requests(보충하는 요청 ID, 예: 1-N1 — 빈 값 제외 하나 이상)가 필요합니다.";
        var runId = followUp.RunId.Trim();

        // 같은 실행의 followUp이 동시에 들어오면 둘 다 1회 검사를 통과한다 (기록은 응답 뒤에 써지므로) → 프로세스 안에서 예약한다.
        if (!_followUpsInFlight.TryAdd(runId, 0))
            return Fail + "이 실행의 보충 재질문이 이미 진행 중입니다.";
        try
        {
            List<CallRecord> run;
            try { run = CallLog.ReadAll(runner.LogPath).Where(r => r.RunId == runId).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Fail + $"호출 기록을 읽지 못했습니다 ({ex.Message})."; }
            if (run.Count == 0) return Fail + $"runId '{runId}'의 기록이 없습니다.";
            if (run.Any(r => r.Tool == GoldenCli.Tool)) return Fail + "골든 평가 실행에는 보충 재질문을 하지 않습니다 (평가 기록에 run_mode 보충이 섞이지 않게).";
            // 1회 = 성공한 보충만 센다 (실패·취소된 시도는 응답을 받지 못했으므로 다시 할 수 있다).
            if (run.Any(r => r.FollowUpOf is not null && r.Success))
                return Fail + "이 실행은 이미 보충 재질문을 했습니다 (실행마다 1회). 더 필요하면 context를 넓혀 새로 run_mode를 부르세요.";
            var original = run.Where(r => r.Step == followUp.Step && r.Success && r.FollowUpOf is null).MaxBy(r => r.Attempt ?? 1);
            if (original is null) return Fail + $"runId '{runId}'에 성공한 {followUp.Step}단계가 없습니다.";
            if (original.Agent is { } originalAgent && catalog.TryGet(originalAgent, out var originalEntry) && originalEntry.Options.Work)
                return Fail + WorkNoFollowUp;
            if (!string.Equals(original.Mode, modeName, StringComparison.OrdinalIgnoreCase))
                return Fail + $"그 실행의 모드는 '{original.Mode}'입니다 (mode에 같은 이름을 넣으세요).";
            if (original.Images is { Count: > 0 }) return Fail + "이미지를 받은 단계는 보충 재질문을 하지 않습니다.";
            if (original.Response is not { Length: > 0 } previous) return Fail + "원래 응답 원문이 기록에 없습니다.";
            // 큰 프롬프트는 blobs에 있다 (기록에는 앞부분만) — 대화 기록으로 다시 보낼 원문을 읽는다
            var (originalPrompt, promptMissing) = CallLog.FullPrompt(original, runner.LogPath);
            if (promptMissing) return Fail + $"원래 프롬프트 원문 파일(blobs/{original.PromptSha256}.txt)이 없습니다.";

            var known = original.Structured?.Requests ?? [];
            if (ids.FirstOrDefault(id => !known.Any(q => string.Equals(q.Id, id, StringComparison.OrdinalIgnoreCase))) is { } unknown)
                return Fail + $"{followUp.Step}단계에 없는 요청 ID '{unknown}' (있는 요청: {(known.Count == 0 ? "없음" : string.Join(", ", known.Select(q => q.Id)))}).";
            var requested = known.Where(q => ids.Contains(q.Id, StringComparer.OrdinalIgnoreCase)).ToList();
            var skipped = known.Where(q => !ids.Contains(q.Id, StringComparer.OrdinalIgnoreCase)).Select(q => q.Id).ToList();

            ModeStore.Loaded loaded;
            try { loaded = store.Load(); }
            catch (ModeConfigException ex) { return $"[모드 설정 오류] {ex.Message}"; }
            if (!loaded.File.Modes.TryGetValue(modeName, out var mode)) return UnknownMode(modeName, loaded);
            if (mode.Flow == ModeFlow.Debate) return Fail + "Debate 모드는 보충 재질문을 하지 않습니다 (턴 번호가 단계와 다름).";
            if (followUp.Step < 1 || followUp.Step > mode.Steps.Count || !string.Equals(mode.Steps[followUp.Step - 1].Role, original.Role, StringComparison.OrdinalIgnoreCase))
                return Fail + $"modes.json의 {followUp.Step}단계가 원래 실행의 역할('{original.Role}')과 다릅니다.";
            // 그 단계 하나만, 원래 실행의 에이전트로 계획한다 (다른 단계·기본 에이전트가 지금 쓸 수 없어도 막히지 않게).
            var single = new ModeDefinition { Flow = ModeFlow.Sequential, PromptCache = mode.PromptCache, Steps = [mode.Steps[followUp.Step - 1]] };
            // 추론 강도도 원래 호출 값을 그대로 쓴다 (그 사이 설정이 바뀌어도 같은 조건으로 보충한다).
            // 원래 보내지 않았으면(이 기능 이전 기록 포함) 이번에도 보내지 않는다 — 아래 OmitReasoning.
            var (plan, planError) = BuildPlan(loaded, modeName, single, original.Agent is { } a ? [$"*={a}"] : null,
                reasoningOverrides: original.ReasoningEffort is { } effort ? [$"*={effort}"] : null);
            if (planError is not null) return planError;
            var step = plan!.Steps[0];
            // 호출해 봐야 제공사가 거절해 실패 기록만 남는다 — 앞에서 돌려준다.
            var type = step.Agent.ProviderOptions?.Type;
            if (NoFollowUpHint(type) is { } hint) return Fail + hint;
            var codex = string.Equals(type, CodexCliProvider.TypeName, StringComparison.OrdinalIgnoreCase);
            // codex-cli: 앞 기록을 한 user 글로 합쳐 새로 부른다. 보충 자료는 원래 단계의 자료 방식대로 (저장소 방식이고 보충 context가 있으면 새 저장소 사본 + 주목 범위, 아니면 빈 폴더 + 본문).
            var kind = StepKind.Api;
            if (codex)
            {
                // 원래 실행 뒤 modes.json의 연결이 깨졌으면 그 오류를 돌려준다.
                var (followNodes, graphError) = ModeGraph.Resolve(mode);
                if (graphError is not null) return $"[모드 '{modeName}'] {graphError}";
                kind = KindOf(step, followNodes![followUp.Step - 1].SeesInput, context is { Count: > 0 });
                // 일반 실행과 같은 한도 소진 대기 (대체 에이전트는 쓰지 않는다 — 같은 에이전트에게 다시 묻는 호출).
                if (RecentQuota([step.Agent.Provider], runner.LogPath, ClaudeCliQuotaHold, DateTimeOffset.Now) is { } quotaAt)
                    return $"{AgentRunner.QuotaFailurePrefix} (최근) — {type} 크레딧 · 한도 소진 기록 {quotaAt.ToLocalTime():MM-dd HH:mm}. " +
                           $"{ClaudeCliQuotaHold.TotalHours:0}시간 동안은 호출하지 않는다 — 다른 에이전트로 대신하라 (그 뒤 한 번 다시 시도).";
                if (kind == StepKind.CodexEmpty && step.Agent.ProviderOptions?.CodexEvidenceTools != true)
                    return Fail + "빈 작업 폴더 codex-cli 호출은 제공사 CodexEvidenceTools=true가 필요합니다 (셸을 끈 실행만 허용).";
            }

            var maxChars = mode.MaxInputChars ?? Options.Budget.MaxInputChars;
            var (attached, contextError) = ContextLoader.Load(context, Options.Context, Environment.CurrentDirectory, kind == StepKind.CodexRepo ? 0 : maxChars, ct);
            if (contextError is not null) return $"[첨부 코드 오류] {contextError}";
            if (attached!.Text.Trim().Length == 0 && string.IsNullOrWhiteSpace(input))
                return Fail + "보충할 자료가 없습니다 (context나 input).";
            // codex-cli는 앞 기록을 합친 글로 보내므로, 앞 기록과 메모만으로 상한을 넘으면 저장소 사본을 만들기 전에 거절한다 (최종 글 검사는 아래에 그대로).
            var carried = originalPrompt.TrimEnd().Length + previous.TrimEnd().Length + input.Trim().Length;
            if (codex && maxChars > 0 && carried > maxChars)
                return $"[입력이 너무 깁니다] 앞 프롬프트 + 응답 + 메모만 {carried:N0}자 / 상한 {maxChars:N0}자. 보충 범위를 줄이세요.";

            string? folder = null;
            var folderNotes = new List<string>();
            StepResult result;
            int newStep;
            try
            {
                var supplement = attached.Text.Trim();
                var meta = new CallMeta(files, attached.Sources) { ContextRoots = attached.Roots, Reason = reason, Provenance = RunProvenance(plan) };
                if (kind == StepKind.CodexRepo)
                {
                    var made = await Task.Run(() => ReviewWorkFolder.Prepare(ReviewWorkFolder.BaseFor(runner.LogPath), context, Options.Context, Environment.CurrentDirectory, ct,
                        ReviewWorkFolder.Style.Codex, folderNotes.Add), ct);
                    if (made.Error is not null) return $"[첨부 코드 오류] {made.Error}";
                    folder = made.Folder;
                    supplement = made.Focus!.Trim();
                    meta = meta with { WorkFolder = folder, EvidenceSource = made.RepoCopied ? EvidenceSourceFor(Environment.CurrentDirectory, context!) : null };
                }
                else if (kind == StepKind.CodexEmpty)
                {
                    var (empty, emptyError) = ReviewWorkFolder.CreateEmpty(ReviewWorkFolder.BaseFor(runner.LogPath));
                    if (emptyError is not null) return $"[첨부 코드 오류] {emptyError}";
                    folder = empty;
                    meta = meta with { WorkFolder = folder, EmptyWorkFolder = true };
                }

                var sb = new StringBuilder();
                sb.AppendLine("## 보충 자료").AppendLine($"앞 응답의 자료 요청 {string.Join(", ", requested.Select(q => $"{q.Id}({q.What})"))}에 대해 지휘자가 찾은 것이다.").AppendLine();
                if (supplement.Length > 0) sb.AppendLine(supplement).AppendLine();
                var hasMemo = !string.IsNullOrWhiteSpace(input);
                if (hasMemo) sb.AppendLine("## 지휘자 메모").AppendLine(input.Trim()).AppendLine();
                if (skipped.Count > 0) sb.AppendLine($"보내지 않은 요청: {string.Join(", ", skipped)} (지휘자 판단{(hasMemo ? " — 이유는 메모 참고" : "")}).").AppendLine();
                sb.Append(Prompts.FollowUpRules);
                var prompt = sb.ToString();

                if (codex)
                {
                    // codex-cli는 assistant 메시지를 받지 않는다 — 앞 프롬프트 · 응답을 이 글 앞에 붙이고, 합친 글 길이로 상한을 잰다.
                    prompt = "## 앞 호출 기록\n아래 '앞 호출 프롬프트'의 작업 폴더 설명은 앞 호출 때의 것이다 (그 폴더는 지워졌다). 지금 자료는 '## 보충 자료'를 따른다.\n\n" +
                             "## 앞 호출 프롬프트\n" + originalPrompt.TrimEnd() + "\n\n## 앞 응답\n" + previous.TrimEnd() + "\n\n" + prompt;
                    if (maxChars > 0 && prompt.Length > maxChars)
                        return $"[입력이 너무 깁니다] 앞 프롬프트 + 응답 + 보충을 합친 글 {prompt.Length:N0}자 / 상한 {maxChars:N0}자. 보충 범위를 줄이세요.";
                }
                else
                {
                    var total = originalPrompt.Length + previous.Length + prompt.Length;
                    if (maxChars > 0 && total > maxChars)
                        return $"[입력이 너무 깁니다] 원래 프롬프트 + 응답 + 보충 {total:N0}자 / 상한 {maxChars:N0}자. 보충 범위를 줄이세요.";
                }

                // 모드의 단계 수보다 뒤 번호로 — 실행되지 않은 단계(앞 단계 실패로 건너뜀)의 번호를 보충 응답이 차지하지 않게.
                newStep = Math.Max(run.Max(r => r.Step ?? 0), mode.Steps.Count) + 1;
                var call = NewCall(runId, modeName, newStep, step, step.Instructions, new BuiltPrompt(prompt, null), meta) with
                {
                    History = codex ? null : [new ChatMessage(ChatRole.User, originalPrompt), new ChatMessage(ChatRole.Assistant, previous)],
                    FollowUpOf = followUp.Step,
                    OmitReasoning = original.ReasoningEffort is null,
                    FollowUpRequests = [.. requested.Select(q => q.Id)],
                    FollowUpSkipped = skipped.Count > 0 ? skipped : null,
                };
                result = await runner.RunStepAsync(call, ct);
            }
            finally
            {
                ReviewWorkFolder.TryDelete(folder);
            }

            var notes = new List<string>(folderNotes);
            // 보충 응답은 원래 지적을 다시 쓴 전체본이다 → 원래 단계와 겹치는 지적을 보이고, 판정 기준을 알린다 (같은 지적의 이중 채택 방지).
            if (result.Structured is { Parsed: true } fresh && original.Structured is { Parsed: true } before)
                notes.AddRange(FindingOverlap.Lines([.. before.Findings, .. fresh.Findings]));
            notes.Add($"(보충 재질문: {followUp.Step}단계 → {newStep}단계 · 보충한 요청 {string.Join(", ", requested.Select(q => q.Id))}" +
                      (skipped.Count > 0 ? $" · 보내지 않은 요청 {string.Join(", ", skipped)}" : "") + ")");
            notes.Add($"(판정은 {newStep}단계 지적 기준 — {followUp.Step}단계의 같은 지적은 duplicate로. record_verdicts에 보충한 요청은 supplied" +
                      (skipped.Count > 0 ? ", 보내지 않은 요청은 이유와 함께 declined·deferred로 남기고 사용자에게 알린다)" : ")"));
            // 시스템 프롬프트를 지금 설정으로 다시 조립했으므로 원래 호출과 다르면 알린다 (역할 프롬프트·지침·모델별 덧붙임이 그 사이 바뀜).
            var rec = CallLog.ReadAll(runner.LogPath).LastOrDefault(r => r.RunId == runId && r.Step == newStep);
            if (original.Provenance?.InstructionsSha256 is { } was && rec?.Provenance?.InstructionsSha256 is { } now && was != now)
                notes.Add(original.Provenance?.Append?.Sha256 != rec.Provenance?.Append?.Sha256
                    ? "(주의: 시스템 프롬프트가 원래 실행 때와 다르다 — 그 사이 모델별 덧붙임이 바뀌었다)"
                    : "(주의: 시스템 프롬프트가 원래 실행 때와 다르다 — 그 사이 역할 프롬프트·지침이 바뀌었다)");
            return ResultFormatter.Format(runId, [result], returnAll: true, string.Join("\n", notes));
        }
        finally
        {
            _followUpsInFlight.TryRemove(runId, out _);
        }
    }

    /// <summary>진행 중인 followUp의 runId (동시 호출 예약).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _followUpsInFlight = new(StringComparer.Ordinal);

    /// <summary>
    /// --golden run의 실행 전 확인: 보낼 역할·에이전트·모델. 외부 호출 없음.
    /// 실행 때와 같은 검사(모드·에이전트·구조화 출력·입력 상한)를 해서, 통과하면 실행도 설정 이유로는 거절되지 않는다.
    /// Guidelines는 이 단계에 지침이 붙는지 (골든 실행이 지침 없이 도는 것을 실행 전에 알리려고).
    /// </summary>
    public ((string Role, string Agent, string Model, GuidelinesProvenance Guidelines, string? Effort, string? AppendSha256)? Step, string? Error) PreviewFixedPrompt(
        string modeName, IReadOnlyList<string>? agentOverrides, int promptLength, bool withoutGuidelines = false, IReadOnlyList<string>? reasoningOverrides = null)
    {
        var (plan, error) = PlanFixedPrompt(modeName, agentOverrides, promptLength, withoutGuidelines, reasoningOverrides);
        if (error is not null) return (null, error);
        var s = plan!.Steps[0];
        return ((s.Def.Role, s.Agent.Name, s.Agent.Model, s.Guidelines, s.EffortName, s.Append?.Sha256), null);
    }

    /// <summary>RunFixedPromptAsync가 지침이 실행 전 확인과 달라 호출하지 않았을 때 오류 문구의 머리.</summary>
    public const string GuidelinesChanged = "[지침이 실행 전 확인과 다름]";

    private static string Describe(GuidelinesProvenance g) =>
        g.Attached ? $"붙음 {g.Path} (sha256 {g.Sha256?[..Math.Min(12, g.Sha256.Length)]})" : $"없음 ({g.Reason})";

    /// <summary>지침 읽기. 테스트가 바꿔 끼운다 (기본 로더는 환경 변수·현재 폴더까지 찾아 테스트 결과가 PC 환경에 따라 달라지므로).</summary>
    internal Func<OrchestrationOptions, GuidelinesLoader.Result> LoadGuidelines { get; set; } = GuidelinesLoader.Load;

    /// <summary>호출 기록 파일 (골든 결과에 provenance를 붙일 때 같은 파일을 읽도록).</summary>
    public string LogPath => runner.LogPath;

    /// <summary>
    /// 점수는 한 단계의 구조화 지적으로 매기므로 단계가 하나이고 Output이 있는 모드만 받는다 (없으면 비용을 쓰고도 채점하지 못함).
    /// 입력 상한(MaxInputChars)은 run_mode와 같다.
    /// </summary>
    private (PreparedPlan? Plan, string? Error) PlanFixedPrompt(string modeName, IReadOnlyList<string>? agentOverrides, int promptLength,
        bool withoutGuidelines = false, IReadOnlyList<string>? reasoningOverrides = null)
    {
        ModeStore.Loaded loaded;
        try { loaded = store.Load(); }
        catch (ModeConfigException ex) { return (null, $"[모드 설정 오류] {ex.Message}"); }

        if (!loaded.File.Modes.TryGetValue(modeName, out var mode))
            return (null, UnknownMode(modeName, loaded));
        if (mode.Steps.Count != 1 || mode.Flow == ModeFlow.Debate)
            return (null, $"[모드 '{modeName}'] 골든 실행은 단계가 하나인 모드만 됩니다 (지금 {mode.Steps.Count}단계, {mode.Flow}).");
        // run_mode가 거절할 연결 설정이면 여기서도 거절한다 (실행 전 확인이 실제 실행과 같은 검사를 하도록).
        if (ModeGraph.Resolve(mode).Error is { } graphError)
            return (null, $"[모드 '{modeName}'] {graphError}");

        var maxChars = mode.MaxInputChars ?? Options.Budget.MaxInputChars;
        if (maxChars > 0 && promptLength > maxChars)
            return (null, $"[입력이 너무 깁니다] {promptLength:N0}자 / 상한 {maxChars:N0}자 (모드 '{modeName}').");

        var (plan, error) = BuildPlan(loaded, modeName, mode, agentOverrides, withoutGuidelines, reasoningOverrides);
        if (error is not null) return (null, error);
        if (plan!.Steps[0].Output is null)
            return (null, $"[모드 '{modeName}'] 역할 '{plan.Steps[0].Def.Role}'에 구조화 출력(Output)이 없어 채점할 수 없습니다.");
        if (FixedCodexWithoutEvidence(modeName, plan) is { } codexError) return (null, codexError);
        return (plan, null);
    }

    /// <summary>
    /// 골든 고정 실행은 작업 폴더 없이 부른다 — codex-cli는 그때 빈 폴더 + 자료 도구(셸 끔)로만 돈다 (제공사도 막는다).
    /// 실행 전 확인에서 같은 이유로 거절해 사례를 차례로 돌다 실패 기록만 쌓이지 않게 한다.
    /// </summary>
    private static string? FixedCodexWithoutEvidence(string modeName, PreparedPlan plan) =>
        plan.Steps.FirstOrDefault(p => string.Equals(p.Agent.ProviderOptions?.Type, CodexCliProvider.TypeName, StringComparison.OrdinalIgnoreCase)
                                       && p.Agent.ProviderOptions?.CodexEvidenceTools != true) is { } s
            ? $"[모드 '{modeName}'] {s.Def.Role}@{s.Agent.Name}: 골든 고정 실행의 codex-cli는 제공사 CodexEvidenceTools=true가 필요합니다 (작업 폴더 없이 셸을 켠 채 돌지 않게)."
            : null;

    /// <summary>실행 계획의 한 단계. Guidelines는 이 단계 역할에 지침을 붙였는지 (기록용).</summary>
    private sealed record PlannedStep(StepDefinition Def, AgentEntry Agent, string Instructions, GuidelinesProvenance Guidelines, PromptCacheMode? PromptCache, FindingFormat? Output)
    {
        /// <summary>이번 실행의 추론 강도 덮어쓰기. null이면 에이전트 설정.</summary>
        public ReasoningEffort? Reasoning { get; init; }

        /// <summary>붙인 모델별 덧붙임. 없으면 null.</summary>
        public PromptAppendLoader.Result? Append { get; init; }

        /// <summary>역할의 출력 형식 절 개수 (응답 검사기용). 없으면 null.</summary>
        public int? OutputSections { get; init; }

        /// <summary>실제로 보낼 추론 강도 이름 (표시용). null이면 보내지 않음.</summary>
        public string? EffortName => (Reasoning ?? Agent.Reasoning) is { } e ? AgentSettings.EffortName(e) : null;
    }

    /// <summary>
    /// 단계 호출. 실행 단위 Provenance에 이 단계의 지침 · 덧붙임 표시를 얹는다 (Instructions 해시는 AgentRunner가 보낼 문자열로 계산).
    /// 모델별 덧붙임은 여기서 시스템 프롬프트 맨 끝에 붙인다 — 흐름별 규칙(토론 규칙 등)이 붙은 뒤.
    /// </summary>
    private StepCall NewCall(string runId, string mode, int step, PlannedStep p, string instructions, BuiltPrompt prompt, CallMeta meta) =>
        new(runId, mode, step, p.Def.Role, p.Agent, instructions + (p.Append?.Text ?? ""), prompt.Text,
            meta with { Provenance = (meta.Provenance ?? new CallProvenance()) with { Guidelines = p.Guidelines, Append = p.Append?.Provenance } })
        {
            Checks = Options.ResponseChecks,
            ContextPrefix = prompt.ContextPrefix,
            ModePromptCache = p.PromptCache,
            Images = prompt.Images,
            WebSearch = p.Def.WebSearch,
            Output = p.Output,
            OutputSections = p.OutputSections,
            ReasoningOverride = p.Reasoning,
        };

    /// <summary>사용자 input과 서버가 읽은 첨부 자료·이미지. 프롬프트에서는 첨부가 먼저 온다.</summary>
    private sealed record PromptInput(string Request, string Context, IReadOnlyList<AttachedImage> Images);

    /// <summary>한 단계가 받는 입력과 호출 정보 (섞인 모드에서 단계마다 다르다 — API 단계에는 작업 폴더를 싣지 않는다).</summary>
    private sealed record StepMaterial(PromptInput Input, CallMeta Meta);

    /// <summary>보낼 프롬프트. ContextPrefix는 Text의 앞부분(첨부 자료)이고 없으면 null. Images는 입력을 받는 단계에만 (없으면 null).</summary>
    private sealed record BuiltPrompt(string Text, string? ContextPrefix, IReadOnlyList<AttachedImage>? Images = null);

    /// <summary>
    /// 순차 · 동시 · Graph 모드의 실행. 단계마다 작업 하나를 만들고, 기다릴 단계(<see cref="GraphNode.WaitFor"/>)가 끝난 뒤 호출한다 —
    /// 서로 기다리지 않는 단계는 동시에 돈다. WaitFor는 앞 번호만 가리키므로 차례로 만들면 기다릴 작업이 이미 있다.
    /// 기다린 단계가 실패했거나 실행되지 않았으면 그 단계도 호출하지 않는다 (앞 결과 없이는 의미가 없으므로 토큰을 쓰지 않는다).
    /// </summary>
    /// <param name="tool">호출 기록의 Tool (골든 crash 실행이면 "golden"). null이면 run_mode.</param>
    /// <param name="materials">단계(plan 차례)마다의 입력 · 호출 정보.</param>
    /// <returns>실행한 단계의 결과(단계 번호 차례)와 실행하지 않은 단계 번호.</returns>
    private async Task<(List<StepResult> Results, List<int> Skipped)> RunGraphAsync(
        string runId, string mode, List<PlannedStep> plan, IReadOnlyList<GraphNode> nodes,
        IReadOnlyList<StepMaterial> materials, CancellationToken ct, string? tool = null)
    {
        var tasks = new Task<StepResult?>[plan.Count];
        for (var i = 0; i < plan.Count; i++) tasks[i] = RunNodeAsync(i);
        var done = await Task.WhenAll(tasks);

        return ([.. done.OfType<StepResult>()], [.. nodes.Where(n => done[n.Step - 1] is null).Select(n => n.Step)]);

        async Task<StepResult?> RunNodeAsync(int index)
        {
            var node = nodes[index];
            var waited = await Task.WhenAll(node.WaitFor.Select(s => tasks[s - 1]));
            if (waited.Any(r => r is not { Success: true })) return null;

            // Sees는 WaitFor 안에 있으므로 그 작업은 이미 끝났다.
            var p = plan[index];
            var (input, meta) = materials[index];
            var prompt = BuildPrompt(input, [.. node.Sees.Select(s => tasks[s - 1].Result!)], node.SeesInput);
            return await runner.RunStepAsync(NewCall(runId, mode, node.Step, p, p.Instructions, prompt, meta) with { Tool = tool }, ct);
        }
    }

    /// <param name="materials">단계(plan 차례)마다의 입력 · 호출 정보.</param>
    private async Task<(List<StepResult> Results, string? Note)> RunDebateAsync(
        string runId, string mode, ModeDefinition def,
        List<PlannedStep> plan,
        IReadOnlyList<StepMaterial> materials, CancellationToken ct)
    {
        var rounds = Math.Clamp(def.MaxRounds ?? 2, 1, ModeDefinition.MaxRoundsHardCap);
        var window = Math.Max(1, def.HistoryWindow);
        var turns = new List<StepResult>();
        var step = 0;
        string? note = null;

        for (var round = 1; round <= rounds && note is null; round++)
        {
            for (var i = 0; i < 2; i++)
            {
                var (p, (input, meta)) = (plan[i], materials[i]);
                var prompt = BuildDebatePrompt(input, turns.TakeLast(window), round, rounds);
                var result = await runner.RunStepAsync(NewCall(runId, mode, ++step, p, p.Instructions + Prompts.DebateRules, prompt, meta), ct);
                turns.Add(result);

                if (!result.Success) return (turns, $"(턴 {step}에서 실패해 토론 중단)");
                if (EndsWithAgreement(result.Text))
                {
                    note = $"({round}/{rounds}회차 {p.Def.Role}의 [합의]로 조기 종료)";
                    break;
                }
            }
        }

        if (plan.Count == 3)
        {
            // 판정자는 토론 전체를 본다 (회차 상한이 있으므로 분량도 상한이 있다).
            var (judge, (input, meta)) = (plan[2], materials[2]);
            var judgePrompt = BuildDebatePrompt(input, turns, round: 0, rounds: rounds);
            var verdict = await runner.RunStepAsync(NewCall(runId, mode, ++step, judge, judge.Instructions, judgePrompt, meta), ct);
            turns.Add(verdict);
        }

        return (turns, note);
    }

    private static bool EndsWithAgreement(string text)
    {
        var lastLine = text.TrimEnd().Split('\n').LastOrDefault() ?? "";
        return lastLine.Contains(Prompts.AgreementMarker, StringComparison.Ordinal);
    }

    /// <summary>round=0이면 판정자용 (회차 안내 없음).</summary>
    private static BuiltPrompt BuildDebatePrompt(PromptInput input, IEnumerable<StepResult> history, int round, int rounds)
    {
        var sb = new StringBuilder();
        var prefix = AppendContext(sb, input);
        sb.AppendLine("## 요청").AppendLine(input.Request).AppendLine();

        var list = history.ToList();
        if (list.Count > 0)
        {
            sb.AppendLine(round == 0 ? "## 토론 기록 (전체)" : "## 토론 기록 (최근)");
            foreach (var t in list)
                sb.AppendLine($"### 턴 {t.Step} · {t.Role}").AppendLine(t.Text).AppendLine();
        }

        if (round > 0)
            sb.AppendLine($"(현재 {round}/{rounds}회차{(round == rounds ? " — 마지막 회차" : "")})");

        return new BuiltPrompt(sb.ToString().TrimEnd(), prefix, ImagesOf(input));
    }

    private static IReadOnlyList<AttachedImage>? ImagesOf(PromptInput input) => input.Images.Count > 0 ? input.Images : null;

    /// <summary>첨부 자료가 있으면 맨 앞에 쓰고 그 부분(뒤 빈 줄 포함)을 돌려준다. 뒤에 항상 "## 요청"이 오므로 TrimEnd에 잘리지 않는다.</summary>
    private static string? AppendContext(StringBuilder sb, PromptInput input)
    {
        var context = input.Context.Trim();
        if (context.Length == 0) return null;
        sb.AppendLine(context).AppendLine();
        return sb.ToString();
    }

    /// <param name="prior">"앞 단계 결과"에 넣을 결과 (단계 번호 차례).</param>
    /// <param name="includeInput">요청과 첨부를 넣는지.</param>
    private static BuiltPrompt BuildPrompt(PromptInput input, IReadOnlyList<StepResult> prior, bool includeInput)
    {
        var sb = new StringBuilder();
        string? prefix = null;
        if (includeInput)
        {
            prefix = AppendContext(sb, input);
            sb.AppendLine("## 요청").AppendLine(input.Request).AppendLine();
        }

        if (prior.Count > 0)
        {
            sb.AppendLine("## 앞 단계 결과");
            foreach (var r in prior)
                sb.AppendLine($"### {r.Step}. {r.Role}").AppendLine(r.Text).AppendLine();
        }

        return new BuiltPrompt(sb.ToString().TrimEnd(), prefix, includeInput ? ImagesOf(input) : null);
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

    /// <summary>"from=to" 목록을 검증된 사전으로. 오류면 메시지 (실행 전이라 토큰 0).</summary>
    private (Dictionary<string, string> Map, string? Error) ParseOverrides(IReadOnlyList<string>? overrides, ModeDefinition mode)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (overrides is null) return (map, null);

        var used = mode.Steps.Select(s => s.Agent).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in overrides.Where(o => !string.IsNullOrWhiteSpace(o)))
        {
            var parts = raw.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
                return (map, $"에이전트 교체 형식 오류 '{raw}' — 'from=to' 또는 '*=to'");
            if (parts[0] != "*" && !used.Contains(parts[0]))
                return (map, $"이 모드는 '{parts[0]}'을(를) 쓰지 않습니다. 사용 중: {string.Join(", ", used)}");
            if (!catalog.TryGet(parts[1], out _))
                return (map, $"교체 대상 '{parts[1]}' 사용 불가: {catalog.WhyUnavailable(parts[1])}");
            map[parts[0]] = parts[1];
        }
        // 단계마다 다른 에이전트를 쓰는 모드(*_high 비교 · 단계별 분담)에 '*'를 쓰면 모든 단계가 한 모델이 된다 — 바꿀 에이전트만 지정하게 한다
        if (map.ContainsKey("*") && used.Count > 1)
            return (map, $"'*=…'은 단계마다 다른 에이전트({used.Count}개)를 쓰는 모드에서 쓸 수 없습니다 (모든 단계가 한 모델이 되어 모델 비교 · 단계별 분담이 사라짐). " +
                         $"바꿀 에이전트만 'from=to'로 지정하세요. 사용 중: {string.Join(", ", used)}");
        return (map, null);
    }

    /// <summary>추론 강도 덮어쓰기 해석. 에이전트 이름은 교체 뒤 이름이어야 한다 (실제로 호출되는 에이전트 기준).</summary>
    private static (Dictionary<string, ReasoningEffort> Map, string? Error) ParseReasoningOverrides(IReadOnlyList<string>? overrides, List<PlannedStep> plan)
    {
        var map = new Dictionary<string, ReasoningEffort>(StringComparer.OrdinalIgnoreCase);
        if (overrides is null) return (map, null);

        var used = plan.Select(p => p.Agent.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in overrides.Where(o => !string.IsNullOrWhiteSpace(o)))
        {
            var parts = raw.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
                return (map, $"추론 강도 형식 오류 '{raw}' — '에이전트=강도' 또는 '*=강도'");
            if (parts[0] != "*" && !used.Contains(parts[0]))
                return (map, $"이번 실행은 '{parts[0]}'을(를) 쓰지 않습니다 (agents 교체 뒤 이름). 사용 중: {string.Join(", ", used)}");
            var (effort, error) = AgentSettings.ParseEffort(parts[1]);
            if (error is not null) return (map, error);
            if (!map.TryAdd(parts[0], effort!.Value))
                return (map, $"추론 강도 '{parts[0]}'이(가) 두 번 왔습니다. 하나만 남기세요.");
        }
        // 실제로 적용될 값으로 검사한다 (이름이 '*'보다 앞섬 — 적용 규칙과 같음): '*=max'에 API 에이전트만 따로 낮춘 조합은 통과.
        foreach (var step in plan)
            if ((map.TryGetValue(step.Agent.Name, out var applied) || map.TryGetValue("*", out applied))
                && AgentSettings.EffortProviderError(step.Agent.ProviderOptions?.Type, applied) is { } providerError)
                return (map, $"'{step.Agent.Name}': {providerError}");
        return (map, null);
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

    /// <summary>모르는 모드 이름. 예전 이름이면 새 이름을 알려 준다 (예전 이름으로 실행하지는 않는다 — ModeNames).</summary>
    private static string UnknownMode(string modeName, ModeStore.Loaded loaded)
    {
        if (ModeNames.RenamedHint(modeName) is { } hint)
            return $"[알 수 없는 모드 '{modeName}'] {hint} 새 이름으로 다시 호출하세요.";
        // modes.json이 아직 예전 이름 키를 쓰면 새 이름이 없다 → 원인을 알려 준다.
        if (StaleModeKeys(loaded).FirstOrDefault(k => string.Equals(ModeNames.Normalize(k), modeName, StringComparison.OrdinalIgnoreCase)) is { } stale)
            return $"[알 수 없는 모드 '{modeName}'] modes.json({loaded.Path})에 예전 이름 '{stale}'로 남아 있습니다. 키를 '{modeName}'(으)로 바꾸세요.";
        return $"[알 수 없는 모드 '{modeName}'] 사용 가능: {string.Join(", ", loaded.File.Modes.Keys)}";
    }

    /// <summary>modes.json에 남은 예전 이름 키 (ModeNames.Renamed). 그 키는 실행되지만 기록은 새 이름으로 읽혀 followUp이 어긋난다.</summary>
    private static IEnumerable<string> StaleModeKeys(ModeStore.Loaded loaded) =>
        loaded.File.Modes.Keys.Where(k => ModeNames.Renamed.ContainsKey(k));

    /// <summary>list_modes용 요약. 짧게 유지할수록 Claude 쪽 토큰 절약.</summary>
    public string Describe()
    {
        ModeStore.Loaded loaded;
        try { loaded = store.Load(); }
        catch (ModeConfigException ex) { return $"[모드 설정 오류] {ex.Message}"; }

        var sb = new StringBuilder();
        if (catalog.ReloadError is { } reloadError)
            sb.AppendLine($"[주의] appsettings.json 다시 읽기 실패, 이전 설정으로 동작 중: {reloadError}");
        foreach (var (name, mode) in loaded.File.Modes)
        {
            // Graph는 단계를 ", "로 잇고, 요청만 보는 단계가 아니면 보는 것을 붙인다 (예: Judge@x←요청·1·2).
            var arrow = mode.Flow switch { ModeFlow.Concurrent => " | ", ModeFlow.Debate => " ⇄ ", ModeFlow.Graph => ", ", _ => " → " };
            var (nodes, graphError) = ModeGraph.Resolve(mode);
            var steps = string.Join(arrow, mode.Steps.Select((s, i) =>
                (catalog.TryGet(s.Agent, out _) ? $"{s.Role}@{s.Agent}" : $"{s.Role}@{s.Agent}(사용불가)")
                + (mode.Flow == ModeFlow.Graph && nodes is not null ? SeesSuffix(nodes[i]) : "")));
            var rounds = mode.Flow == ModeFlow.Debate ? $" 최대 {Math.Clamp(mode.MaxRounds ?? 2, 1, ModeDefinition.MaxRoundsHardCap)}회차" : "";
            var ownReview = mode.RequireOwnReview ? " [ownReview 필수]" : "";
            var problem = graphError is null ? "" : $" (설정 오류: {graphError})";
            sb.AppendLine($"- {name}: {mode.Description} [{steps}]{rounds}{ownReview}{problem}");
        }
        if (sb.Length == 0) return "정의된 모드가 없습니다.";

        if (StaleModeKeys(loaded).ToList() is { Count: > 0 } stale)
            sb.AppendLine($"[주의] modes.json에 예전 모드 이름이 남아 있습니다: {string.Join(", ", stale.Select(k => $"{k}→{ModeNames.Normalize(k)}"))}. 키를 새 이름으로 바꾸세요 (기록은 새 이름으로 읽혀 followUp이 어긋남).");

        // run_mode의 agents 교체에 쓸 수 있는 이름 목록 (짧게)
        sb.AppendLine("에이전트: " + string.Join(", ", catalog.Agents.Select(a => $"{a.Name}({a.Model}{(a.Reasoning is { } e ? $", 추론 {AgentSettings.EffortName(e)}" : "")})")));

        // 모델별 덧붙임이 붙는 (역할, 에이전트) — 본문이 있는 것만, 어느 폴더에서 읽는지와 함께.
        // 설정 폴더 오류는 실행이 거절되므로 그 이유를, 설정이 비었는데 modes.json 옆 폴더도 없으면 원본을 못 읽고 있다는 것을 보인다
        // (원본은 저장소 project-files/prompts — 빈 설정이면 실수 목록을 적어도 조용히 반영되지 않는다, /self-review 2026-10-27 C2).
        var (appendRoot, appendRootError) = PromptAppendLoader.ResolveRoot(Options.PromptsPath, AppContext.BaseDirectory, loaded.Path);
        var besideModes = string.IsNullOrWhiteSpace(Options.PromptsPath);
        var appendSource = besideModes ? "modes.json 옆" : "설정 PromptsPath";
        if (appendRootError is not null)
            sb.AppendLine($"모델별 덧붙임: 폴더 오류 — {appendRootError}");
        else if (besideModes && !Directory.Exists(appendRoot))
            sb.AppendLine("모델별 덧붙임: 없음 — 설정 Orchestration:PromptsPath가 비어 있고 modes.json 옆 prompts 폴더도 없습니다 (원본은 HB_Orchestration project-files/prompts).");
        else if (PromptAppendLoader.List(appendRoot!) is { Count: > 0 } appends)
            sb.AppendLine($"모델별 덧붙임({appendSource}): " + string.Join(", ", appends));

        // context의 "@이름/…"에 쓸 추가 루트. 등록이 있을 때만, 경로 없이 이름만 (비어 있으면 출력이 이전과 같다).
        // 잘못된 항목은 경고로만 알리고, 그 루트를 참조한 호출만 거절된다.
        var roots = Options.Context.ExtraRoots;
        if (roots.Count > 0)
        {
            sb.AppendLine("추가 루트(context 읽기 전용): " + string.Join(", ", roots.Keys.Select(k => "@" + k)));
            foreach (var (name, path) in roots)
                if (ContextLoader.ExtraRootProblem(name, path) is { } problem)
                    sb.AppendLine($"[주의] ExtraRoots '{name}': {problem} 이 루트를 쓰는 context만 거절됩니다.");
        }

        // /work-order가 지시서를 남길 폴더. 값이 있을 때만 (비어 있으면 출력이 이전과 같다).
        // 서버는 이 폴더에 쓰지 않는다 — 지휘자가 직접 쓴다.
        var workOrders = Options.WorkOrders.Folder;
        if (!string.IsNullOrWhiteSpace(workOrders))
        {
            sb.AppendLine(WorkOrdersOptions.FolderProblem(workOrders) is { } folderProblem
                ? $"[주의] WorkOrders.Folder '{workOrders}': {folderProblem} /work-order는 기본 폴더를 씁니다."
                : $"지시서 폴더: {WorkOrdersOptions.Normalize(workOrders)}");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>list_modes의 Graph 단계 꼬리: 보는 것이 요청뿐이면 빈 글, 아니면 "←요청·1·2".</summary>
    private static string SeesSuffix(GraphNode node) =>
        node.SeesInput && node.Sees.Count == 0 ? ""
        : "←" + string.Join("·", (node.SeesInput ? new[] { "요청" } : []).Concat(node.Sees.Select(s => s.ToString())));

    /// <summary>server_info용: publish 후 새 서버가 떴는지, 설정이 언제 읽혔는지 확인.</summary>
    public string ServerInfo()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"서버 빌드: {(sessions.ServerBuild?.ToString("yyyy-MM-dd HH:mm:ss") ?? "알 수 없음")}");
        sb.AppendLine($"PID: {sessions.Pid} (시작 {sessions.StartedAt:yyyy-MM-dd HH:mm:ss})");
        sb.AppendLine($"설정 읽은 시각: {catalog.LoadedAt:yyyy-MM-dd HH:mm:ss} · 사용 가능 에이전트 {catalog.Agents.Count}개");
        if (catalog.ReloadError is { } err) sb.AppendLine($"설정 재로드 실패: {err}");
        var modes = store.Resolve();
        sb.AppendLine(modes.Path is { } modesPath ? $"modes.json: {modesPath} ({ModesPathResolver.Label(modes.Source)})" : $"modes.json: 없음 — {modes.Error}");
        return sb.ToString().TrimEnd();
    }
}
