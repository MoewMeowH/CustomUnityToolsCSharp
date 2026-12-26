using HB.Orchestration.Shared;

namespace HB.Chat;

/// <summary>방마다 고르는 권한 단계 (인자 표).</summary>
public enum PermissionLevel
{
    /// <summary>작업 폴더 읽기 · 검색 + hb-orchestration MCP.</summary>
    Read,
    /// <summary>읽기 + 작업 폴더 파일 편집 + 명령 실행(Bash · PowerShell). 명령은 실행 전에 방의 카드로 승인한다 (2차).</summary>
    Command,
    /// <summary>
    /// Claude 앱과 같은 쓰임: 편집 · 명령을 CLI auto 판정으로 묻지 않고 돌리고, 스킬 · 서브에이전트 · 폴더 밖 읽기를 쓴다.
    /// 카드가 필요한 도구만 ask 규칙으로 호스트에 보낸다 (<see cref="ClaudeArgs.AppAskTools"/>). 설정 "폴더 밖 쓰기 묻기"면 Write · Edit도 호스트에 와서
    /// 작업 폴더 밖만 카드로 묻는다 (<see cref="ClaudeArgs.AppWriteAskRule"/> · <see cref="WorkspaceStore.AppWrite"/>).
    /// </summary>
    App,
}

/// <summary>
/// 방 기록의 단계. 없앤 대화 · 편집 단계는 읽기로 읽는다 — 저장 파일을 그대로 열면서 권한이 말없이 오르지 않게.
/// 모르는 값은 오류로 둔다 (읽지 못한 색인은 덮어쓰지 않는다).
/// </summary>
public sealed class PermissionLevelConverter : System.Text.Json.Serialization.JsonConverter<PermissionLevel>
{
    public override PermissionLevel Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options) =>
        reader.TokenType == System.Text.Json.JsonTokenType.String ? reader.GetString()?.ToLowerInvariant() switch // 대소문자는 이전 변환기처럼 가리지 않는다
        {
            "chat" or "edit" or "read" => PermissionLevel.Read,
            "command" => PermissionLevel.Command,
            "app" => PermissionLevel.App,
            var other => throw new System.Text.Json.JsonException($"알 수 없는 권한 단계: {other}"),
        } : throw new System.Text.Json.JsonException("권한 단계는 글자여야 한다");

    public override void Write(System.Text.Json.Utf8JsonWriter writer, PermissionLevel value, System.Text.Json.JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}

/// <summary>
/// appsettings.json의 Chat 절. 개인 값은 appsettings.local.json(git 제외)에 둔다.
/// </summary>
public sealed class ChatOptions
{
    /// <summary>claude 실행 파일. 비우면 PATH에서 claude.exe를 찾고, 없으면 공식 설치 자리 %USERPROFILE%\.local\bin.</summary>
    public string? ClaudePath { get; set; }

    /// <summary>
    /// Codex CLI 실행 파일 (Codex 지휘자 방). 비우면 npm 전역 설치의 codex.exe(%APPDATA%\npm\…\vendor\…\codex.exe),
    /// 그다음 PATH의 codex.exe. 못 찾으면 null — Codex 방의 말이 "Codex CLI를 찾지 못함"으로 실패한다.
    /// </summary>
    public string? CodexPath { get; set; }

    /// <summary>Codex 홈 폴더 (세션 기록 sessions/ 가 있는 곳). 비우면 CODEX_HOME, 그다음 ~/.codex. 스레드 유실 확인에 쓴다.</summary>
    public string? CodexHome { get; set; }

    public string CodexHomeDir() =>
        !string.IsNullOrWhiteSpace(CodexHome) ? CodexHome.Trim()
        : Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } env ? env
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");

    public string? ResolveCodex()
    {
        if (PathSet(PathStore.Codex) is { } set) return set;
        // x64 · ARM64 판. npm이 PATH에 두는 codex.cmd는 cmd를 거쳐야 해서 쓰지 않는다
        foreach (var (package, triple) in new[] { ("codex-win32-x64", "x86_64-pc-windows-msvc"), ("codex-win32-arm64", "aarch64-pc-windows-msvc") })
        {
            var npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "node_modules", "@openai", "codex",
                "node_modules", "@openai", package, "vendor", triple, "bin", "codex.exe");
            if (File.Exists(npm)) return npm;
        }
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "codex.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    /// <summary>방 색인 · 만든 MCP 설정을 두는 폴더. 비우면 %LOCALAPPDATA%/HB_Chat.</summary>
    public string? DataDir { get; set; }

    /// <summary>Claude 세션 기록 폴더. 비우면 ~/.claude/projects (CLAUDE_CONFIG_DIR가 있으면 그 아래). 지휘자 할 일 폴더는 이 폴더 옆의 tasks로 본다 (3차 b).</summary>
    public string? ClaudeProjectsDir { get; set; }

    /// <summary>작업 폴더 허용 목록 (이름 → 절대 경로). 방은 이 이름으로만 고른다.</summary>
    public Dictionary<string, string> Workspaces { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>고를 수 있는 모델 (claude --model 값). 설정 바인딩이 목록에 덧붙이므로 기본값은 비워 두고 <see cref="ModelList"/>가 채운다.</summary>
    public List<string> Models { get; set; } = [];

    public string DefaultModel { get; set; } = "opus";

    /// <summary>
    /// 방 서브에이전트의 추론 강도 (claude 2.1.316 CLAUDE_CODE_SUBAGENT_EFFORT, <see cref="RoomEffort.Levels"/>). 정의에 effort가 없는 서브에이전트에만 걸린다.
    /// 비우면 넣지 않는다 — 방 강도를 그대로 이어받는다. 목록 밖 값이면 그 방 실행이 오류로 끝난다 (<see cref="ClaudeArgs.RunEnvironment"/>).
    /// </summary>
    public string? SubagentEffort { get; set; } = "medium";

    /// <summary>
    /// Claude 방의 자동 압축 창 (claude --autocompact, 토큰). 실제 압축은 창보다 약 3.3만 아래에서 걸린다 — 283000이면 약 25만 (CLI 기본은 창 40만 · 약 36.7만).
    /// 0이면 넣지 않는다 (CLI 기본값). <see cref="ClaudeArgs.MinAutoCompactWindow"/>보다 작으면 그 방 실행이 오류로 끝난다.
    /// </summary>
    public int AutoCompactWindow { get; set; } = 283_000;

    /// <summary>읽기 · 명령 단계에 붙이는 MCP 서버 이름 (작업 폴더 .mcp.json의 항목).</summary>
    public string McpServer { get; set; } = "hb-orchestration";

    /// <summary>대시보드 주소 (방 화면의 "대시보드에서 보기" 링크). 비우면 링크 없음.</summary>
    public string? DashboardUrl { get; set; }

    /// <summary>
    /// 지휘자 브라우저가 로컬이어도 열지 못하는 포트 — 이 앱 · 대시보드 화면을 열면 같은 출처라 자기 승인 카드를 누를 수 있다
    ///. 이 앱이 듣는 포트 · DashboardUrl 포트는 따로 더한다. 기본은 사용자 앱 5290(시험 서버에서도 막히게).
    /// </summary>
    public int[] BrowserBlockedPorts { get; set; } = [5290];

    /// <summary>스티커 설정을 읽을 대시보드 폴더 (appsettings.json · appsettings.local.json의 Dashboard:Stickers). 비우면 글자 배지.</summary>
    public string? StickerSettingsDir { get; set; }

    /// <summary>
    /// 승인 · 질문 카드가 답을 기다리는 시간(초). 넘으면 거절(질문은 답 없음)로 끝낸다. 3차 a부터 승인은 stdio 호스트라 claude 쪽 제한이 없다
    /// (130초 늦은 답도 받음 — 3차 0번 실측) — 이 값만 대기를 정한다. 기본 570초는 2-1의 훅 제한(600초)에 맞췄던 값을 그대로 둔 것.
    /// </summary>
    public int ApprovalTimeoutSeconds { get; set; } = 570;

    /// <summary>run_mode 호출 기록 (외부 에이전트 말풍선). 비우면 HB_ORCH_LOG_PATH 또는 %LOCALAPPDATA%/HB_Orchestration/calls.jsonl. 대시보드 Dashboard:LogPath를 바꿨으면 같은 값으로.</summary>
    public string? CallLogPath { get; set; }

    public string CallLogFile => string.IsNullOrWhiteSpace(CallLogPath) ? CallLog.DefaultPath : CallLogPath.Trim();

    /// <summary>지휘자 표정 → 스티커 태그 (상태 이름 Idle · Thinking · Writing · Tool · Approval · Question · Done · Failed · Stopped · Sleep). 없는 상태는 기본값 (<see cref="FaceCatalog"/>).</summary>
    public Dictionary<string, string> Expressions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> ModelList => Models.Count > 0 ? Models : ["opus", "sonnet", "haiku"];

    public string DataFolder =>
        string.IsNullOrWhiteSpace(DataDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HB_Chat")
            : DataDir.Trim();

    public string ProjectsRoot =>
        string.IsNullOrWhiteSpace(ClaudeProjectsDir) ? ClaudeTranscriptReader.DefaultProjectsRoot() : ClaudeProjectsDir.Trim();

    /// <summary>
    /// 지휘자 할 일 폴더 (세션마다 <c>&lt;세션 ID&gt;/*.json</c>, 3차 b). 세션 기록 폴더(projects) 옆의 tasks — 기본 ~/.claude/tasks
    /// (CLAUDE_CONFIG_DIR를 쓰면 그 아래, ClaudeProjectsDir를 정하면 그 옆). 위치를 정하지 못하면 null — 단계 표시만 빠진다.
    /// </summary>
    public string? TasksRoot => BesideProjects("tasks");

    /// <summary>CLI가 고치기 전 파일 사본을 두는 폴더 (세션마다 <c>&lt;세션 ID&gt;/</c>) — 세션 기록 폴더 옆. 위치를 정하지 못하면 null.</summary>
    public string? FileHistoryRoot => BesideProjects("file-history");

    private string? BesideProjects(string name)
    {
        try
        {
            return Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(ProjectsRoot))) is { Length: > 0 } parent
                ? Path.Combine(parent, name) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// 앱에서 더한 작업 폴더 (3차 d, 데이터 폴더 workspaces.json). 설정에서 바인딩하지 않고 켤 때 Program이 채운다 — 없으면(테스트) 설정 파일 것만.
    /// </summary>
    [Microsoft.Extensions.Configuration.ConfigurationKeyName("__app_workspaces_not_bound__")]
    public WorkspaceStore? AppWorkspaces { get; set; }

    /// <summary>작업 폴더 이름 → 경로: 설정 파일(Chat:Workspaces) 먼저, 그다음 앱에서 더한 것. 목록에 없으면 null.</summary>
    public string? WorkspacePath(string? name) =>
        name is null ? null
        : Workspaces.TryGetValue(name, out var path) && !string.IsNullOrWhiteSpace(path) ? path.Trim()
        : AppWorkspaces?.PathOf(name);

    /// <summary>워크트리 방 폴더를 만들 곳 (Chat:WorktreeRoot). 비우면 <c>%USERPROFILE%\HB_Worktrees</c>.</summary>
    public string? WorktreeRoot { get; set; }

    /// <summary>워크트리 방 폴더의 부모 — <see cref="WorktreeRoot"/>(없으면 화면에서 고른 것)를 푼 절대 경로.</summary>
    public string WorktreeFolder => Path.TrimEndingDirectorySeparator(Path.GetFullPath(PathSet(PathStore.Worktrees)
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "HB_Worktrees")));

    /// <summary>새 방 화면 · 설정 화면에 보일 작업 폴더 전체 (설정 파일 것 먼저).</summary>
    public IReadOnlyList<WorkspaceEntry> AllWorkspaces =>
        AppWorkspaces?.All() ?? [.. Workspaces.Where(p => !string.IsNullOrWhiteSpace(p.Value)).Select(p => new WorkspaceEntry(p.Key, p.Value.Trim(), true))];

    /// <summary>
    /// 앱 단계 폴더 밖 쓰기 설정 (데이터 폴더 app-writes.json — 묻기 · 늘 허용 폴더). 켤 때 Program이 채운다. 없으면(테스트) 묻기 · 늘 허용 없음.
    /// </summary>
    [Microsoft.Extensions.Configuration.ConfigurationKeyName("__app_writes_not_bound__")]
    public AppWriteStore? AppWrites { get; set; }

    /// <summary>앱 단계 폴더 밖 쓰기를 카드로 묻는지 (<see cref="AppWrites"/>가 없으면 묻기).</summary>
    public bool AskAppWrites => AppWrites?.Ask ?? true;

    /// <summary>앱에서 더한 MCP 서버 (데이터 폴더 mcp-servers.json). 켤 때 Program이 채운다.</summary>
    [Microsoft.Extensions.Configuration.ConfigurationKeyName("__app_mcp_not_bound__")]
    public AppMcpStore? AppMcp { get; set; }

    /// <summary>설정 화면에서 고른 경로 (데이터 폴더 paths.json). 켤 때 Program이 채운다.</summary>
    [Microsoft.Extensions.Configuration.ConfigurationKeyName("__app_paths_not_bound__")]
    public PathStore? AppPaths { get; set; }

    /// <summary>화면에서도 고를 수 있는 경로(<see cref="PathStore"/>의 이름)의 설정 파일 값과 그 키. 설정 파일에 없는 것은 둘 다 null.</summary>
    public (string? Value, string? Key) PathInFile(string name)
    {
        var (value, key) = name switch
        {
            PathStore.Claude => (ClaudePath, "Chat:ClaudePath"),
            PathStore.Codex => (CodexPath, "Chat:CodexPath"),
            PathStore.Unity => (UnityCliPath, "Chat:UnityCliPath"),
            PathStore.Agy => (AgyPath, "Chat:AgyPath"),
            PathStore.Worktrees => (WorktreeRoot, "Chat:WorktreeRoot"),
            PathStore.AgyRelay => (AgyRelayDir, "Chat:AgyRelayDir"),
            _ => ((string?)null, (string?)null),
        };
        return (string.IsNullOrWhiteSpace(value) ? null : value.Trim(), key);
    }

    /// <summary>정해 둔 경로: 설정 파일 먼저, 그다음 화면에서 고른 것. 없으면 null — 자동 · 기본 자리.</summary>
    public string? PathSet(string name) => PathInFile(name).Value ?? AppPaths?.Get(name);

    // ---- Unity 프로젝트 ----

    /// <summary>설정 파일의 Unity 프로젝트 이름 → 경로 (작업 폴더와 같은 모양). 앱에서 더한 것은 <see cref="AppUnityProjects"/>.</summary>
    public Dictionary<string, string> UnityProjects { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>앱에서 더한 Unity 프로젝트 (데이터 폴더 unity-projects.json, 작업 폴더와 같은 검사). 켤 때 Program이 채운다.</summary>
    [Microsoft.Extensions.Configuration.ConfigurationKeyName("__app_unity_projects_not_bound__")]
    public WorkspaceStore? AppUnityProjects { get; set; }

    /// <summary>Unity CLI 실행 파일 (`unity mcp`를 띄운다). 비우면 %LOCALAPPDATA%\Unity\bin\unity.exe, 없으면 PATH의 unity.</summary>
    public string? UnityCliPath { get; set; }

    /// <summary>Unity 프로젝트 이름 → 경로 (설정 파일 먼저). 없으면 null.</summary>
    public string? UnityProjectPath(string? name) =>
        name is null ? null
        : UnityProjects.TryGetValue(name, out var path) && !string.IsNullOrWhiteSpace(path) ? path.Trim()
        : AppUnityProjects?.PathOf(name);

    /// <summary>실측 전용으로 표시한 Unity 프로젝트인지 (설정 파일 항목도 표시는 앱 저장소에 둔다).</summary>
    public bool IsMeasureUnity(string name) => AppUnityProjects?.IsMeasure(name) ?? false;

    public IReadOnlyList<WorkspaceEntry> AllUnityProjects =>
        AppUnityProjects?.All() ?? [.. UnityProjects.Where(p => !string.IsNullOrWhiteSpace(p.Value)).Select(p => new WorkspaceEntry(p.Key, p.Value.Trim(), true))];

    /// <summary>
    /// 실측 전용으로 표시한 Unity 프로젝트 중 지금 쓸 수 있는 것 (있는 폴더 · 앱 항목은 연결과 같은 검사) — 앱 방은 연결 없이
    /// 규칙 목록으로 받고, 그 안 Write · Edit는 묻지 않는다. 표시를 끄면 바로 빠지게 실행 때마다 읽는다.
    /// </summary>
    public IReadOnlyList<MeasureUnity> MeasureUnityProjects() =>
        [.. AllUnityProjects
            .Where(u => IsMeasureUnity(u.Name) && Directory.Exists(u.Path) && (u.FromConfig || AppUnityProjects?.WhyUnusable(u.Path) is null))
            .Select(u => new MeasureUnity(u.Name, u.Path, UnityEditorVersion(u.Path)))];

    /// <summary>ProjectSettings/ProjectVersion.txt의 m_EditorVersion (예: 6000.3.23f1). 못 읽거나 모양이 다르면 null — 규칙 글에 들어가므로 판 모양만 받는다.</summary>
    public static string? UnityEditorVersion(string project)
    {
        try
        {
            foreach (var line in File.ReadLines(Path.Combine(project, "ProjectSettings", "ProjectVersion.txt")))
                if (line.StartsWith("m_EditorVersion:", StringComparison.Ordinal))
                    return line["m_EditorVersion:".Length..].Trim() is { Length: > 0 and <= 40 } v && v.All(c => char.IsAsciiLetterOrDigit(c) || c == '.') ? v : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>unity.exe 경로. 못 찾으면 null — 그 방 실행에 Unity 연결을 붙이지 않는다.</summary>
    public string? ResolveUnityCli()
    {
        if (PathSet(PathStore.Unity) is { } set) return File.Exists(set) ? set : null;
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Unity", "bin", "unity.exe");
        if (File.Exists(local)) return local;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "unity.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    // ---- agy(Antigravity CLI) 헤드리스 실행 ----

    /// <summary>agy 실행 파일 (버전 확인 · agy_run · 카나리). 비우면 %LOCALAPPDATA%\agy\bin\agy.exe, 없으면 PATH의 agy.exe.</summary>
    public string? AgyPath { get; set; }

    /// <summary>
    /// agy 중계 폴더 (그 아래 current — agy_run · 카나리, run_mode — HB_Orchestration agy_cli_*). 비우면 %SystemDrive%\agy_relay. 사용자 프로필 밖이어야 한다 —
    /// agy deny가 프로필을 막아야 하고, deny가 allow를 이겨서 프로필 안이면 agy가 중계 폴더에 쓰지 못한다.
    /// </summary>
    public string? AgyRelayDir { get; set; }

    public string AgyRelayFolder =>
        PathSet(PathStore.AgyRelay)
        ?? Path.Combine(Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) is { Length: > 0 } root ? root : @"C:\", "agy_relay");

    /// <summary>
    /// agy.exe 경로. 못 찾으면 null. 절대 경로만 — 앱이 agy를 자동으로 띄우므로 앱 현재 폴더 기준 상대 경로(설정 · PATH의 ".")로 다른 파일을 집지 않게.
    /// </summary>
    public string? ResolveAgy()
    {
        if (PathSet(PathStore.Agy) is { } set) return Path.IsPathFullyQualified(set) && File.Exists(set) ? set : null;
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");
        if (File.Exists(local)) return local;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (!Path.IsPathFullyQualified(dir.Trim().Trim('"'))) continue;
                var candidate = Path.Combine(dir.Trim().Trim('"'), "agy.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    /// <summary>claude 실행 파일 경로. 설정이 없고 PATH · %USERPROFILE%\.local\bin에서도 못 찾으면 "claude" (실행할 때 실패로 보인다).</summary>
    public string ResolveClaude()
    {
        if (PathSet(PathStore.Claude) is { } set) return set;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), OperatingSystem.IsWindows() ? "claude.exe" : "claude");
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        // 공식 설치 스크립트의 자리 — 설정 화면에서 막 설치하면 이 앱의 PATH에는 아직 없다
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", OperatingSystem.IsWindows() ? "claude.exe" : "claude");
        return File.Exists(local) ? local : "claude";
    }
}

/// <summary>실측 전용 Unity 프로젝트 하나 (<see cref="ChatOptions.MeasureUnityProjects"/>). Version은 에디터 판 — 못 읽으면 null.</summary>
public sealed record MeasureUnity(string Name, string Path, string? Version);
