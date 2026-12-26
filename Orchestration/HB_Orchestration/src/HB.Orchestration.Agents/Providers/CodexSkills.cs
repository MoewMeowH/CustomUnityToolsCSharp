using System.Text.RegularExpressions;

namespace HB.Orchestration.Agents.Providers;

/// <summary>
/// Codex가 찾는 스킬을 하나씩 끄는 규칙(skills.config 항목) — 실행마다 모은다. 스킬 목록만 끄면(skills.include_instructions=false)
/// 요청 글에 <c>$이름</c>이 있을 때(리뷰할 코드의 변수 포함) 그 SKILL.md 본문이 그대로 붙는다 (codex 0.179.0 실측).
/// </summary>
public static partial class CodexSkills
{
    // 깊이 6은 Codex가 찾는 깊이와 같다 (0.179.0 실측)
    private static readonly EnumerationOptions Search = new() { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 6, AttributesToSkip = 0 };

    /// <summary>사용자 스킬(~/.agents/skills · CODEX_HOME/skills) + <paramref name="workdir"/>가 있으면 거기부터 git 루트까지의 저장소 스킬.</summary>
    public static IReadOnlyList<string> Installed(string? workdir = null)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } custom ? custom : Path.Combine(home, ".codex");
        return Rules([Path.Combine(home, ".agents", "skills"), Path.Combine(codexHome, "skills"), .. workdir is null ? [] : RepositoryRoots(workdir)]);
    }

    /// <summary>작업 폴더부터 git 루트까지의 .agents/skills · .codex/skills (git 밖이면 작업 폴더만).</summary>
    internal static List<string> RepositoryRoots(string workdir)
    {
        var folders = new List<string>();
        for (var dir = new DirectoryInfo(workdir); dir is not null; dir = dir.Parent)
        {
            folders.Add(dir.FullName);
            var git = Path.Combine(dir.FullName, ".git"); // 워크트리에서는 파일이다
            if (Directory.Exists(git) || File.Exists(git))
                return [.. folders.SelectMany(f => new[] { Path.Combine(f, ".agents", "skills"), Path.Combine(f, ".codex", "skills") })];
        }
        return [Path.Combine(workdir, ".agents", "skills"), Path.Combine(workdir, ".codex", "skills")];
    }

    internal static IReadOnlyList<string> Rules(IEnumerable<string> roots) =>
        [.. roots.Where(Directory.Exists)
            .SelectMany(root => Directory.EnumerateFiles(root, "SKILL.md", Search))
            .Select(Rule)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];

    /// <summary>
    /// 머리말(--- 사이)의 name이 평범한 이름이면 이름으로, 아니면(주석 · 여러 줄 · 없음 · 읽지 못함) SKILL.md 경로로 끈다.
    /// YAML을 다 풀지 않아도 빠지는 스킬이 없고, 이름이 짧아 명령줄을 아낀다.
    /// </summary>
    private static string Rule(string file)
    {
        try
        {
            var name = File.ReadLines(file).Skip(1).TakeWhile(l => l.Trim() != "---")
                .FirstOrDefault(l => l.StartsWith("name:", StringComparison.Ordinal))?["name:".Length..].Trim().Trim('"', '\'');
            if (name is not null && PlainName().IsMatch(name)) return $"{{name={CodexArguments.TomlString(name)},enabled=false}}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return $"{{path={CodexArguments.TomlString(file)},enabled=false}}";
    }

    [GeneratedRegex(@"^[A-Za-z0-9_-]+\z")]
    private static partial Regex PlainName();
}
