using System.Text.Json;
using System.Text.Json.Nodes;

namespace HB.Chat;

/// <summary>방 실행 엔진: null = Claude Code(기본), "codex" = OpenAI Codex CLI.</summary>
public static class RoomEngines
{
    public const string Codex = "codex";
}

/// <summary>Codex 스레드의 세션 기록 확인.</summary>
public static class CodexThreads
{
    private static readonly string[] Folders = ["sessions", "archived_sessions"];

    /// <summary>
    /// 그 스레드의 세션 기록(rollout-*-&lt;thread&gt;.jsonl)이 Codex 홈에 있는지 — 문구("no rollout found")가 바뀌어도 유실을 알아보려고
    /// (/self-review 9c54e0c54a C1: "연달아 실패"로 보면 계속 나는 설정 오류에도 멀쩡한 대화를 버렸다).
    /// true 있음 · false 없음(홈은 읽히는데 있는 세션 폴더 어디에도 없음, 폴더가 아예 없어도 — Codex는 폴더가 없어도 "no rollout found"로만 답한다) ·
    /// null 알 수 없음(홈이 없음 · 못 읽음 · 찾지 못했는데 세션 폴더 자리 하나가 끊긴 연결 · 파일 · 이상한 스레드 ID).
    /// </summary>
    public static bool? RolloutExists(string codexHome, string thread)
    {
        if (thread.Length is 0 or > 100 || thread.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-'))) return null;
        try
        {
            var names = Directory.EnumerateFileSystemEntries(codexHome).Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unknown = false;
            foreach (var dir in Folders)
            {
                var path = Path.Combine(codexHome, dir);
                if (!Directory.Exists(path))
                {
                    unknown |= names.Contains(dir); // 있는데 폴더로 열리지 않는다 — 그 안에 있을 수 있다
                    continue;
                }
                if (Directory.EnumerateFiles(path, "rollout-*" + thread + ".jsonl", SearchOption.AllDirectories).Any()) return true;
            }
            return unknown ? null : false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }
}

/// <summary>
/// Codex 설정: Codex 방을 만들 수 있는 작업 폴더 — 데이터 폴더 codex.json, 기본은 아무 데도 없음.
/// Codex는 읽기 전용이어도 디스크 전체를 읽을 수 있어(실측), 사용자가 고른 작업 폴더에서만 Codex 방을 만든다.
/// </summary>
/// <remarks>
/// 허용은 이름 + 그때의 경로로 저장한다 — 같은 이름이 다른 경로로 바뀌면(작업 폴더를 빼고 다시 더함 · 설정 파일 수정) 다시 고르기 전까지 꺼진다
/// (59063d4106 C5 · Codex 리뷰: "디스크 전체 읽기" 동의가 폴더에 묶이게). pathOf가 없으면(시험) 이름만 본다.
/// </remarks>
public sealed class CodexSettings(Func<string> dataFolder, Func<string, string?>? pathOf = null)
{
    /// <summary>모든 인스턴스가 같은 잠금 (실행 쪽은 실행마다 새로 만든다 — 59063d4106 C4).</summary>
    private static readonly Lock _gate = new();

    private string FilePath() => Path.Combine(dataFolder(), "codex.json");

    private static string Normal(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>파일이 있는데 못 읽은 까닭 — 그동안은 켠 작업 폴더가 없는 것으로 보고 저장을 거절한다.</summary>
    public string? LoadError
    {
        get
        {
            Entries(out var error);
            return error;
        }
    }

    private IReadOnlyList<(string Name, string? Path)> Entries() => Entries(out _);

    /// <summary>저장된 (이름, 경로) — 경로가 없는 옛 항목은 null. 못 읽으면 빈 목록과 까닭.</summary>
    private IReadOnlyList<(string Name, string? Path)> Entries(out string? error)
    {
        error = null;
        try
        {
            lock (_gate)
            {
                if (AtomicFile.ReadAllText(FilePath()) is not { } text) return [];
                return [.. (JsonNode.Parse(text)?["workspaces"]?.AsArray() ?? [])
                    .Select(n => n is JsonObject o ? ((string?)o["name"], (string?)o["path"]) : ((string?)n, null))
                    .Where(e => e.Item1 is { Length: > 0 }).Select(e => (e.Item1!, e.Item2))];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            error = $"{FilePath()} — {ex.Message}";
            return [];
        }
    }

    /// <summary>지금 켜져 있는 작업 폴더 이름 (경로가 바뀐 항목은 빠짐).</summary>
    public IReadOnlyList<string> Workspaces() => [.. Entries().Select(e => e.Name).Where(Allowed)];

    public bool Allowed(string workspace)
    {
        var entry = Entries().FirstOrDefault(e => string.Equals(e.Name, workspace, StringComparison.OrdinalIgnoreCase));
        if (entry.Name is null) return false;
        if (pathOf is null) return true;
        if (entry.Path is null || pathOf(workspace) is not { } now) return false;
        try { return string.Equals(Normal(entry.Path), Normal(now), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <summary>켤 작업 폴더 저장 — 지금 경로를 함께 적는다. 있는 파일을 못 읽었으면 덮지 않고 IOException.</summary>
    public void Save(IEnumerable<string> workspaces)
    {
        var items = workspaces.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(w => (JsonNode)new JsonObject { ["name"] = w, ["path"] = pathOf?.Invoke(w) }).ToArray();
        lock (_gate)
        {
            if (LoadError is { } error) throw new IOException($"있는 파일을 읽지 못해 덮어쓰지 않습니다. 고치거나 다른 곳으로 옮긴 뒤 다시 저장하세요: {error}");
            AtomicFile.WriteAllText(FilePath(), new JsonObject { ["workspaces"] = new JsonArray(items) }.ToJsonString());
        }
    }
}

/// <summary>
/// 이 계정에서 Codex가 쓸 수 있는 모델 — Codex가 받아 둔 목록(~/.codex/models_cache.json의 visibility "list")을 읽는다.
/// 못 읽으면 빈 목록(모델은 "Codex 기본"만). 추론 강도는 모델마다 supported_reasoning_levels.
/// </summary>
public static class CodexModels
{
    public sealed record Model(string Slug, string Name, string DefaultEffort, IReadOnlyList<string> Efforts);

    /// <summary>모델을 모를 때(Codex 기본 · 목록에 강도 없음) 고를 수 있는 추론 강도.</summary>
    public static readonly IReadOnlyList<string> Efforts = ["low", "medium", "high", "xhigh", "max"];

    public static string CachePath(string? codexHome = null) =>
        Path.Combine(codexHome ?? Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"), "models_cache.json");

    public static IReadOnlyList<Model> Available(string? cachePath = null)
    {
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(cachePath ?? CachePath()));
            return [.. (root?["models"]?.AsArray() ?? [])
                .Where(m => (string?)m?["visibility"] == "list" && (string?)m?["slug"] is { Length: > 0 })
                .OrderBy(m => (int?)m?["priority"] ?? int.MaxValue)
                .Select(m => new Model((string)m!["slug"]!, (string?)m["display_name"] ?? (string)m["slug"]!, (string?)m["default_reasoning_level"] ?? "medium",
                    [.. (m["supported_reasoning_levels"]?.AsArray() ?? []).Select(l => (string?)l?["effort"]).OfType<string>()]))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return []; }
    }

    /// <summary>
    /// Codex 지휘자 방의 모델 · 강도 검사: 모델은 빈 값(Codex 기본) 또는 이 계정 목록의 Slug,
    /// 강도는 그 모델이 받는 것 — 모델을 모르면(기본 · 목록에 강도 없음) <see cref="Efforts"/>. 통과면 null.
    /// </summary>
    public static string? Check(string model, string? effort, IReadOnlyList<Model> available)
    {
        if (model.Length > 0 && (!ClaudeArgs.IsSafeName(model) || !available.Any(m => m.Slug == model)))
            return $"Codex 모델 '{model}'은 이 계정 목록에 없습니다.";
        if (effort is null) return null;
        var efforts = available.FirstOrDefault(m => m.Slug == model) is { Efforts.Count: > 0 } known ? known.Efforts : Efforts;
        return efforts.Contains(effort, StringComparer.Ordinal) ? null
            : $"Codex 추론 강도 '{effort}'는 {(model.Length > 0 ? model : "Codex 기본 모델")}이 받지 않습니다.";
    }
}
