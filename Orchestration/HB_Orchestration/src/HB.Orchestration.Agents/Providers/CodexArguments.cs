using System.Text;
using HB.Orchestration.Agents.Work;
using HB.Orchestration.Shared;
using Microsoft.Extensions.AI;

namespace HB.Orchestration.Agents.Providers;

/// <summary><c>codex exec</c>의 명령줄 인자와 자식 프로세스 환경 — 읽기 전용 리뷰(<see cref="Review"/>)와 작업 실행(<see cref="Work"/>).</summary>
public static class CodexArguments
{
    /// <summary>
    /// 끄는 Codex 기능 — 셸 샌드박스(-s read-only) 밖에서 도는 도구
    /// + 리뷰에 필요 없는 하위 에이전트 · 이미지 생성 (2026-10-29 0단계에서 받아들임 확인).
    /// </summary>
    public static readonly IReadOnlyList<string> DisabledFeatures =
        ["apps", "plugins", "remote_plugin", "browser_use", "browser_use_external", "computer_use", "in_app_browser", "multi_agent", "image_generation"];

    /// <summary>
    /// developer_instructions는 명령줄 인자로 간다 — Windows 명령줄 상한(32,767자)에 닿기 전에 막는다.
    /// 넘으면 조용히 자리를 옮기지 않고 실패한다 (시스템 프롬프트 자리가 바뀌면 리뷰 조건이 달라진다).
    /// 길이는 Windows 인자 인코딩(따옴표 · 그 앞 역슬래시를 한 번 더 이스케이프) 뒤의 상한으로 잰다 (/cross-review b476ab3099 1-F2).
    /// </summary>
    public const int MaxInstructionsChars = 24_000;

    /// <summary>TOML 문자열이 Windows 명령줄 인자가 됐을 때의 길이 상한 (따옴표 · 역슬래시마다 한 글자씩 더).</summary>
    public static int CommandLineLength(string tomlValue) => tomlValue.Length + tomlValue.Count(c => c is '"' or '\\') + 2;

    /// <summary>명령줄 전체(실행 파일 + 인자, Windows 인코딩 길이) 상한 — Windows 상한 32,767자 전에 실행 전 거절.</summary>
    public const int MaxCommandLineChars = 30_000;

    /// <summary>
    /// 명령줄 인자 (프롬프트는 stdin <c>-</c>). 사용자 설정(~/.codex/config.toml)은 읽지 않는다 — 그 안의 MCP 서버 · 훅이 붙지 않게.
    /// 그래서 Windows 샌드박스도 여기서 고른다: unelevated (MXC는 git이 작업 폴더로 chdir 하지 못함, HB_Chat 실측).
    /// --ephemeral: ~/.codex/sessions에 명령 출력(소스 사본)이 든 세션 기록을 남기지 않는다 (0단계 확인).
    /// </summary>
    /// <param name="imageFiles">그림 파일 (절대 경로). 그림마다 -i를 되풀이한다 — -i는 값을 여러 개 받으므로 끝의 -(stdin) 바로 앞에 두지 않는다.</param>
    public static List<string> Review(CodexCliSettings s, ReasoningEffort? effort, string system, string workspace, string? schemaFile, string? evidenceHost = null, ReviewEvidenceSource? evidenceSource = null,
        IReadOnlyList<string>? imageFiles = null, IReadOnlyList<string>? skillRules = null)
    {
        var args = new List<string>
        {
            "exec", "--json", "--ephemeral", "--ignore-user-config",
            "-c", "windows.sandbox=\"unelevated\"",
            // 서버 쪽 웹 검색 — 기능 플래그가 아니라 --disable로는 꺼지지 않는다 (HB_Chat sub_security 9b151bf46c C2)
            "-c", "web_search=\"disabled\"",
            // CODEX_HOME의 저장된 인증이 API 키여도 쓰지 않는다 — 구독 로그인만 (/cross-review b476ab3099 1-N3, 0.165.0에서 받아들임 실측)
            "-c", "forced_login_method=\"chatgpt\"",
            // 명령 출력이 모델에 갈 때의 상한. 기본 약 1만 토큰이고, 작업 폴더 안내의 바깥 · 안쪽 max_output_tokens와 함께 올려야 풀린다 (0.165.0 실측)
            "-c", "tool_output_token_limit=120000",
            "-s", "read-only", "--skip-git-repo-check", "-C", workspace,
        };
        foreach (var image in imageFiles ?? []) args.AddRange(["-i", image]);
        args.AddRange(["-m", s.Model]);
        foreach (var feature in DisabledFeatures) args.AddRange(["--disable", feature]);
        args.AddRange(Isolation(skillRules));
        if (evidenceHost is not null)
            args.AddRange(CodexEvidence.ServerArguments(evidenceHost, workspace, evidenceSource));
        if (EffortName(effort) is { } e) args.AddRange(["-c", "model_reasoning_effort=" + TomlString(e)]);
        if (!string.IsNullOrWhiteSpace(system)) args.AddRange(["-c", "developer_instructions=" + TomlString(system)]);
        if (schemaFile is not null) args.AddRange(["--output-schema", schemaFile]);
        args.Add("-");
        return args;
    }

    /// <summary>
    /// 작업 실행 인자. 지금 <see cref="Review"/>와 다른 것: -s workspace-write · 네트워크 끔 · 셸 켬(features.shell_tool=false 없음) · 자료 도구 없음 · 붙일 서버.
    /// %TEMP% 쓰기는 막지 않는다 (확정 P4 이후 2 — 카드 · 결과에 경고). 서버 env 값은 명령줄에 싣지 않는다 — 이름만 env_vars로, 값은 Codex 환경으로
    /// (<see cref="WorkEnvironment"/>), 그리고 셸에서는 shell_environment_policy.exclude로 가린다 (2026-12-05 실측 M2-b3).
    /// 쓰기 MCP 도구는 default_tools_approval_mode="approve"가 있어야 exec에서 돈다 (실측 R1), 서버는 required로 — 안 뜨면 작업 전에 멈춘다 (실측 M4).
    /// </summary>
    public static List<string> Work(CodexCliSettings s, ReasoningEffort? effort, string system, WorkExecSpec spec, IReadOnlyList<string>? imageFiles = null,
        IReadOnlyList<string>? skillRules = null)
    {
        var args = new List<string>
        {
            "exec", "--json", "--ephemeral", "--ignore-user-config",
            "-c", "windows.sandbox=\"unelevated\"",
            "-c", "web_search=\"disabled\"",
            "-c", "forced_login_method=\"chatgpt\"",
            "-c", "tool_output_token_limit=120000",
            "-s", "workspace-write", "--skip-git-repo-check", "-C", spec.Workdir,
            "-c", "sandbox_workspace_write.network_access=false",
            // --ignore-user-config여도 git 루트 ~ workdir의 AGENTS.md를 읽는다 (0.174.0 실측) — 방 규칙 사본이 역할 프롬프트와 부딪히지 않게 끈다
            "-c", "project_doc_max_bytes=0",
        };
        foreach (var image in imageFiles ?? []) args.AddRange(["-i", image]);
        args.AddRange(["-m", s.Model]);
        foreach (var feature in DisabledFeatures) args.AddRange(["--disable", feature]);
        args.AddRange(Isolation(skillRules));
        var envNames = new List<string>();
        foreach (var server in spec.Servers)
        {
            var key = "mcp_servers." + server.Name;
            args.AddRange(["-c", $"{key}.command={TomlString(server.Command)}",
                "-c", $"{key}.args=[{string.Join(",", server.Args.Select(TomlString))}]",
                "-c", $"{key}.required=true",
                "-c", $"{key}.default_tools_approval_mode=\"approve\""]);
            if (server.StartupTimeoutSec is { } startup) args.AddRange(["-c", $"{key}.startup_timeout_sec={startup}"]);
            if (server.Env.Count > 0)
            {
                args.AddRange(["-c", $"{key}.env_vars=[{string.Join(",", server.Env.Keys.Select(TomlString))}]"]);
                envNames.AddRange(server.Env.Keys);
            }
        }
        if (envNames.Count > 0) args.AddRange(["-c", $"shell_environment_policy.exclude=[{string.Join(",", envNames.Select(TomlString))}]"]);
        if (EffortName(effort) is { } e) args.AddRange(["-c", "model_reasoning_effort=" + TomlString(e)]);
        if (!string.IsNullOrWhiteSpace(system)) args.AddRange(["-c", "developer_instructions=" + TomlString(system)]);
        args.Add("-");
        return args;
    }

    /// <summary>
    /// 개인 스킬과 하위 에이전트 끄기. --ignore-user-config여도 ~/.agents/skills의 스킬이 들어오고, --disable multi_agent여도 spawn_agent 도구가 남는다 (0.179.0 실측).
    /// 목록을 꺼도 글 속 $이름은 스킬 본문을 붙이므로 스킬마다 끈다 (<see cref="CodexSkills"/>).
    /// </summary>
    private static List<string> Isolation(IReadOnlyList<string>? skillRules)
    {
        List<string> args = ["--no-subagents", "-c", "skills.include_instructions=false", "-c", "skills.bundled.enabled=false"];
        if (skillRules is { Count: > 0 })
            args.AddRange(["-c", $"skills.config=[{string.Join(",", skillRules)}]"]);
        return args;
    }

    /// <summary>작업 실행 환경: <see cref="ChildEnvironment"/>(허용 목록) + 붙일 서버의 env 값 (서버끼리 이름이 겹치지 않는 것은 WorkServerRules가 확인했다).</summary>
    public static Dictionary<string, string?> WorkEnvironment(WorkExecSpec spec, IEnumerable<string>? currentNames = null)
    {
        var env = ChildEnvironment(currentNames);
        foreach (var server in spec.Servers)
            foreach (var (name, value) in server.Env) env[name] = value;
        return env;
    }

    /// <summary>실행 파일 + 인자의 Windows 명령줄 길이 (인자마다 따옴표 · 이스케이프를 넉넉히 센 상한 + 구분 공백).</summary>
    public static int TotalCommandLineLength(string executable, IReadOnlyList<string> args) =>
        CommandLineLength(executable) + args.Sum(a => CommandLineLength(a) + 1);

    /// <summary>MEAI 추론 강도 → CLI 값. none은 GetResponseAsync가 먼저 거절한다.</summary>
    private static string? EffortName(ReasoningEffort? effort) => effort switch
    {
        ReasoningEffort.Low => "low",
        ReasoningEffort.Medium => "medium",
        ReasoningEffort.High => "high",
        ReasoningEffort.ExtraHigh => "xhigh",
        AgentSettings.Max => "max",
        _ => null,
    };

    /// <summary>TOML 기본 문자열 (-c 값은 TOML로 읽힌다): 역슬래시 · 따옴표 · 제어 문자를 이스케이프.</summary>
    public static string TomlString(string value)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in value)
        {
            sb.Append(c switch
            {
                '\\' => "\\\\",
                '"' => "\\\"",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ when char.IsControl(c) => $"\\u{(int)c:X4}",
                _ => c.ToString(),
            });
        }
        return sb.Append('"').ToString();
    }

    /// <summary>
    /// 자식 프로세스 환경: <see cref="CodexEnvironment.Kept"/> 밖의 변수는 모두 지운다 — OPENAI_API_KEY로 API 과금에 넘어가지 않게,
    /// 그리고 샌드박스 셸 명령(env · Get-ChildItem Env:)으로 비밀이 모델 문맥에 들어가지 않게. 인증은 CODEX_HOME에서 읽는다.
    /// </summary>
    public static Dictionary<string, string?> ChildEnvironment(IEnumerable<string>? currentNames = null, bool npmMarker = true)
    {
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in currentNames ?? Environment.GetEnvironmentVariables().Keys.Cast<string>())
            if (!CodexEnvironment.Kept.Contains(name)) env[name] = null;
        if (npmMarker) env["CODEX_MANAGED_BY_NPM"] = "1"; // npm 감싸개(codex.js)가 넣는 값 — 업데이트 안내 판단용 (HB_Chat과 같음)
        return env;
    }
}
