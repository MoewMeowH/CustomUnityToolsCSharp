using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HB.Orchestration.Shared;

namespace HB.Chat;

/// <summary>
/// Codex 지휘자 방의 MCP 서버 (thread config <c>mcp_servers</c>). 붙이는 것: hb-chat(앱 HTTP MCP, 토큰 헤더) · hb-orchestration · 방별 서버(.mcp.json · 앱 MCP).
/// 모든 서버가 <c>default_tools_approval_mode = "prompt"</c> — 도구 호출마다 승인 요청(elicitation)으로 호스트에 와서 판정 주체가 호스트 하나다.
/// 사용자 · 프로젝트 Codex 설정의 서버는 <see cref="Shape"/>가 끈다 (확정 9).
/// </summary>
public static partial class CodexMcp
{
    /// <summary>
    /// 이번 턴에 붙이는 서버. Servers는 이름 → Codex 서버 정의, Env는 app-server 환경에 더할 값(MCP 자식이 env_vars로 받음),
    /// EnvNames는 셸 명령에서 뺄 이름(<c>shell_environment_policy.exclude</c>), Orchestration은 기본 서버를 붙인 이름(없으면 null),
    /// Original은 실제 이름 → 원래 이름 (같은 이름 덮기를 피해 바꿨을 때).
    /// </summary>
    public sealed record ServerSet(
        JsonObject Servers, IReadOnlyDictionary<string, string> Env, IReadOnlySet<string> EnvNames, string? Orchestration,
        IReadOnlyDictionary<string, string> Original, IReadOnlyList<string> Warnings)
    {
        /// <summary>요청에 온 서버 이름 → 원래 이름 (바꾸지 않았으면 그대로).</summary>
        public string OriginalOf(string name) => Original.TryGetValue(name, out var o) ? o : name;
    }

    /// <summary>app-server 자신의 동작을 바꿀 수 있는 환경 이름 — 이 값을 바꿔야 하는 서버는 붙이지 않는다 (물려받은 값 그대로 넘기는 것은 됨).</summary>
    public static bool IsReserved(string name) =>
        ReservedNames.Contains(name) || name.StartsWith("CODEX_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("OPENAI_", StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "PATHEXT", "SYSTEMROOT", "COMSPEC", "TEMP", "TMP", "USERPROFILE", "HOME", "APPDATA", "LOCALAPPDATA",
        "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY", "NODE_OPTIONS",
    };

    /// <summary>hb-chat 도구 중 Codex 방에서 늘 숨기는 것 — 새 방 열기는 카드에서 값을 고치는 도구인데 승인 답은 입력을 바꿀 수 없다 (확정 10).</summary>
    public const string RoomOpenTool = "room_open";

    /// <summary>
    /// 서버 모음 만들기.
    /// </summary>
    /// <param name="hbChat">hb-chat 주소 · 토큰 (앱 MCP를 붙이지 않으면 null).</param>
    /// <param name="orchestration">기본 서버 이름과 항목 (끈 방 · 없음이면 null).</param>
    /// <param name="roomServers">방별 서버 이름 → 항목 (Claude .mcp.json 모양).</param>
    /// <param name="inherited">물려받은 환경 값 읽기 (시험이 바꾼다).</param>
    public static ServerSet Build(PermissionLevel level, (string Url, string Token)? hbChat, bool agy,
        (string Name, JsonObject Entry)? orchestration, IReadOnlyList<(string Name, JsonObject Entry)> roomServers,
        Func<string, string?>? inherited = null)
    {
        inherited ??= ChildEnvironment.Inherited; // 자식에 없는 키를 있는 것처럼 풀지 않게
        var servers = new JsonObject();
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // 서버마다 자식이 받아야 할 값 (물려받은 값 그대로 넘기는 이름 포함) — 앞 서버가 같은 이름을 바꾸면 물려받기만 하는 서버도 바뀐 값을 받는다
        var required = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var envNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        if (hbChat is var (url, token))
        {
            var hidden = new List<string> { RoomOpenTool };
            if (!ClaudeArgs.RunsCommands(level))
                hidden.AddRange([.. new[] { TerminalMcp.StartTool, TerminalMcp.BrowserOpenTool, AgyTools.RunTool }.Concat(TerminalMcp.QuietTools).Select(BareTool)]);
            else if (!agy) hidden.Add(BareTool(AgyTools.RunTool));
            servers[TerminalMcp.Server] = Common(new JsonObject
            {
                ["url"] = url.TrimEnd('/') + TerminalMcp.Path,
                ["http_headers"] = new JsonObject { [TerminalMcp.TokenHeader] = token },
            }, hidden);
        }
        string? orchestrationName = null;
        var all = new List<(string Name, JsonObject Entry, IReadOnlyList<string> Hidden)>();
        if (orchestration is var (oName, oEntry)) all.Add((oName, oEntry, [ClaudeArgs.WorkRevertTool]));
        foreach (var (name, entry) in roomServers) all.Add((name, entry, []));
        foreach (var (name, entry, hidden) in all)
        {
            if (servers.ContainsKey(name) || !ClaudeArgs.IsServerName(name)) continue;
            var (def, serverEnv, why) = Convert(entry, inherited);
            if (why is not null)
            {
                warnings.Add($"{name}: {why} — 이번 실행은 빼고 돕니다.");
                continue;
            }
            // 두 서버가 같은 이름에 다른 값을 쓰면 뒤 서버를 붙이지 않는다 (app-server 환경은 하나)
            var names = (def["env_vars"] as JsonArray ?? []).Select(n => (string?)n).OfType<string>().ToList();
            var need = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in names) need[n] = serverEnv.TryGetValue(n, out var v) ? v : inherited(n) ?? "";
            if (need.FirstOrDefault(kv => required.TryGetValue(kv.Key, out var had) && had != kv.Value) is { Key: not null } clash)
            {
                warnings.Add($"{name}: 환경 변수 {clash.Key}를 앞 서버와 다른 값으로 써서 이번 실행은 빼고 돕니다.");
                continue;
            }
            foreach (var (k, v) in need) required[k] = v;
            foreach (var (k, v) in serverEnv) env[k] = v;
            foreach (var n in names) envNames.Add(n);
            if (ChildEnvironment.UnfilledIn(entry.ToJsonString()) is { Count: > 0 } keys) warnings.Add($"{name}: {UnfilledKeys(keys)}");
            servers[name] = Common(def, hidden);
            if (orchestration is { } o && name == o.Name) orchestrationName = name;
        }
        return new ServerSet(servers, env, envNames, orchestrationName, new Dictionary<string, string>(StringComparer.Ordinal), warnings);
    }

    /// <summary>API 키를 부르지만 받지 못하는 서버의 알림 문구 (Claude 방도 같이 쓴다).</summary>
    internal static string UnfilledKeys(IReadOnlyList<string> names) =>
        $"API 키는 지휘자에 넘기지 않아 {string.Join(", ", names)} 값을 받지 못합니다 — 그 서버의 인증이 안 될 수 있습니다.";

    /// <summary>mcp__서버__도구 → 도구.</summary>
    private static string BareTool(string tool) => tool[(tool.IndexOf("__", 5, StringComparison.Ordinal) + 2)..];

    /// <summary>모든 서버 공통: 시작 실패가 턴을 막지 않게, 모든 도구 호출을 호스트에 묻게, 숨길 도구.</summary>
    private static JsonObject Common(JsonObject def, IReadOnlyList<string> hidden)
    {
        def["required"] = false;
        def["default_tools_approval_mode"] = "prompt";
        def["disabled_tools"] = new JsonArray([.. hidden.Distinct().Select(t => (JsonNode?)t)]);
        return def;
    }

    /// <summary>
    /// Claude .mcp.json 항목 → Codex 서버 정의. stdio는 command · args · env_vars(이름 — 값은 app-server 환경으로), http는 url · http_headers.
    /// env의 <c>${이름}</c> · <c>${이름:-기본}</c>은 여기서 푼다 (Claude가 풀던 것). 물려받은 값과 같으면 환경에 넣지 않고 이름만 넘긴다.
    /// 앱만 넣는 agy · 작업 모드 변수는 지운다 (Codex 방은 작업 모드를 쓰지 않음). 실패면 까닭.
    /// </summary>
    internal static (JsonObject Def, Dictionary<string, string> Env, string? Why) Convert(JsonObject entry, Func<string, string?> inherited)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var type = (string?)entry["type"];
        if (type == "http" || type is null && entry["url"] is not null)
        {
            if ((string?)entry["url"] is not { Length: > 0 } url) return ([], env, "http 서버에 url이 없습니다");
            var def = new JsonObject { ["url"] = Expand(url, inherited) };
            if (entry["headers"] is JsonObject headers)
            {
                var h = new JsonObject();
                foreach (var (k, v) in headers) if ((string?)v is { } value) h[k] = Expand(value, inherited);
                def["http_headers"] = h;
            }
            return (def, env, null);
        }
        if (type is not (null or "stdio")) return ([], env, $"모르는 전송 방식({type})입니다");
        if ((string?)entry["command"] is not { Length: > 0 } command) return ([], env, "command가 없습니다");
        var stdio = new JsonObject { ["command"] = Expand(command, inherited) };
        if (entry["args"] is JsonArray args) stdio["args"] = new JsonArray([.. args.Select(a => (JsonNode?)Expand((string?)a ?? "", inherited))]);
        var names = new List<string>();
        foreach (var (key, raw) in entry["env"] as JsonObject ?? [])
        {
            if (key.StartsWith(ChatContract.AgyPrefix, StringComparison.OrdinalIgnoreCase) || key.StartsWith(ChatContract.WorkPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            var value = Expand((string?)raw ?? "", inherited);
            var had = inherited(key);
            if (had == value || had is null && value.Length == 0)
            {
                if (had is not null) names.Add(key);
                continue;
            }
            if (IsReserved(key)) return ([], env, $"app-server 환경 변수 {key}를 바꿔야 하는 서버입니다");
            env[key] = value;
            names.Add(key);
        }
        stdio["env_vars"] = new JsonArray([.. names.Select(n => (JsonNode?)n)]);
        stdio["env"] = new JsonObject();
        return (stdio, env, null);
    }

    /// <summary><c>${이름}</c> · <c>${이름:-기본}</c>을 물려받은 환경 값으로.</summary>
    internal static string Expand(string value, Func<string, string?> inherited) =>
        Placeholder().Replace(value, m => inherited(m.Groups[1].Value) is { Length: > 0 } v ? v : m.Groups[2].Success ? m.Groups[2].Value : "");

    [GeneratedRegex(@"\$\{([A-Za-z_][A-Za-z0-9_]*)(?::-([^}]*))?\}")]
    private static partial Regex Placeholder();

    /// <summary>같은 이름 서버를 덮을 때 빈 값으로 지울 수 있는 키 — 그 밖의 키가 실효 설정 쪽에만 있으면 방 서버 이름을 바꿔 붙인다.</summary>
    private static readonly Dictionary<string, Func<JsonNode>> Clearable = new(StringComparer.Ordinal)
    {
        ["env_vars"] = () => new JsonArray(), ["env"] = () => new JsonObject(), ["tools"] = () => new JsonObject(),
        ["enabled_tools"] = () => new JsonArray(), ["disabled_tools"] = () => new JsonArray(), ["args"] = () => new JsonArray(),
        ["http_headers"] = () => new JsonObject(), ["env_http_headers"] = () => new JsonObject(), ["enabled"] = () => true,
    };

    /// <summary>
    /// <c>config/read</c> 실효 설정 + 방 서버 → 스레드 config. 실효 설정의 서버 중 방이 붙이지 않는 이름은 <c>enabled = false</c>, 같은 이름은 방 정의로 덮되
    /// 실효 설정 쪽에만 있는 키는 빈 값으로(G3: env_vars를 안 덮으면 프로젝트 정의의 이름이 자식에 남는다), 빈 값으로 못 지우는 키(전송이 다름 등)가 남으면
    /// 방 서버를 <c>&lt;이름&gt;-hb</c>로 바꿔 붙인다. 최상위 <c>profile</c> · <c>default_permissions</c>가 있거나 앱 단계에 같은 이름 권한 프로필이 있거나
    /// 표 모양이 다르면 Refusal (단계와 섞임 — 덮어 이기는지 재지 못함).
    /// <c>shell_environment_policy.exclude</c>는 실효 설정의 목록 ∪ 방 env 이름. 실효 설정의 MCP env 값(비밀)은 돌려주는 config에 옮기지 않는다.
    /// </summary>
    public static (JsonObject? Config, ServerSet? Set, string? Refusal) Shape(JsonObject effective, ServerSet set, PermissionLevel level, JsonObject? appProfile)
    {
        if (effective["profile"] is { } profile && !(profile is JsonValue pv && pv.TryGetValue<string>(out var p) && p.Length == 0) || effective["default_permissions"] is JsonValue)
            return (null, null, "사용자 Codex 설정의 profile · default_permissions가 방 권한 단계와 섞여 멈췄습니다 — 그 키를 빼거나 Claude 방을 쓰세요.");
        // 스레드 config는 표 단위로 깊게 합쳐진다 — 같은 이름 권한 프로필이 있으면 그 키(쓰기 루트 등)가 앱 프로필에 섞인다
        if (level == PermissionLevel.App && effective["permissions"] is JsonObject permissions && permissions[CodexPolicy.AppProfileName] is not null)
            return (null, null, $"사용자 Codex 설정에 권한 프로필 permissions.{CodexPolicy.AppProfileName}가 있어 앱 단계 프로필과 섞여 멈췄습니다 — 그 표를 빼거나 명령 단계로 쓰세요.");
        if (effective["mcp_servers"] is { } m && m is not JsonObject || effective["shell_environment_policy"] is { } sep && sep is not JsonObject)
            return (null, null, "Codex 설정의 mcp_servers · shell_environment_policy 모양이 달라 멈췄습니다.");
        var servers = new JsonObject();
        var original = new Dictionary<string, string>(set.Original, StringComparer.Ordinal);
        var orchestration = set.Orchestration;
        var theirs = effective["mcp_servers"] as JsonObject ?? [];
        foreach (var (name, node) in set.Servers)
        {
            var def = (JsonObject)node!.DeepClone();
            var actual = name;
            if (theirs[name] is JsonObject other)
            {
                var leftover = other.Select(p => p.Key).Where(k => !def.ContainsKey(k) && !Clearable.ContainsKey(k)).ToList();
                if (leftover.Count > 0)
                {
                    actual = name + "-hb";
                    if (theirs.ContainsKey(actual) || set.Servers.ContainsKey(actual))
                        return (null, null, $"MCP 서버 '{name}'이 사용자 · 프로젝트 Codex 설정과 겹쳐 붙일 이름을 찾지 못했습니다.");
                    original[actual] = name;
                    if (orchestration == name) orchestration = actual;
                }
                else
                    foreach (var key in other.Select(p => p.Key).Where(k => !def.ContainsKey(k)))
                        def[key] = Clearable[key]();
            }
            servers[actual] = def;
        }
        var ours = (JsonObject)servers.DeepClone();
        foreach (var (name, _) in theirs)
            if (!servers.ContainsKey(name)) servers[name] = new JsonObject { ["enabled"] = false };

        var exclude = new List<string>();
        foreach (var e in effective["shell_environment_policy"]?["exclude"] as JsonArray ?? [])
            if (e is JsonValue ev && ev.TryGetValue<string>(out var s)) exclude.Add(s);
        foreach (var n in set.EnvNames) if (!exclude.Contains(n, StringComparer.OrdinalIgnoreCase)) exclude.Add(n);

        var config = new JsonObject
        {
            ["web_search"] = "live",
            ["notify"] = new JsonArray(),
            ["windows"] = new JsonObject { ["sandbox"] = "unelevated" },
            ["mcp_servers"] = servers,
            ["shell_environment_policy"] = new JsonObject { ["exclude"] = new JsonArray([.. exclude.Select(x => (JsonNode?)x)]) },
        };
        if (level == PermissionLevel.App)
        {
            if (appProfile is null) return (null, null, "앱 단계 권한 프로필을 만들지 못했습니다.");
            config["default_permissions"] = CodexPolicy.AppProfileName;
            config["permissions"] = new JsonObject { [CodexPolicy.AppProfileName] = appProfile.DeepClone() };
        }
        return (config, set with { Servers = ours, Orchestration = orchestration, Original = original }, null);
    }
}
