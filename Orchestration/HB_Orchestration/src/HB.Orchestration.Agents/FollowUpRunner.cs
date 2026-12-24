using System.ComponentModel;
using System.Text;
using HB.Orchestration.Shared;
using Microsoft.Extensions.AI;

namespace HB.Orchestration.Agents;

/// <summary>run_mode followUp: 앞 실행의 자료 요청에 보충 자료를 붙여 같은 에이전트에게 1회 다시 묻는다. MCP 스키마에 그대로 나간다.</summary>
public sealed record FollowUpRequest(
    [property: Description("보충할 실행의 runId")] string RunId,
    [property: Description("자료 요청을 낸 단계 번호 (결과의 '### N.')")] int Step,
    [property: Description("보충하는 요청 ID들 (예: 1-N1). 보내지 않은 요청은 결과에 표시된다")] string[] Requests);

/// <summary>자료 보충 재질문 (run_mode followUp).</summary>
public sealed class FollowUpRunner(ModeStore store, AgentCatalog catalog, ModePlanner planner, AgentRunner runner)
{
    private OrchestrationOptions Options => catalog.Options;

    private const string WorkNoFollowUp = "work_main 결과에는 followUp을 쓸 수 없습니다 — 더 시킬 일은 새 work_main으로.";

    /// <summary>modes.json에서 그 모드가 작업 모드인지. 읽기 실패 · 없는 모드면 false (뒤 검사가 그 오류를 돌려준다).</summary>
    private bool IsWorkMode(string modeName)
    {
        try { return store.Load().File.Modes.TryGetValue(modeName, out var mode) && mode.Work; }
        catch (ModeConfigException) { return false; }
    }

    /// <summary>
    /// 자료 보충 재질문 (run_mode followUp): 원래 단계의 에이전트에게
    /// [원래 프롬프트, 원래 응답]을 앞 대화로 두고 지휘자가 찾은 보충 자료(context + input)를 이어 보낸다.
    /// - 같은 runId에 성공한 보충 1회만 (실패·취소는 다시 할 수 있음, 동시 호출은 예약으로 막음). reason은 필수, ownReview는 받지 않는다.
    /// - 결과는 같은 runId의 새 단계 번호로 남는다 (지적·요청 ID와 save_result가 원래 응답과 섞이지 않게).
    /// - 보충하지 않은 요청은 결과 끝과 기록(FollowUpSkipped)에 남는다 — 지휘자는 그 이유를 사용자에게 알린다.
    /// </summary>
    public async Task<string> RunAsync(
        string modeName, FollowUpRequest followUp, string input, IReadOnlyList<string>? files,
        IReadOnlyList<ContextRange>? context, string? reason, CancellationToken ct)
    {
        const string Fail = "[followUp 불가] ";
        // 작업 모드는 실제 폴더에 쓴 실행이라 보충 재질문으로 다시 돌리지 않는다 (요청한 모드 · 원래 실행의 에이전트 둘 다 본다 — 아래).
        if (IsWorkMode(modeName)) return Fail + WorkNoFollowUp;
        using var running = runner.MarkRun(modeName, null);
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
            // 합친 모드의 옛 이름으로 남은 실행은 새 이름으로도, 옛 이름으로도 이어 부를 수 있다.
            if (!string.Equals(planner.CurrentName(original.Mode), planner.CurrentName(modeName), StringComparison.OrdinalIgnoreCase))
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

            var (found, findError) = planner.FindForStep(modeName, original.Role ?? "", followUp.Step);
            if (findError is not null) return findError;
            var (loaded, mode) = (found!.Loaded, found.Mode);
            modeName = found.Name;
            if (mode.Flow == ModeFlow.Debate) return Fail + "Debate 모드는 보충 재질문을 하지 않습니다 (턴 번호가 단계와 다름).";
            if (followUp.Step < 1 || followUp.Step > mode.Steps.Count || !string.Equals(mode.Steps[followUp.Step - 1].Role, original.Role, StringComparison.OrdinalIgnoreCase))
                return Fail + $"modes.json의 {followUp.Step}단계가 원래 실행의 역할('{original.Role}')과 다릅니다.";
            // 그 단계 하나만, 원래 실행의 에이전트로 계획한다 (다른 단계·기본 에이전트가 지금 쓸 수 없어도 막히지 않게).
            var single = new ModeDefinition { Flow = ModeFlow.Sequential, Steps = [mode.Steps[followUp.Step - 1]], RequireContext = mode.RequireContext };
            // 추론 강도도 원래 호출 값을 그대로 쓴다 (그 사이 설정이 바뀌어도 같은 조건으로 보충한다).
            // 원래 보내지 않았으면(이 기능 이전 기록 포함) 이번에도 보내지 않는다 — 아래 OmitReasoning.
            var (plan, planError) = planner.Build(loaded, modeName, single, original.Agent is { } a ? [$"*={a}"] : null,
                reasoningOverrides: original.ReasoningEffort is { } effort ? [$"*={effort}"] : null);
            if (planError is not null) return planError;
            var step = plan!.Steps[0];
            // 호출해 봐야 제공사가 거절해 실패 기록만 남는다 — 앞에서 돌려준다.
            var type = step.Agent.ProviderOptions?.Type;
            if (StepRouting.NoFollowUpHint(type) is { } hint) return Fail + hint;
            var codex = StepRouting.UsesWorkFolder(type);
            // codex-cli: 앞 기록을 한 user 글로 합쳐 새로 부른다. 보충 자료는 원래 단계의 자료 방식대로 (저장소 방식이고 보충 context가 있으면 새 저장소 사본 + 주목 범위, 아니면 빈 폴더 + 본문).
            var kind = StepKind.Prompt;
            if (codex)
            {
                // 원래 실행 뒤 modes.json의 연결이 깨졌으면 그 오류를 돌려준다.
                var (followNodes, graphError) = ModeGraph.Resolve(mode);
                if (graphError is not null) return $"[모드 '{modeName}'] {graphError}";
                kind = StepRouting.KindOf(step, followNodes![followUp.Step - 1].SeesInput, context is { Count: > 0 });
                // 일반 실행과 같은 한도 소진 대기 (대체 에이전트는 쓰지 않는다 — 같은 에이전트에게 다시 묻는 호출).
                if (CliQuota.Recent([step.Agent.Provider], runner.LogPath, CliQuota.Hold, DateTimeOffset.Now) is { } quotaAt)
                    return CliQuota.Refusal(quotaAt);
                if (kind == StepKind.CodexEmpty && step.Agent.ProviderOptions?.CodexEvidenceTools != true)
                    return Fail + "빈 작업 폴더 codex-cli 호출은 제공사 CodexEvidenceTools=true가 필요합니다 (셸을 끈 실행만 허용).";
            }

            var maxChars = planner.MaxInputChars(mode);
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
                var meta = new CallMeta(files, attached.Sources) { ContextRoots = attached.Roots, Reason = reason, Provenance = planner.Provenance(plan) };
                if (kind == StepKind.CodexRepo)
                {
                    var made = await Task.Run(() => ReviewWorkFolder.Prepare(ReviewWorkFolder.BaseFor(runner.LogPath), context, Options.Context, Environment.CurrentDirectory, ct,
                        folderNotes.Add), ct);
                    if (made.Error is not null) return $"[첨부 코드 오류] {made.Error}";
                    folder = made.Folder;
                    supplement = made.Focus!.Trim();
                    meta = meta with { WorkFolder = folder, EvidenceSource = made.RepoCopied ? StepRouting.EvidenceSourceFor(Options.Context, Environment.CurrentDirectory, context!) : null };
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
                var call = planner.NewCall(runId, modeName, newStep, step, step.Instructions, new BuiltPrompt(prompt, null), meta) with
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
                notes.Add(AppendShas(original) != AppendShas(rec)
                    ? "(주의: 시스템 프롬프트가 원래 실행 때와 다르다 — 그 사이 모델별 덧붙임이 바뀌었다)"
                    : "(주의: 시스템 프롬프트가 원래 실행 때와 다르다 — 그 사이 역할 프롬프트·지침이 바뀌었다)");
            return ResultFormatter.Format(runId, [result], returnAll: true, string.Join("\n", notes));
        }
        finally
        {
            _followUpsInFlight.TryRemove(runId, out _);
        }
    }

    private static (string?, string?) AppendShas(CallRecord r) => (r.Provenance?.AppendShared?.Sha256, r.Provenance?.Append?.Sha256);

    /// <summary>진행 중인 followUp의 runId (동시 호출 예약).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _followUpsInFlight = new(StringComparer.Ordinal);
}
