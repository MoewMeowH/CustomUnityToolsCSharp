using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HB.Chat;

/// <summary>같은 실패가 문턱에 닿은 범위: 서브에이전트면 그 Agent 호출 id(없으면 메인 지휘자) · 도구 이름 · 칩에 보이는 짧은 대상.</summary>
public sealed record RepeatHit(string? Scope, string Tool, string? Detail);

/// <summary>
/// 같은 도구 호출이 같은 오류로 <see cref="Threshold"/>번 연속 실패했는지 센다 (CodePet 1.6.0 chat-repeat-failure.js 규칙):
/// 키 = 도구 + 입력 지문 + 종료 코드 + 정리한 오류 글. 같은 결과 id는 한 번만, 키가 다르거나 성공이면 연속을 비우고,
/// 오류 글도 종료 코드도 없는 실패는 셀 수 없어 비운다. 범위(메인 지휘자 · 서브에이전트마다)는 따로 세고, 범위마다 한 번만 알린다.
/// 권한 거절(<see cref="Skip"/>)은 세지도 비우지도 않는다 (결정 "거절은 안 셈"). 턴이 시작되면 <see cref="Reset"/>. 스레드 안전하지 않다 — 한 실행의 이벤트 순서대로 부른다.
/// </summary>
public sealed partial class RepeatFailures
{
    public const int Threshold = 3;

    private sealed class Run
    {
        public string? Key;
        public int Count;
        public bool Reported;
    }

    private sealed record Call(string? Scope, string Tool, string? Detail, string? InputKey);

    private readonly Dictionary<string, Run> _scopes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Call> _calls = new(StringComparer.Ordinal);
    private readonly HashSet<string> _counted = new(StringComparer.Ordinal), _skip = new(StringComparer.Ordinal);
    private readonly List<string> _declined = [];

    /// <summary>범위 열쇠 — 메인은 "", 서브에이전트는 "s:" + Agent 호출 id (빈 id여도 메인과 섞이지 않게).</summary>
    private static string ScopeKey(string? scope) => scope is null ? "" : "s:" + scope;

    /// <summary>도구 호출을 기억한다 (결과에는 도구 · 입력이 없다). scope는 서브에이전트의 Agent 호출 id, 메인이면 null.</summary>
    public void Called(string? scope, string? id, string tool, string? detail, string? inputKey)
    {
        if (id is { Length: > 0 }) _calls[id] = new(scope, tool, detail, inputKey);
    }

    /// <summary>거절된 호출 — 결과가 와도 세지 않는다.</summary>
    public void Skip(string? id)
    {
        if (id is { Length: > 0 }) _skip.Add(id);
    }

    /// <summary>
    /// 결과 하나. 이 결과로 그 범위가 처음 문턱에 닿았으면 그 범위, 아니면 null.
    /// failed는 오류였는지(is_error · 실패 상태), exitCode는 명령 종료 코드(없으면 null), error는 오류 글(없으면 결과 글).
    /// </summary>
    public RepeatHit? Result(string id, bool failed, string? error, int? exitCode = null)
    {
        if (!_counted.Add(id) || _skip.Contains(id) || !_calls.TryGetValue(id, out var call)) return null;
        var scope = ScopeKey(call.Scope);
        var run = _scopes.TryGetValue(scope, out var r) ? r : _scopes[scope] = new Run();
        var reason = failed ? Normalize(error) : "";
        if (!failed || call.InputKey is null || (reason.Length == 0 && exitCode is null))
        {
            (run.Key, run.Count) = (null, 0); // 성공 · 셀 수 없는 실패는 연속을 끊는다
            return null;
        }
        var key = string.Join('\n', call.Tool, call.InputKey, exitCode?.ToString() ?? "", reason);
        (run.Key, run.Count) = run.Key == key ? (key, run.Count + 1) : (key, 1);
        if (run.Count < Threshold || run.Reported) return null;
        run.Reported = true;
        return new(call.Scope, call.Tool, call.Detail);
    }

    /// <summary>앱이 거절한 Codex MCP 호출 (서버 · 도구 · 인자) — 이 모양으로 끝나는 다음 mcpToolCall 하나는 세지도 끊지도 않는다.</summary>
    public void Declined(string server, string tool, JsonNode? arguments) => _declined.Add(McpKey(server, tool, arguments));

    private static string McpKey(string server, string tool, JsonNode? arguments) =>
        string.Join('\n', server, tool, arguments is null ? "" : Fingerprint(JsonSerializer.SerializeToElement(arguments)));

    /// <summary>
    /// Codex app-server의 끝난 도구 항목 하나 (item/completed — codex 0.177.4 형식): commandExecution(command · status · exitCode · aggregatedOutput),
    /// mcpToolCall(arguments · status · error.message). status declined · 앱이 거절한 MCP 호출(<see cref="Declined"/>)은 세지 않는다.
    /// 그 밖의 도구 항목(파일 고침 · 웹 검색)은 실패로 끝나지 않았으면 성공으로 보고 메인 연속을 비운다. 문턱에 닿지 않았으면 null.
    /// </summary>
    public RepeatHit? CodexItem(JsonObject item, string tool, string? detail)
    {
        var type = (string?)item["type"];
        var status = (string?)item["status"];
        if (type is not ("commandExecution" or "mcpToolCall"))
        {
            if (status is null or "completed" && _scopes.TryGetValue(ScopeKey(null), out var main)) (main.Key, main.Count) = (null, 0);
            return null;
        }
        if ((string?)item["id"] is not { Length: > 0 } id || status == "declined") return null;
        if (type == "mcpToolCall" && _declined.Remove(McpKey((string?)item["server"] ?? "", (string?)item["tool"] ?? "", item["arguments"]))) return null;
        int? exit = item["exitCode"] is JsonValue code && code.TryGetValue<int>(out var c) ? c : null;
        var input = type == "commandExecution" ? item["command"] : item["arguments"];
        Called(null, id, tool, detail, input is null ? null : Fingerprint(JsonSerializer.SerializeToElement(input)));
        var error = type == "commandExecution" ? (string?)item["aggregatedOutput"] : (string?)item["error"]?["message"];
        if (error is { Length: > StreamParser.ResultChars }) error = error[..StreamParser.ResultChars];
        return Result(id, status == "failed" || exit is not (null or 0), error, exit);
    }

    /// <summary>턴 시작: 모든 범위 · 기억을 비운다 (쉬는 실행에서 앞 턴 실패가 이어 세지지 않게, 알림도 턴마다).</summary>
    public void Reset()
    {
        _scopes.Clear();
        _calls.Clear();
        _counted.Clear();
        _skip.Clear();
        _declined.Clear();
    }

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:?\d{2})?")]
    private static partial Regex Timestamp();

    [GeneratedRegex(@"\b\d+(?:\.\d+)?\s?(?:ms|s)\b")]
    private static partial Regex Duration();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// <summary>시각 · 걸린 시간처럼 매번 달라지는 값을 자리표로 바꾸고 공백을 접는다 (CodePet normalizeError).</summary>
    public static string Normalize(string? text) =>
        string.IsNullOrEmpty(text) ? "" : Spaces().Replace(Duration().Replace(Timestamp().Replace(text, "<time>"), "<duration>"), " ").Trim();

    /// <summary>입력 지문: 객체 키를 정렬한 JSON의 SHA-256 (키 순서가 달라도 같은 입력). skipKey는 맨 위 객체에서 뺄 키.</summary>
    public static string Fingerprint(JsonElement input, string? skipKey = null)
    {
        var text = new StringBuilder();
        Stable(input, text, skipKey);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static void Stable(JsonElement e, StringBuilder text, string? skipKey = null)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                text.Append('{');
                var first = true;
                foreach (var p in e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (p.Name == skipKey) continue;
                    if (!first) text.Append(',');
                    first = false;
                    text.Append(JsonSerializer.Serialize(p.Name)).Append(':');
                    Stable(p.Value, text);
                }
                text.Append('}');
                break;
            case JsonValueKind.Array:
                text.Append('[');
                var i = 0;
                foreach (var item in e.EnumerateArray())
                {
                    if (i++ > 0) text.Append(',');
                    Stable(item, text);
                }
                text.Append(']');
                break;
            default:
                text.Append(e.GetRawText());
                break;
        }
    }
}
