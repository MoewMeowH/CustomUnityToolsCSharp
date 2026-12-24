using HB.Orchestration.ChatUi;
using HB.Orchestration.Shared;
using Microsoft.AspNetCore.Mvc;

namespace HB.Chat.Pages;

/// <summary>구조화된 지적 하나. Html은 눌렀을 때 보일 나머지 (상세 · 제안 · 확신도).</summary>
public sealed record OpinionFindingJson(string Id, string Severity, string? Location, string Problem, string Html);

/// <summary>한 단계의 답. Class는 외부 응답의 갈래 (대화 말풍선과 같음). Findings가 있으면 Html은 지적을 뺀 나머지(자료 요청 · 요약 · 경고), 없으면 답 전체. Fold면 앞부분만 보인다.</summary>
public sealed record OpinionJson(int Step, PersonJson Who, string Class, string? Detail, string? Link, bool Failed, IReadOnlyList<OpinionFindingJson>? Findings, string Html, int Chars, bool Fold);

/// <summary>지휘자 판정 하나. Steps가 비면 지휘자만 찾은 것, Request면 자료 요청의 처리.</summary>
public sealed record OpinionVerdictJson(string Key, string Verdict, string Label, IReadOnlyList<int> Steps, IReadOnlyList<string> FindingIds, string Summary, string? Reason, string? Severity, string? File, bool Request);

/// <summary>실행 하나의 답들과 판정. Line · Key는 대화에서 이 실행이 시작된 자리 (방 안 찾기 결과와 같은 뜻).</summary>
public sealed record OpinionsJson(string RunId, string Mode, string? Reason, DateTimeOffset At, string? Link, int? Line, string Key, IReadOnlyList<OpinionJson> Answers, IReadOnlyList<OpinionVerdictJson> Verdicts);

public sealed partial class RoomModel
{
    private const int OpinionFoldChars = 500, OpinionFoldLines = 14;

    /// <summary>곁칸 비교 화면: 이 방에서 부른 실행만 연다.</summary>
    public IActionResult OnGetOpinionsJson(string id, string? run, [FromServices] ProfileView profiles)
    {
        Response.Headers.CacheControl = "no-store";
        if (!Load(id)) return NotFound();
        if (Transcript?.FormatError is { } error) return StatusCode(StatusCodes.Status503ServiceUnavailable, $"세션 기록을 읽지 못했습니다: {error}");
        var bubbles = Runs.All.Where(b => b.RunId == run).ToList();
        if (bubbles.Find(b => b.Kind == RunBubbleKind.Start) is not { } start) return NotFound("이 방에서 부른 실행이 아닙니다.");
        Dictionary<string, CallRecord> calls;
        List<VerdictRecord> verdicts;
        try
        {
            calls = runs.Calls(start.RunId).ToDictionary(c => c.Id);
            verdicts = VerdictLog.Latest(VerdictLog.ReadAll(VerdictLog.PathFor(options.Value.CallLogFile)).Where(v => v.RunId == run));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return StatusCode(StatusCodes.Status503ServiceUnavailable, "호출 · 판정 기록을 읽지 못했습니다."); }
        return Json(new OpinionsJson(start.RunId, ModeOf(start), calls[start.CallId].Reason, start.At, RunLink(start.RunId), Runs.Before.FirstOrDefault(p => p.Value.Contains(start)).Key?.Line, RunKey(start),
            [.. bubbles.Where(b => b != start).Select(b => Opinion(b, calls[b.CallId], profiles)).OrderBy(o => o.Step)],
            [.. verdicts.Select(v => new OpinionVerdictJson(v.FindingKey, v.Verdict, Verdicts.Label(v.Verdict), v.Steps, v.FindingIds ?? [], v.Summary, v.Reason, v.Severity, v.File, v.IsRequest))]));
    }

    private OpinionJson Opinion(RunBubble b, CallRecord c, ProfileView profiles)
    {
        var found = c.Success && c.Structured is { Parsed: true } st ? st : null;
        var text = found is null ? b.Markdown : Remainder(found, c.Warnings);
        return new(c.Step ?? 1, Person(profiles, ProfileStore.AgentKey(b.Name), profiles.AgentName(b.Name), b.Name), RunClass(b), b.Detail, CallLink(b), b.IsError,
            found is null ? null : [.. found.Findings.Select(f => new OpinionFindingJson(f.Id, f.Severity, f.Location, f.Problem, SafeMarkdown.ToHtml(More(f), SafeMarkdown.Default)))],
            RenderRun(b with { Markdown = text }).Value!, text.Length, text.Length > OpinionFoldChars || text.Count(ch => ch == '\n') > OpinionFoldLines);
    }

    /// <summary>지적을 뺀 나머지. 마지막 요약 줄은 지적 수를 세므로 원래 것으로 바꾼다.</summary>
    private static string Remainder(StructuredOutputRecord s, IReadOnlyList<string> warnings)
    {
        var perf = s.Format.StartsWith(FindingRenderer.PerfFormatName + "@", StringComparison.Ordinal);
        var none = s with { Findings = [] };
        var text = FindingRenderer.Render(none)[..^FindingRenderer.Summary(none, perf).Length] + "\n" + FindingRenderer.Summary(s, perf);
        return string.Join("\n\n", [text.Trim(), .. warnings.Select(w => "> " + w)]);
    }

    private static string More(FindingRecord f)
    {
        var measures = new[] { ("확신도", f.Confidence), ("빈도", f.Frequency), ("증가", f.Scaling), ("측정", f.Measurement) }.Where(m => m.Item2 is not null).Select(m => $"{m.Item1}: {m.Item2}");
        return string.Join("\n\n", new[] { f.Detail, f.Suggestion is null ? null : "**제안** " + (f.Suggestion.Contains("```") ? "\n\n" : "") + f.Suggestion, string.Join(" · ", measures) }.Where(x => !string.IsNullOrWhiteSpace(x)));
    }
}
