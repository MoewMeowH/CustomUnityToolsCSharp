using System.Text.Json.Nodes;
using HB.Orchestration.Shared;

namespace HB.Chat.Tests;

/// <summary>외부 실행이 있는 방과 그 호출 · 판정 기록 만들기.</summary>
internal static class RunRecords
{
    /// <summary>two면 구조화된 답 · 긴 자유 글 · 실패와 판정까지, 아니면 자유 글 하나뿐.</summary>
    public static async Task<Room> RoomAsync(ChatApp app, string title, string runId, bool two)
    {
        var room = app.Room(title, ChatApp.User("리뷰해 줘", 0), ChatApp.Tool("mcp__hb-orchestration__run_mode", new JsonObject { ["mode"] = "review_main" }, 1),
            ChatLines.Result("t1", $"runId: {runId}\n### 1. 답", 50), ChatApp.Conductor("다 봤어요", 60));
        var log = Path.Combine(app.Dir, "calls.jsonl");
        var at = ChatApp.Base.AddSeconds(5);
        CallRecord Call(int step, string agent) => new()
        {
            Id = $"c{runId}{step}", Timestamp = at, Tool = "run_mode", Mode = two ? "review_main" : "design_main", Model = "m", Agent = agent, Prompt = "p", RunId = runId, Step = step,
            Success = true, Reason = "까닭", ElapsedMs = 1000 * step,
        };
        if (!two) { await CallLog.AppendAsync(Call(1, "codex_cli_sol") with { Response = "이렇게 하면 됩니다." }, log); return room; }
        await CallLog.AppendAsync(Call(1, "codex_cli_sol") with
        {
            Response = "{}",
            Structured = new StructuredOutputRecord
            {
                Format = "code_findings@1", State = OutputStates.NeedsInfo, RequestedBy = "schema", NeedsInfo = ["호출부"],
                Findings =
                [
                    new FindingRecord { Id = "1-F1", Severity = "major", File = "src/HB.Chat/아주/긴/경로/RoomHub.cs", Line = 120, Problem = "널 참조가 날 수 있어 답이 끊기고 다음 말을 보내지 못하는 상태로 남습니다", Detail = "자세한 까닭", Suggestion = "```cs\nif (x is null) return;\n```", Confidence = "high" },
                    new FindingRecord { Id = "1-F2", Severity = "minor", Problem = "이름이 헷갈림", Confidence = "low" },
                ],
                Requests = [new InfoRequest { Id = "1-N1", What = "호출부" }],
            },
        }, log);
        await CallLog.AppendAsync(Call(2, "agy_cli_neon") with { Response = string.Concat(Enumerable.Range(1, 460).Select(i => $"## 의견 {i}\n\n" + string.Concat(Enumerable.Repeat("긴 설명입니다. ", 12)) + "\n\n")) }, log);
        await CallLog.AppendAsync(Call(3, "agy_cli_helium") with { Success = false, ErrorKind = "Timeout", Error = "시간 안에 답이 없음" }, log);
        VerdictRecord Verdict(string key, string verdict, int[] steps, string? reason = null) => new()
        {
            Id = key, Timestamp = at, RunId = runId, FindingKey = key, Steps = steps, Summary = key + " 요약", Verdict = verdict, Reason = reason,
            FindingIds = key.StartsWith("1-") ? [key] : null, Kind = key == "1-N1" ? Verdicts.RequestKind : null,
        };
        VerdictLog.Append(
        [
            Verdict("1-F1", Verdicts.Deferred, [1], "나중에"), Verdict("1-F2", Verdicts.Rejected, [1], "이 파일의 이름 규칙이 그렇다"),
            Verdict("own", Verdicts.Partial, [], "절반만"), Verdict("1-N1", Verdicts.Supplied, [1]), Verdict("1-F1", Verdicts.Adopted, [1]),
        ], VerdictLog.PathFor(log));
        return room;
    }
}
