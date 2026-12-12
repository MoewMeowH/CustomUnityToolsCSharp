using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HB.Chat;

/// <summary>
/// Codex 지휘자 방의 권한 단계 → app-server 스레드 인자 · 덮는 설정, 편집 요청 판정, 앱 단계 권한 프로필 (확정 4 · 6 · 15 · 16).
/// 읽기 = read-only + on-request(MCP 도구가 승인 요청으로 오게 — never면 모두 실패, 관문 G1), 명령 = workspace-write + untrusted(모든 명령이 카드, G8),
/// 앱 = 권한 프로필 hb(작업 폴더 쓰기 · 보호 경로 읽기만) + on-request.
/// </summary>
public static partial class CodexPolicy
{
    /// <summary>단계 → (approvalPolicy, sandbox). 앱 단계는 sandbox 대신 config의 권한 프로필.</summary>
    public static (string ApprovalPolicy, string? Sandbox) ThreadSettings(PermissionLevel level) => level switch
    {
        PermissionLevel.Read => ("on-request", "read-only"),
        PermissionLevel.Command => ("untrusted", "workspace-write"),
        PermissionLevel.App => ("on-request", null),
        _ => throw new ArgumentOutOfRangeException(nameof(level), level, "알 수 없는 권한 단계"),
    };

    /// <summary>
    /// app-server 기동 인자 <c>-c</c> — 사용자 설정이 단계 경계를 풀지 못하게 기동 때부터 덮는다 (셸 네트워크 끔 · 더 쓸 폴더 없음 · 웹 검색 live ·
    /// 알림 명령 없음 · unelevated 샌드박스 — MXC는 git이 작업 폴더로 chdir 하지 못함, 구성원과 같은 실측). %TEMP% 쓰기는 막지 않는다 (사용자 결정 "막지 않기").
    /// </summary>
    public static readonly IReadOnlyList<string> Overrides =
    [
        "sandbox_workspace_write.network_access=false",
        "sandbox_workspace_write.writable_roots=[]",
        "web_search=\"live\"",
        "notify=[]",
        "windows.sandbox=\"unelevated\"",
    ];

    /// <summary>앱 단계 권한 프로필 이름 (config.default_permissions).</summary>
    public const string AppProfileName = "hb";

    public enum EditVerdict { Allow, Card, Deny }

    /// <summary>
    /// 앱 단계 작업 폴더 안 편집 금지: <see cref="ClaudeArgs.AppDenied"/>의 작업 폴더 몫 + Codex 설정 · 스킬(.codex · .agents — 프로필은 읽기 전용으로 두는데
    /// 그 편집이 승인 요청으로 오면 허용하지 않는다). AGENTS.md는 Claude 앱 단계의 CLAUDE.md처럼 고칠 수 있다.
    /// </summary>
    public static readonly IReadOnlyList<string> AppWorkspaceDenied =
        [.. ClaudeArgs.AppDenied.Where(p => !p.StartsWith('~')), "**/.codex/**", "**/.agents/**"];

    /// <summary>
    /// 편집 판정이 작업 폴더 밖 경로에 쓰는 길: 명령 단계는 쓰기 카드 검사(<see cref="WorkspaceStore.WhyNoWrite(string?, string?)"/>),
    /// 앱 단계는 앱 쓰기 길(<see cref="WorkspaceStore.AppWrite(string?, string, string?, IEnumerable{string})"/>).
    /// </summary>
    public sealed record EditGuards(Func<string, string?> WhyNoWrite, Func<string, (WorkspaceStore.AppWriteRoute Route, string? Why)> AppWrite);

    /// <summary>
    /// Codex 편집(apply_patch) 승인 요청 판정. 경로마다 작업 폴더 기준으로 풀어 최종 경로(링크를 거치면 거절)로 보고, 하나라도 Deny면 전부 Deny,
    /// 아니면 하나라도 Card면 Card. 읽기 단계 · 경로 없음은 Deny.
    /// 명령 단계: 작업 폴더 안은 <see cref="ClaudeArgs.EditDenied"/> · git/편집기/실행 파일 이름이 아니면 Allow(카드 없음 — 확정 6), 밖은 쓰기 카드 길.
    /// 앱 단계: 작업 폴더 안은 <see cref="AppWorkspaceDenied"/> · 같은 이름 검사, 밖은 앱 쓰기 길.
    /// </summary>
    public static (EditVerdict Verdict, string? Why) JudgeEdit(PermissionLevel level, string workspace, IReadOnlyCollection<string> paths, EditGuards guards)
    {
        if (level == PermissionLevel.Read) return (EditVerdict.Deny, "읽기 단계 방은 파일을 고치지 않습니다.");
        if (paths.Count == 0) return (EditVerdict.Deny, "고칠 파일 경로를 알지 못했습니다.");
        var ws = WorkspaceStore.FinalFolder(workspace) ?? Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var card = false;
        foreach (var raw in paths)
        {
            string full;
            try { full = Path.GetFullPath(Path.IsPathRooted(raw) ? raw : Path.Combine(workspace, raw)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return (EditVerdict.Deny, $"경로 모양이 올바르지 않습니다: {raw}"); }
            if (WorkspaceStore.FinalWriteTarget(full, out var target) is { } why) return (EditVerdict.Deny, $"{why} ({raw})");
            if (WorkspaceStore.SameOrInside(target, ws))
            {
                var rel = Path.GetRelativePath(ws, target).Replace('\\', '/');
                var patterns = level == PermissionLevel.Command ? ClaudeArgs.EditDenied : AppWorkspaceDenied;
                if (patterns.FirstOrDefault(p => GlobMatch(rel, p)) is { } hit) return (EditVerdict.Deny, $"보호 경로라 고치지 않습니다 ({rel} — {hit}).");
                if (WorkspaceStore.InsideBlockedName(target) is { } name) return (EditVerdict.Deny, $"git · 편집기 설정이나 실행 파일이라 고치지 않습니다 ({name}).");
                continue;
            }
            if (level == PermissionLevel.Command)
            {
                if (guards.WhyNoWrite(full) is { } no) return (EditVerdict.Deny, no);
                card = true;
                continue;
            }
            var (route, routeWhy) = guards.AppWrite(full);
            switch (route)
            {
                case WorkspaceStore.AppWriteRoute.Deny: return (EditVerdict.Deny, routeWhy ?? "쓰지 않는 곳입니다.");
                case WorkspaceStore.AppWriteRoute.Card: card = true; break;
            }
        }
        return (card ? EditVerdict.Card : EditVerdict.Allow, null);
    }

    /// <summary>
    /// 작업 폴더 기준 상대 경로(<c>/</c> 구분)가 gitignore 모양 규칙에 맞는지 — <c>**/</c> 아무 폴더 · <c>/**</c> 아래 전부 · <c>*</c> 한 조각 · <c>?</c> 한 글자. 대소문자 무시.
    /// </summary>
    public static bool GlobMatch(string relative, string pattern)
    {
        var rx = new System.Text.StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern.AsSpan(i).StartsWith("**/")) { rx.Append("(?:.*/)?"); i += 2; }
            else if (pattern.AsSpan(i).StartsWith("/**")) { rx.Append("(?:/.*)?"); i += 2; }
            else if (pattern.AsSpan(i).StartsWith("**")) { rx.Append(".*"); i += 1; }
            else if (pattern[i] == '*') rx.Append("[^/]*");
            else if (pattern[i] == '?') rx.Append("[^/]");
            else rx.Append(Regex.Escape(pattern[i].ToString()));
        }
        return Regex.IsMatch(relative, rx.Append('$').ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>앱 단계 보호 경로 찾기 예산 (G2 실측: ToolWithCS 방문 5,183 · 18~42ms).</summary>
    public sealed record ScanBudget(int MaxVisits = 200_000, int MaxFound = 2_000, double MaxSeconds = 2);

    /// <summary>훑지 않는 폴더 — 크고 보호 경로가 없는 곳.</summary>
    private static readonly HashSet<string> SkipFolders = new(StringComparer.OrdinalIgnoreCase) { ".git", "node_modules", "bin", "obj", "Library", "Temp" };

    /// <summary>
    /// 앱 단계 권한 프로필: <c>:workspace</c>를 이어받아(.git · .agents · .codex는 읽기 전용으로 남음) 작업 폴더는 쓰기, 지금 있는 <c>.claude</c> 폴더 ·
    /// <c>.mcp*.json</c> 파일은 읽기만. glob은 받지 않아 정확한 경로로 나열한다 (관문 t5). 없는 경로를 넣으면 샌드박스가 그 자리에 빈 폴더를 만들어(G2) 있는 것만 —
    /// 단 루트 <c>.claude</c>는 없어도 넣는다 (빈 폴더가 생길 뿐, 새로 만든 프로젝트 훅을 막는다). 새로 만드는 <c>.mcp.json</c>은 막지 못한다 (받아들인 위험).
    /// 재분석 지점 폴더(링크 · 정션)는 들어가지 않는다. 예산을 넘으면 Refusal — 그 턴은 시작하지 않는다.
    /// </summary>
    public static (JsonObject? Profile, string? Refusal) AppProfile(string workspace, ScanBudget? budget = null)
    {
        budget ??= new ScanBudget();
        var roots = new JsonObject { ["."] = "write", [".claude"] = "read" };
        var found = 0;
        var visits = 0;
        var clock = Stopwatch.StartNew();
        var pending = new Stack<string>();
        pending.Push(workspace);
        const string tooBig = "작업 폴더가 커서 앱 단계 보호 경로를 다 찾지 못했습니다 — 이 방을 명령 단계로 내려 쓰세요.";
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(dir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var entry in entries)
            {
                if (++visits > budget.MaxVisits || clock.Elapsed.TotalSeconds > budget.MaxSeconds) return (null, tooBig);
                var name = Path.GetFileName(entry);
                FileAttributes attributes;
                try { attributes = File.GetAttributes(entry); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                var isDir = attributes.HasFlag(FileAttributes.Directory);
                var rel = Path.GetRelativePath(workspace, entry).Replace('\\', '/');
                if (isDir && name.Equals(".claude", StringComparison.OrdinalIgnoreCase)
                    || !isDir && name.StartsWith(".mcp", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    if (++found > budget.MaxFound) return (null, tooBig);
                    roots[rel] = "read";
                    continue;
                }
                if (isDir && !attributes.HasFlag(FileAttributes.ReparsePoint) && !SkipFolders.Contains(name)) pending.Push(entry);
            }
        }
        return (new JsonObject
        {
            ["extends"] = ":workspace",
            ["filesystem"] = new JsonObject { [":workspace_roots"] = roots },
        }, null);
    }
}
