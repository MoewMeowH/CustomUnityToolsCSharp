using System.Text.RegularExpressions;

namespace HB.Chat;

/// <summary>
/// 지휘자(claude · codex) 자식에 넘기지 않는 환경 변수: 제공사 API 키. 자식이 키를 보고 구독 대신 API로 청구하거나, 도구 · 셸이 키를 읽지 않게.
/// 구독 로그인 토큰(CLAUDE_CODE_OAUTH_TOKEN)은 남긴다 — 그래서 토큰까지 지우는 agy 규칙(<see cref="AgyRelay.RemovedFromChild"/>)과 다르다.
/// 사용자가 직접 치는 '!' 명령 · 터미널에는 쓰지 않는다.
/// </summary>
public static partial class ChildEnvironment
{
    public static bool Removed(string name) =>
        name.EndsWith("_API_KEY", StringComparison.OrdinalIgnoreCase) || name.EndsWith("_ADMIN_KEY", StringComparison.OrdinalIgnoreCase)
        || name.Equals("ANTHROPIC_AUTH_TOKEN", StringComparison.OrdinalIgnoreCase);

    /// <summary>자식이 물려받을 값 — 지우는 이름이면 null.</summary>
    public static string? Inherited(string name) => Removed(name) ? null : Environment.GetEnvironmentVariable(name);

    public static void Clean(IDictionary<string, string?> environment)
    {
        foreach (var name in environment.Keys.Where(Removed).ToList()) environment.Remove(name);
    }

    /// <summary>MCP 설정 글이 기본값 없이 <c>${이름}</c>으로 부르는 지운 이름들 — 그 서버는 값을 받지 못한다 (방에 알린다).</summary>
    public static IReadOnlyList<string> UnfilledIn(string mcpJson) =>
        [.. Bare().Matches(mcpJson).Select(m => m.Groups[1].Value).Where(Removed).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary><see cref="UnfilledIn"/>을 설정 파일로 — 알림용이라 읽지 못하면 없는 것으로 본다.</summary>
    public static IReadOnlyList<string> UnfilledInFile(string path)
    {
        try { return UnfilledIn(File.ReadAllText(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    [GeneratedRegex(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}")]
    private static partial Regex Bare();
}
