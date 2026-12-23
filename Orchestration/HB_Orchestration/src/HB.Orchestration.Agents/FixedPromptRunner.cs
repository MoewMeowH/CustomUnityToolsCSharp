using HB.Orchestration.Shared;

namespace HB.Orchestration.Agents;

/// <summary>골든 세트(--golden)의 실행 전 확인과 고정 프롬프트 실행. 시스템 프롬프트 · 에이전트는 run_mode와 같은 계획(<see cref="ModePlanner"/>)을 쓴다.</summary>
public sealed class FixedPromptRunner(ModePlanner planner, AgentCatalog catalog, AgentRunner runner)
{
    /// <summary>
    /// 실행 전 확인이 고른 에이전트 중 지금 부를 수 없는 것(agy를 켜지 않은 셸 등)이 있으면 그 이유. 없으면 null.
    /// run_mode는 시작 전에 거절하지만 고정 실행은 사례마다 따로 불러 그 검사를 거치지 않는다.
    /// </summary>
    public async Task<string?> WhyNotNowAsync(IEnumerable<string> agents, CancellationToken ct)
    {
        foreach (var name in agents.Distinct(StringComparer.OrdinalIgnoreCase))
            if (catalog.TryGet(name, out var agent) && await catalog.WhyNotNowAsync(agent, ct) is { } notNow)
                return $"[지금 쓸 수 없는 에이전트] {name}: {notNow}";
        return null;
    }

    /// <summary>
    /// 골든 세트 실행 (--golden run): 고정된 프롬프트 원문을 run_mode와 같은 시스템 프롬프트·에이전트로 보낸다.
    /// ownReview·context 첨부는 쓰지 않는다 (첨부는 프롬프트 원문에 이미 들어 있음).
    /// 호출 기록의 Tool은 <paramref name="tool"/>, Mode는 원래 모드 이름이다.
    /// </summary>
    /// <param name="expectedGuidelines">실행 전 확인 때의 지침. 주면 호출 직전에 다시 읽은 지침(붙음 여부·해시)과 비교해 다르면 호출하지 않는다
    /// (사례를 차례로 도는 수 분 사이에 지침 파일이 바뀌거나 사라지면 뒤쪽 사례가 말없이 다른 조건으로 돌지 않게).</param>
    public async Task<(string? RunId, StepResult? Result, ModeRunResult? Refusal)> RunAsync(
        string modeName, string prompt, IReadOnlyList<string>? agentOverrides, string tool, string reason, CancellationToken ct,
        bool withoutGuidelines = false, GuidelinesProvenance? expectedGuidelines = null, IReadOnlyList<string>? reasoningOverrides = null,
        string? expectedAppendSha256 = null, string? kind = null)
    {
        var (plan, error) = PlanPrompt(ref modeName, kind, agentOverrides, prompt.Length, withoutGuidelines, reasoningOverrides);
        if (error is not null) return (null, null, ModeRunResult.Refused(error));

        var now = plan!.Steps[0].Guidelines;
        if (expectedGuidelines is not null && (now.Attached != expectedGuidelines.Attached || now.Sha256 != expectedGuidelines.Sha256))
            return Changed($"실행 전 확인: {Describe(expectedGuidelines)} / 지금: {Describe(now)}");
        // 실행 전 확인을 줬으면(골든) 모델별 덧붙임도 같아야 한다 — 없음 → 없음 포함
        if (expectedGuidelines is not null && plan.Steps[0].Append?.Sha256 != expectedAppendSha256)
            return Changed($"모델별 덧붙임: 실행 전 확인 {expectedAppendSha256?[..12] ?? "없음"} / 지금 {plan.Steps[0].Append?.Sha256[..12] ?? "없음"}");

        var runId = Guid.NewGuid().ToString("N")[..10];
        var meta = new CallMeta(null, []) { Reason = reason, Provenance = planner.Provenance(plan!) };
        var step = plan!.Steps[0];
        var call = planner.NewCall(runId, modeName, 1, step, step.Instructions, new BuiltPrompt(prompt, null), meta) with { Tool = tool };
        return (runId, await runner.RunStepAsync(call, ct), null);

        static (string?, StepResult?, ModeRunResult?) Changed(string what) =>
            (null, null, new ModeRunResult($"[지침이 실행 전 확인과 다름] {what}", ModeFailure.GuidelinesChanged, null));
    }

    /// <summary>
    /// --golden run의 실행 전 확인: 보낼 역할·에이전트·모델. 외부 호출 없음.
    /// 실행 때와 같은 검사(모드·에이전트·구조화 출력·입력 상한)를 해서, 통과하면 실행도 설정 이유로는 거절되지 않는다.
    /// Guidelines는 이 단계에 지침이 붙는지 (골든 실행이 지침 없이 도는 것을 실행 전에 알리려고).
    /// </summary>
    public ((string Role, string Agent, string Model, GuidelinesProvenance Guidelines, string? Effort, string? AppendSha256)? Step, string? Error) PreviewPrompt(
        string modeName, IReadOnlyList<string>? agentOverrides, int promptLength, bool withoutGuidelines = false, IReadOnlyList<string>? reasoningOverrides = null,
        string? kind = null)
    {
        var (plan, error) = PlanPrompt(ref modeName, kind, agentOverrides, promptLength, withoutGuidelines, reasoningOverrides);
        if (error is not null) return (null, error);
        var s = plan!.Steps[0];
        return ((s.Def.Role, s.Agent.Name, s.Agent.Model, s.Guidelines, s.EffortName, s.Append?.Sha256), null);
    }

    private static string Describe(GuidelinesProvenance g) =>
        g.Attached ? $"붙음 {g.Path} (sha256 {g.Sha256?[..Math.Min(12, g.Sha256.Length)]})" : $"없음 ({g.Reason})";

    /// <summary>
    /// 점수는 한 단계의 구조화 지적으로 매기므로 단계가 하나이고 Output이 있는 모드만 받는다 (없으면 비용을 쓰고도 채점하지 못함).
    /// 입력 상한(MaxInputChars)은 run_mode와 같다. modeName은 실제로 도는 모드 이름으로 바뀐다 (합친 모드의 옛 이름 — 기록은 새 이름으로).
    /// </summary>
    private (PreparedPlan? Plan, string? Error) PlanPrompt(ref string modeName, string? kind, IReadOnlyList<string>? agentOverrides, int promptLength,
        bool withoutGuidelines = false, IReadOnlyList<string>? reasoningOverrides = null)
    {
        var (found, findError) = planner.Find(modeName, kind);
        if (findError is not null) return (null, findError);
        var (loaded, mode) = (found!.Loaded, found.Mode);
        modeName = found.Name;
        if (mode.Steps.Count != 1 || mode.Flow == ModeFlow.Debate)
            return (null, $"[모드 '{modeName}'] 골든 실행은 단계가 하나인 모드만 됩니다 (지금 {mode.Steps.Count}단계, {mode.Flow}).");
        // run_mode가 거절할 연결 설정이면 여기서도 거절한다 (실행 전 확인이 실제 실행과 같은 검사를 하도록).
        if (ModeGraph.Resolve(mode).Error is { } graphError)
            return (null, $"[모드 '{modeName}'] {graphError}");

        var maxChars = planner.MaxInputChars(mode);
        if (maxChars > 0 && promptLength > maxChars)
            return (null, $"[입력이 너무 깁니다] {promptLength:N0}자 / 상한 {maxChars:N0}자 (모드 '{modeName}').");

        var (plan, error) = planner.Build(loaded, modeName, mode, agentOverrides, withoutGuidelines, reasoningOverrides);
        if (error is not null) return (null, error);
        if (plan!.Steps[0].Output is null)
            return (null, $"[모드 '{modeName}'] 역할 '{plan.Steps[0].Def.Role}'에 구조화 출력(Output)이 없어 채점할 수 없습니다.");
        if (CodexWithoutEvidence(modeName, plan) is { } codexError) return (null, codexError);
        return (plan, null);
    }

    /// <summary>
    /// 골든 고정 실행은 작업 폴더 없이 부른다 — codex-cli는 그때 빈 폴더 + 자료 도구(셸 끔)로만 돈다 (제공사도 막는다).
    /// 실행 전 확인에서 같은 이유로 거절해 사례를 차례로 돌다 실패 기록만 쌓이지 않게 한다.
    /// </summary>
    private static string? CodexWithoutEvidence(string modeName, PreparedPlan plan) =>
        plan.Steps.FirstOrDefault(p => StepRouting.UsesWorkFolder(p.Agent.ProviderOptions?.Type)
                                       && p.Agent.ProviderOptions?.CodexEvidenceTools != true) is { } s
            ? $"[모드 '{modeName}'] {s.Def.Role}@{s.Agent.Name}: 골든 고정 실행의 codex-cli는 제공사 CodexEvidenceTools=true가 필요합니다 (작업 폴더 없이 셸을 켠 채 돌지 않게)."
            : null;

    /// <summary>--golden replay 사례의 실행 전 확인: 단계마다 역할·에이전트·모델·지침. 외부 호출 없음.</summary>
    public (IReadOnlyList<(string Role, string Agent, string Model, GuidelinesProvenance Guidelines, string? Effort, string? AppendSha256)>? Steps, string? Error) PreviewReplay(
        string modeName, IReadOnlyList<string>? agentOverrides, int inputLength, IReadOnlyList<string>? reasoningOverrides = null, string? kind = null)
    {
        var (plan, error) = PlanReplay(modeName, kind, agentOverrides, inputLength, reasoningOverrides);
        return error is not null ? (null, error) : ([.. plan!.Steps.Select(s => (s.Def.Role, s.Agent.Name, s.Agent.Model, s.Guidelines, s.EffortName, s.Append?.Sha256))], null);
    }

    /// <summary>Sequential 모드만. 구조화 출력은 요구하지 않는다 (응답의 '## 지적'을 읽어 채점).</summary>
    private (PreparedPlan? Plan, string? Error) PlanReplay(string modeName, string? kind, IReadOnlyList<string>? agentOverrides, int inputLength,
        IReadOnlyList<string>? reasoningOverrides)
    {
        var (found, findError) = planner.Find(modeName, kind);
        if (findError is not null) return (null, findError);
        var (loaded, mode) = (found!.Loaded, found.Mode);
        modeName = found.Name;
        if (mode.Steps.Count == 0 || mode.Flow != ModeFlow.Sequential)
            return (null, $"[모드 '{modeName}'] 골든 replay 실행은 Sequential 모드만 됩니다 (지금 {mode.Steps.Count}단계, {mode.Flow}).");
        var (_, graphError) = ModeGraph.Resolve(mode);
        if (graphError is not null) return (null, $"[모드 '{modeName}'] {graphError}");

        var maxChars = planner.MaxInputChars(mode);
        if (maxChars > 0 && inputLength > maxChars)
            return (null, $"[입력이 너무 깁니다] {inputLength:N0}자 / 상한 {maxChars:N0}자 (모드 '{modeName}').");

        var (plan, error) = planner.Build(loaded, modeName, mode, agentOverrides, reasoningOverrides: reasoningOverrides);
        if (error is not null) return (null, error);
        if (CodexWithoutEvidence(modeName, plan!) is { } codexError) return (null, codexError);
        return (plan, null);
    }
}
