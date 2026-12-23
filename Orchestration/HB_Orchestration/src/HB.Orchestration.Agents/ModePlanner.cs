using Microsoft.Extensions.AI;
using HB.Orchestration.Shared;

namespace HB.Orchestration.Agents;

/// <summary>모드 하나의 실행 계획: 읽은 modes.json · 지침 · 에이전트 교체 · 단계별 에이전트와 시스템 프롬프트.</summary>
public sealed record PreparedPlan(ModeStore.Loaded Loaded, GuidelinesLoader.Result Guidelines, Dictionary<string, string> Swap, List<PlannedStep> Steps)
{
    /// <summary>추론 강도를 덮어썼으면 결과 끝에 붙일 한 줄. 없으면 null.</summary>
    public string? ReasoningNote { get; init; }
}

/// <summary>실행 계획의 한 단계. Guidelines는 이 단계 역할에 지침을 붙였는지 (기록용).</summary>
public sealed record PlannedStep(StepDefinition Def, AgentEntry Agent, string Instructions, GuidelinesProvenance Guidelines, FindingFormat? Output)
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

/// <summary>모드 하나를 실행할 계획으로 바꾼다 — 외부 호출 없음. 실행(run_mode) · 재질문(followUp) · 골든이 같은 조립을 쓴다.</summary>
public sealed class ModePlanner(ModeStore store, AgentCatalog catalog, AgentRunner runner)
{
    // 설정은 appsettings.json이 바뀌면 자동으로 다시 읽힌다 (AgentCatalog). 항상 최신 값을 쓰도록 매번 가져온다.
    private OrchestrationOptions Options => catalog.Options;

    /// <summary>지침 읽기. 테스트가 바꿔 끼운다 (기본 로더는 환경 변수·현재 폴더까지 찾아 테스트 결과가 PC 환경에 따라 달라지므로).</summary>
    internal Func<OrchestrationOptions, GuidelinesLoader.Result> LoadGuidelines { get; set; } = GuidelinesLoader.Load;

    /// <summary>modes.json에서 모드를 찾는다. 못 읽었거나 없는 이름이면 Error는 '['로 시작하는 문구.</summary>
    public (ModeStore.Loaded Loaded, ModeDefinition Mode, string? Error) Find(string modeName)
    {
        ModeStore.Loaded loaded;
        try { loaded = store.Load(); }
        catch (ModeConfigException ex) { return (null!, null!, $"[모드 설정 오류] {ex.Message}"); }
        return loaded.File.Modes.TryGetValue(modeName, out var mode)
            ? (loaded, mode, null)
            : (loaded, null!, UnknownMode(modeName, loaded));
    }

    /// <summary>이 모드의 입력 상한 (글자, 0 = 없음).</summary>
    public int MaxInputChars(ModeDefinition mode) => mode.MaxInputChars ?? Options.Budget.MaxInputChars;

    /// <summary>
    /// 단계마다 에이전트(교체 반영)·시스템 프롬프트를 정한다. run_mode와 --golden이 같은 조립을 쓴다
    /// (평가가 실제 실행과 다른 프롬프트로 돌면 의미가 없으므로). 문제가 있으면 Plan은 null, Error는 '['로 시작하는 문구.
    /// </summary>
    /// <param name="withoutGuidelines">골든 --no-guidelines: 지침을 쓰는 역할이어도 붙이지 않는다 (지침 있음·없음 비교용).</param>
    /// <param name="reasoningOverrides">이번 실행의 추론 강도 덮어쓰기 ("에이전트=강도" · "*=강도", 에이전트는 교체 뒤 이름).</param>
    public (PreparedPlan? Plan, string? Error) Build(ModeStore.Loaded loaded, string modeName, ModeDefinition mode, IReadOnlyList<string>? agentOverrides,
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

            // 모델별 덧붙임 (교체 뒤 에이전트 이름). 골든 --no-guidelines여도 붙인다 — 프로젝트 지침이 아니라 모델 버릇.
            PromptAppendLoader.Result? append;
            try { append = PromptAppendLoader.Load(appendRoot!, step.Role, agent.Name); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return (null, $"[모델별 덧붙임 읽기 실패] {step.Role}@{agent.Name}: {ex.GetType().Name}: {ex.Message} 파일을 닫거나 확인한 뒤 다시 호출하세요.");
            }

            // 시스템 프롬프트 = 역할 + 출력 형식(구조화 출력) + 공통 규칙 (+ 지침). 매번 같은 앞부분이 온다.
            // 모델별 덧붙임은 여기 넣지 않고 NewCall이 맨 마지막에 붙인다 (Debate 토론 규칙보다도 뒤 — /self-review f3ecfed5ff C3).
            var attach = role.UseGuidelines && !withoutGuidelines;
            plan.Add(new PlannedStep(step, agent,
                role.Prompt + (role.Output?.PromptText ?? "") + Prompts.CommonRules + (attach ? guidelines.Text : ""),
                ProvenanceBuilder.ForStep(guidelines, role.UseGuidelines, skipped: withoutGuidelines), role.Output)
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
    public CallProvenance Provenance(PreparedPlan plan)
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
    /// 단계 호출. 실행 단위 Provenance에 이 단계의 지침 · 덧붙임 표시를 얹는다 (Instructions 해시는 AgentRunner가 보낼 문자열로 계산).
    /// 모델별 덧붙임은 여기서 시스템 프롬프트 맨 끝에 붙인다 — 흐름별 규칙(토론 규칙 등)이 붙은 뒤.
    /// </summary>
    public StepCall NewCall(string runId, string mode, int step, PlannedStep p, string instructions, BuiltPrompt prompt, CallMeta meta) =>
        new(runId, mode, step, p.Def.Role, p.Agent, instructions + (p.Append?.Text ?? ""), prompt.Text,
            meta with { Provenance = (meta.Provenance ?? new CallProvenance()) with { Guidelines = p.Guidelines, Append = p.Append?.Provenance } })
        {
            Checks = Options.ResponseChecks,
            ContextPrefix = prompt.ContextPrefix,
            Images = prompt.Images,
            Output = p.Output,
            OutputSections = p.OutputSections,
            ReasoningOverride = p.Reasoning,
        };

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
        // 실제로 적용될 값으로 검사한다 (이름이 '*'보다 앞섬 — 적용 규칙과 같음): '*=max'에 agy 에이전트만 따로 낮춘 조합은 통과.
        foreach (var step in plan)
            if ((map.TryGetValue(step.Agent.Name, out var applied) || map.TryGetValue("*", out applied))
                && AgentSettings.EffortProviderError(step.Agent.ProviderOptions?.Type, applied) is { } providerError)
                return (map, $"'{step.Agent.Name}': {providerError}");
        return (map, null);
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
    public static IEnumerable<string> StaleModeKeys(ModeStore.Loaded loaded) =>
        loaded.File.Modes.Keys.Where(k => ModeNames.Renamed.ContainsKey(k));
}
