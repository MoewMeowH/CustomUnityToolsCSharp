using System.Text.Json.Nodes;
using HB.Orchestration.Agents.Work;
using Microsoft.Extensions.AI;
using static HB.Orchestration.Agents.Work.CodexEventCollector;

namespace HB.Orchestration.Agents.Providers;

/// <summary>
/// Codex 이벤트 기록(<see cref="CodexEventCollector"/>) → 응답. 마지막 agent_message가 본문, turn.completed의 usage가 토큰 (입력 = 캐시 포함).
/// turn.failed · 답 없음 · usage 없음은 실패 — 0 토큰 성공으로 조용히 기록하지 않는다. 실패여도 usage가 있으면 예외에 싣는다.
/// </summary>
public static class CodexResult
{
    /// <summary>모델 용량 초과 뒤 다시 보낼 때까지의 대기 (기본 2초 · 5초는 용량이 풀리기에 짧다).</summary>
    public static readonly TimeSpan CapacityRetryDelay = TimeSpan.FromSeconds(20);

    /// <summary>읽기 전용 리뷰의 결과 (stdout 전체).</summary>
    /// <param name="shellDisabled">자료 도구를 붙여 셸을 끈 실행 — 셸 명령이 하나라도 있으면 실패로 본다.</param>
    public static ChatResponse Parse(CliProcessResult result, string model, string? codexVersion = null, bool shellDisabled = false)
    {
        var events = new CodexEventCollector(review: true);
        foreach (var line in result.Stdout.Split('\n')) events.OnLine(line);
        var calls = events.Snapshot();
        var rawJson = new JsonObject
        {
            ["usage"] = calls.Usage?.DeepClone(),
            ["thread_id"] = calls.ThreadId,
            ["command_count"] = calls.CommandCount,
            ["mcp_call_count"] = calls.McpCallCount,
            ["mcp_calls"] = new JsonArray([.. events.EvidenceCalls]),
            ["mcp_calls_truncated"] = calls.McpCallCount > calls.McpCalls.Count,
            ["commands"] = new JsonArray([.. calls.Commands.Select(c => new JsonObject { ["command"] = c.Command, ["exit_code"] = c.ExitCode })]),
            ["exit_code"] = result.ExitCode,
            ["codex_version"] = codexVersion,
        }.ToJsonString();
        var spent = SpentOf(calls.Usage, rawJson);

        // 자료 도구 실행은 셸을 끈다(-c features.shell_tool=false). 판이 바뀌어 셸이 되살아나면 목록 · 금지 패턴 밖을 읽었을 수 있으니 결과를 쓰지 않는다 (fail-closed, /cross-review 9d03bc8d2b).
        // 사후 검사라 이미 모델로 나간 출력은 되돌리지 못한다 — 판이 바뀐 것을 알리고 그 결과를 쓰지 않는 것까지.
        // 완료 항목 없이 시작만 된 명령도 셸이 열렸다는 뜻이라 둘 중 큰 쪽으로 센다.
        var shellRuns = Math.Max(calls.CommandCount, calls.StartedCommands);
        if (shellDisabled && (shellRuns > 0 || events.ForeignMcpRuns > 0))
            throw new CliException($"[codex-cli] 자료 도구 실행인데 셸 명령 {shellRuns}건 · 다른 MCP 도구 {events.ForeignMcpRuns}건이 실행됐습니다 — " +
                "이 Codex 판에서 features.shell_tool=false가 듣지 않거나 다른 도구가 붙은 것으로 보여 결과를 버립니다.",
                ErrorKind.Client, false, null, spent);
        return Respond(calls, result, model, spent, rawJson);
    }

    /// <summary>작업 실행의 결과 — 줄마다 받은 수집기 기록으로. "자료 도구 실행인데 셸이 돌았다" 검사는 하지 않는다 (셸을 켠 실행).</summary>
    public static ChatResponse ParseWork(WorkCalls calls, CliProcessResult result, string model, string? codexVersion = null)
    {
        var rawJson = new JsonObject
        {
            ["usage"] = calls.Usage?.DeepClone(),
            ["thread_id"] = calls.ThreadId,
            ["command_count"] = calls.CommandCount,
            ["mcp_call_count"] = calls.McpCallCount,
            ["file_change_count"] = calls.FileChangeCount,
            ["exit_code"] = result.ExitCode,
            ["codex_version"] = codexVersion,
            ["work"] = true,
        }.ToJsonString();
        var spent = SpentOf(calls.Usage, rawJson);
        return Respond(calls, result, model, spent, rawJson);
    }

    private static ChatResponse Respond(WorkCalls calls, CliProcessResult result, string model, CliSpent? spent, string rawJson)
    {
        if (calls.TurnFailed is not null || calls.Answer is null)
        {
            var why = calls.TurnFailed ?? calls.LastError ?? (LastLine(result.Stderr) is { Length: > 0 } tail ? tail : null)
                      ?? calls.ItemWarning ?? $"답 없이 끝났습니다 (종료 코드 {result.ExitCode})";
            throw Failure(why, spent, started: calls.WorkStarted || spent is not null || calls.Answer is not null);
        }
        if (spent is null)
            throw new CliException("[codex-cli] turn.completed의 usage가 없습니다 (Codex CLI 판이 바뀌었을 수 있음).", null, retryable: false);
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, calls.Answer))
        {
            ModelId = model,
            Usage = new UsageDetails
            {
                InputTokenCount = spent.InputTokens,
                CachedInputTokenCount = spent.CachedInputTokens,
                OutputTokenCount = spent.OutputTokens,
                ReasoningTokenCount = spent.ReasoningTokens,
            },
            FinishReason = ChatFinishReason.Stop,
            RawRepresentation = new CliRawResponse(rawJson),
        };
    }

    /// <summary>
    /// 실패 문구 → 종류. 한도 소진 문구는 실제로 만들 수 없어 Codex 실행 파일 안의 오류 이름(usage_limit_reached · usage_limit_exceeded ·
    /// credits_depleted)과 사람이 읽는 문구("usage limit")로 본다 (추정 — 2026-10-29 0단계). quota · insufficient_quota · usage_not_included는
    /// /cross-review 90978dee2f C3에서 더함. 분류되지 않은 실패도 문구는 기록 오류 칸에 남는다 (나중에 키워드를 고치는 근거).
    /// 모델 용량 초과("Selected model is at capacity", 2026-10-30 실제 문구)는 곧 풀리므로 <see cref="CapacityRetryDelay"/> 뒤 다시 보낸다.
    /// <paramref name="started"/>: 이미 일을 시작한 뒤의 실패 — 다시 보내면 리뷰가 처음부터 돌아 시간과 구독 한도를 또 쓰므로 재시도하지 않는다.
    /// </summary>
    public static CliException Failure(string message, CliSpent? spent, bool started = false)
    {
        var detail = Head(message.Trim(), 300);
        bool Has(params string[] words) => words.Any(w => message.Contains(w, StringComparison.OrdinalIgnoreCase));
        return true switch
        {
            _ when Has("usage limit", "usage_limit", "credits_depleted", "credits depleted", "out of credits", "quota", "usage_not_included")
                => new CliException($"[codex-cli] 구독 한도 소진. {detail}", ErrorKind.Quota, false, null, spent),
            _ when Has("at capacity", "overloaded")
                => new CliException($"[codex-cli] 모델 용량 초과. {detail}", ErrorKind.Server, !started, null, spent) { RetryAfter = CapacityRetryDelay },
            _ when Has("429", "rate limit", "rate_limit", "too many requests")
                => new CliException($"[codex-cli] 요청 과다. {detail}", ErrorKind.RateLimit, !started, 429, spent),
            _ when Has("not supported", "model_not_found", "invalid", "unexpected argument", "unrecognized", "not logged in", "login")
                => new CliException($"[codex-cli] 요청 · 설정 오류. {detail}", ErrorKind.Client, false, null, spent),
            _ => new CliException($"[codex-cli] 실패. {detail}", null, false, null, spent),
        };
    }

    private static CliSpent? SpentOf(JsonObject? usage, string rawJson)
    {
        if (usage is null) return null;
        long N(string name) => usage[name] is JsonValue v && v.TryGetValue<long>(out var n) ? n : 0;
        return new CliSpent(
            InputTokens: N("input_tokens"),
            CachedInputTokens: N("cached_input_tokens"),
            CacheWriteTokens: N("cache_write_input_tokens"),
            OutputTokens: N("output_tokens"),
            ReasoningTokens: usage["reasoning_output_tokens"] is JsonValue r && r.TryGetValue<long>(out var reasoning) ? reasoning : null,
            RawJson: rawJson);
    }

    private static string LastLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
}
