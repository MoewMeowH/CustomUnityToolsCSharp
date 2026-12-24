using HB.Orchestration.Agents.Providers;

namespace HB.Orchestration.Agents;

/// <summary>단계가 자료를 받는 길.</summary>
public enum StepKind
{
    /// <summary>작업 폴더를 쓰지 않는 제공사(agy): 첨부 본문을 프롬프트로, 작업 폴더 없음.</summary>
    Prompt,
    /// <summary>codex-cli 저장소 방식: 저장소 사본 작업 폴더 + 주목 범위 · diff.</summary>
    CodexRepo,
    /// <summary>codex-cli 빈 폴더: 첨부 본문을 프롬프트로 (입력을 보지 않는 단계 · context 없는 실행 · Prompt 방식).</summary>
    CodexEmpty,
}

/// <summary>제공사 Type에 따라 단계가 자료를 어떻게 받는지 · 재질문을 받는지.</summary>
public static class StepRouting
{
    /// <summary>작업 폴더를 쓰는 제공사 Type (codex-cli, 대소문자 무시 — /self-review C4 · sub_self C6).</summary>
    public static bool UsesWorkFolder(string? type) =>
        string.Equals(type, CodexCliProvider.TypeName, StringComparison.OrdinalIgnoreCase);

    /// <summary>이 단계가 자료를 받는 길.</summary>
    /// <param name="seesInput">이 단계가 요청과 첨부를 받는지 (Debate는 모두 받는다).</param>
    public static StepKind KindOf(PlannedStep p, bool seesInput, bool hasContext)
    {
        if (!UsesWorkFolder(p.Agent.ProviderOptions?.Type)) return StepKind.Prompt;
        return seesInput && hasContext && (p.Def.CodexMaterial ?? CodexMaterial.Repository) == CodexMaterial.Repository
            ? StepKind.CodexRepo : StepKind.CodexEmpty;
    }

    /// <summary>
    /// 원본 자료 정책: 지휘자가 넘긴 메인 루트 경로는 무시 · 사본 제외 파일이어도 읽게 넘긴다 (추가 루트 '@이름/…'은 원본 도구가 읽지 않음).
    /// 저장소 사본이 만들어졌을 때만 쓴다 (git 목록이 있어야 범위를 정한다 — /cross-review 9d03bc8d2b).
    /// </summary>
    public static ReviewEvidenceSource EvidenceSourceFor(ContextOptions options, string root, IReadOnlyList<ContextRange> context) =>
        new(Path.GetFullPath(root), options.AllDenyPatterns.ToArray(),
            [.. context.Where(r => !(ContextLoader.TrySplitRootPrefix(r.Path, out var name, out _) && options.TryGetExtraRoot(name, out _, out _)))
                .Select(r => r.Path).Distinct(StringComparer.Ordinal)]);

    /// <summary>agy-cli는 한 번 묻고 받기만 한다 (앞 응답을 assistant 메시지로 받지 않음).</summary>
    private const string AgyFollowUpHint = "agy_cli_* 에이전트(agy -p)는 앞 응답을 이어 받지 못합니다. 코드 자료가 더 필요하면 context를 넓혀 새로 run_mode를 부르세요.";

    /// <summary>보충 재질문(followUp)을 받지 않는 제공사면 그 안내, 받으면 null.</summary>
    public static string? NoFollowUpHint(string? type) =>
        string.Equals(type, AgyCliProvider.TypeName, StringComparison.OrdinalIgnoreCase) ? AgyFollowUpHint : null;
}
