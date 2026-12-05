using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace HB.Orchestration.Shared;

/// <summary>검증을 통과한 작업 MCP 서버 정의 (원시 JSON → <see cref="WorkServerRules.Validate"/> → 이 레코드).</summary>
public sealed record WorkServer(string Name, string Command, IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string> Env, int? StartupTimeoutSec);

/// <summary>
/// HB_Chat 승인 파일 (방마다 하나, hb-orchestration이 읽으면 지운다). Servers는 .mcp.json 항목 그대로의 원시 JSON(서버 이름 → 항목) —
/// 타입으로 바로 역직렬화하면 url · 모르는 키가 조용히 사라지므로, 원시 JSON을 검증기에 넣은 뒤 <see cref="WorkServer"/>로 바꾼다.
/// </summary>
/// <param name="Kind"><see cref="RunKind"/> 또는 <see cref="RevertKind"/>.</param>
public sealed record WorkApprovalFile(string Kind, string RoomId, string? Mode,
    IReadOnlyList<string>? McpServers, string? Workdir, string? RunId, JsonObject? Servers, DateTimeOffset ApprovedAtUtc)
{
    public const string RunKind = "run";
    public const string RevertKind = "revert";

    /// <summary>승인 파일의 JSON 형식 (HB_Chat 쓰기 · hb-orchestration 읽기가 같이 쓴다).</summary>
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>
/// 작업 모드(work_main)에 붙일 MCP 서버 정의 검사 — HB_Chat(승인 카드 전)과 hb-orchestration(실행 전)이 같은 규칙을 쓴다.
/// 서버 하나라도 걸리면 전부 거절한다 (확정: "전부 실행 전 거절").
/// </summary>
public static partial class WorkServerRules
{
    /// <summary>붙이지 않는 서버 이름 (대소문자 무시) — Unity · HB 자체 도구. 별칭으로 등록한 것은 걸러지지 않는다 (확정 P2-8).</summary>
    public static readonly IReadOnlySet<string> ExcludedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "unity", "hb-orchestration", "hb-chat" };

    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal) { "command", "args", "env", "type", "startup_timeout_sec" };

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex NamePattern();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}$")]
    private static partial Regex EnvNamePattern();

    public static bool IsValidName(string name) => NamePattern().IsMatch(name);

    public static bool IsExcluded(string name) => ExcludedNames.Contains(name);

    /// <summary>
    /// env 이름이 서버 쪽에서 쓰면 안 되는 이름인지: Codex 자식 허용 목록(PATH · TEMP · 프록시 등)과 겹치면 Codex 본 실행 · 셸 환경을 바꾸고,
    /// HB_* · CODEX_* · OPENAI_*는 이 앱 · Codex 설정, NODE_OPTIONS는 node 서버 · Codex 감싸개에 코드를 싣는다.
    /// </summary>
    public static bool IsProtectedEnvName(string name) =>
        CodexEnvironment.Kept.Contains(name)
        || name.StartsWith("HB_", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("CODEX_", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("OPENAI_", StringComparison.OrdinalIgnoreCase)
        || name.Equals("NODE_OPTIONS", StringComparison.OrdinalIgnoreCase);

    /// <summary>서버 이름 → .mcp.json 항목. 통과하면 이름 차례 그대로의 서버 목록, 아니면 첫 문제 한 줄.</summary>
    public static (IReadOnlyList<WorkServer>? Servers, string? Error) Validate(JsonObject servers)
    {
        var result = new List<WorkServer>();
        var envOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, node) in servers)
        {
            if (!IsValidName(name)) return (null, $"서버 이름 '{Clip(name)}'은 영문 · 숫자 · _ · - 1~64자여야 합니다.");
            if (IsExcluded(name)) return (null, $"서버 '{name}'는 작업 모드에 붙이지 않습니다 (unity · hb-orchestration · hb-chat 제외).");
            if (node is not JsonObject entry) return (null, $"서버 '{name}' 정의가 객체가 아닙니다.");
            if (entry.ContainsKey("url")) return (null, $"서버 '{name}'는 url(HTTP) 서버입니다 — 작업 모드는 stdio 서버만 붙입니다.");
            if (entry.Select(kv => kv.Key).FirstOrDefault(k => !AllowedKeys.Contains(k)) is { } unknown)
                return (null, $"서버 '{name}'에 모르는 키 '{Clip(unknown)}'가 있습니다 (command · args · env · type · startup_timeout_sec만).");

            if (entry["type"] is { } typeNode && (Text(typeNode) is not "stdio"))
                return (null, $"서버 '{name}'의 type은 stdio여야 합니다.");

            if (Text(entry["command"]) is not { Length: > 0 } command)
                return (null, $"서버 '{name}'에 command(문자열)가 없습니다.");
            if (command.Contains("${", StringComparison.Ordinal)) return (null, Placeholder(name, "command"));
            var fully = Path.IsPathFullyQualified(command);
            if (!fully && (command.IndexOfAny(['/', '\\']) >= 0 || Path.IsPathRooted(command) || command.Contains(':')))
                return (null, $"서버 '{name}'의 command는 절대 경로이거나 경로 구분자 없는 실행 파일 이름이어야 합니다 (상대 경로 거절).");

            var args = new List<string>();
            if (entry["args"] is { } argsNode)
            {
                if (argsNode is not JsonArray array) return (null, $"서버 '{name}'의 args는 문자열 배열이어야 합니다.");
                foreach (var item in array)
                {
                    if (Text(item) is not { } arg) return (null, $"서버 '{name}'의 args는 문자열 배열이어야 합니다.");
                    if (arg.Contains("${", StringComparison.Ordinal)) return (null, Placeholder(name, "args"));
                    args.Add(arg);
                }
            }

            var env = new Dictionary<string, string>(StringComparer.Ordinal);
            if (entry["env"] is { } envNode)
            {
                if (envNode is not JsonObject envObject) return (null, $"서버 '{name}'의 env는 객체여야 합니다.");
                foreach (var (key, valueNode) in envObject)
                {
                    if (!EnvNamePattern().IsMatch(key)) return (null, $"서버 '{name}'의 env 이름 '{Clip(key)}'은 영문 · 숫자 · _ (숫자로 시작하지 않음) 128자까지여야 합니다.");
                    if (IsProtectedEnvName(key)) return (null, $"서버 '{name}'의 env 이름 '{key}'는 쓸 수 없습니다 (Codex 실행 환경 · HB_* · CODEX_* · OPENAI_* · NODE_OPTIONS와 겹침).");
                    if (Text(valueNode) is not { } value) return (null, $"서버 '{name}'의 env '{key}' 값은 문자열이어야 합니다.");
                    if (value.Contains("${", StringComparison.Ordinal)) return (null, Placeholder(name, $"env '{key}'"));
                    if (!envOwners.TryAdd(key, name))
                        return (null, $"env 이름 '{key}'가 서버 '{envOwners[key]}'와 '{name}'에 같이 있습니다 (대소문자 무시) — Codex는 한 환경으로 넘기므로 겹치면 거절합니다.");
                    env[key] = value;
                }
            }

            int? startup = null;
            if (entry["startup_timeout_sec"] is { } startupNode)
            {
                if (startupNode is not JsonValue sv || !sv.TryGetValue<int>(out var seconds) || seconds is < 1 or > 300)
                    return (null, $"서버 '{name}'의 startup_timeout_sec는 1~300 정수여야 합니다.");
                startup = seconds;
            }
            result.Add(new WorkServer(name, command, args, env, startup));
        }
        return (result, null);
    }

    private static string Placeholder(string name, string where) =>
        $"서버 '{name}'의 {where}에 '${{' 자리표시자가 있습니다 — 작업 모드는 값을 풀지 않으므로 거절합니다 (값을 직접 적거나 이 서버를 빼세요).";

    private static string? Text(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static string Clip(string s) => s.Length <= 64 ? s : s[..64] + "…";
}
