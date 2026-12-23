using System.Text;

namespace HB.Orchestration.Agents;

/// <summary>사용자 input과 서버가 읽은 첨부 자료·이미지. 프롬프트에서는 첨부가 먼저 온다.</summary>
public sealed record PromptInput(string Request, string Context, IReadOnlyList<AttachedImage> Images);

/// <summary>보낼 프롬프트. ContextPrefix는 Text의 앞부분(첨부 자료)이고 없으면 null. Images는 입력을 받는 단계에만 (없으면 null).</summary>
public sealed record BuiltPrompt(string Text, string? ContextPrefix, IReadOnlyList<AttachedImage>? Images = null);

/// <summary>단계마다 보낼 사용자 프롬프트를 만든다. 첨부 자료가 항상 맨 앞이다 (같은 자료로 다시 물을 때 앞부분이 같게).</summary>
public static class ModePrompt
{
    /// <summary>순차 · 동시 · Graph 단계의 프롬프트: 첨부 → 요청 → 앞 단계 결과.</summary>
    /// <param name="prior">"앞 단계 결과"에 넣을 결과 (단계 번호 차례).</param>
    /// <param name="includeInput">요청과 첨부를 넣는지.</param>
    public static BuiltPrompt ForStep(PromptInput input, IReadOnlyList<StepResult> prior, bool includeInput)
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

    /// <summary>round=0이면 판정자용 (회차 안내 없음).</summary>
    public static BuiltPrompt ForDebate(PromptInput input, IEnumerable<StepResult> history, int round, int rounds)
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

    public static bool EndsWithAgreement(string text)
    {
        var lastLine = text.TrimEnd().Split('\n').LastOrDefault() ?? "";
        return lastLine.Contains(Prompts.AgreementMarker, StringComparison.Ordinal);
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
}
