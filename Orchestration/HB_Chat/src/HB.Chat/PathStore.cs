using System.Text.Json;

namespace HB.Chat;

/// <summary>
/// 설정 화면에서 고른 경로 (데이터 폴더 paths.json, 이름 → 경로). 설정 파일 값이 있으면 그것이 먼저다 (<see cref="ChatOptions.PathSet"/>).
/// 못 읽으면 저장된 것 없이(자동 값으로) 돌고 쓰기를 거절한다 — 못 읽은 파일을 덮지 않게. 켤 때 한 번 읽는다.
/// </summary>
public sealed class PathStore
{
    /// <summary>앱이 띄우는 실행 파일 (<see cref="CliTools"/>의 도구 이름 그대로).</summary>
    public const string Claude = CliTools.Claude, Codex = CliTools.Codex, Unity = CliTools.Unity, Agy = CliTools.Agy;

    /// <summary>워크트리 방 폴더를 만들 곳 · agy 중계 폴더.</summary>
    public const string Worktrees = "worktrees", AgyRelay = "agyRelay";

    /// <summary>오케스트레이션 publish 폴더 (.mcp.json이 가리키는 HB.Orchestration.Mcp.dll이 있는 곳) — 다음 저장소를 더할 때 채운다.</summary>
    public const string Publish = "publish";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly Lock _lock = new();
    private readonly JsonFile<PathFile> _file;
    private readonly Dictionary<string, string> _paths = new(StringComparer.Ordinal);

    public string? LoadError { get; }

    public PathStore(string path)
    {
        _file = new(path, Json, version: 1);
        var read = _file.Read(patient: true);
        LoadError = read.Error;
        foreach (var (key, value) in read.Value?.Paths ?? [])
            if (!string.IsNullOrWhiteSpace(value)) _paths[key] = value;
    }

    public static bool IsExe(string? key) => key is Claude or Codex or Unity or Agy;

    /// <summary>고른 경로. 고르지 않았거나 파일에 적힌 모양이 틀렸으면 null — 자동 값으로 돈다 (<see cref="Problem"/>).</summary>
    public string? Get(string key)
    {
        lock (_lock) return _paths.GetValueOrDefault(key) is { } path && WhyNotShape(key, path) is null ? path : null;
    }

    /// <summary>적힌 경로를 쓰지 않는 까닭 (손으로 고친 파일). 없으면 null.</summary>
    public string? Problem(string key)
    {
        lock (_lock) return _paths.GetValueOrDefault(key) is { } path && WhyNotShape(key, path) is { } why ? $"paths.json에 적힌 경로를 쓰지 않습니다 — {why}: {path}" : null;
    }

    private static string? WhyNotShape(string key, string path) =>
        !WorkspaceStore.HasDriveLetter(path) ? "드라이브 문자부터 쓴 절대 경로가 아닙니다"
        : IsExe(key) && !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? ".exe 파일이 아닙니다"
        : null;

    /// <summary>고른 실행 파일을 쓸 수 없는 까닭 (null이면 <paramref name="full"/>이 그 파일). 파일 링크는 받는다 — winget이 PATH에 두는 것이 링크다.</summary>
    public static string? WhyNotExe(string? path, out string full)
    {
        full = "";
        var file = Path.GetFileName(path?.Trim()) ?? "";
        if (!file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || file.Contains(':')) return ".exe 파일만 고를 수 있습니다.";
        if (WorkspaceStore.WhyNotLocal(Path.GetDirectoryName(path!.Trim()), out var folder) is { } why) return why;
        full = Path.Combine(folder, file);
        return File.Exists(full) ? null : "없는 파일입니다.";
    }

    /// <summary>바꾸기 (null이면 자동으로 되돌리기). 오류 문구(null이면 저장).</summary>
    public string? Set(string key, string? path)
    {
        lock (_lock)
        {
            if (LoadError is not null) return _file.Refusal(LoadError);
            var before = _paths.GetValueOrDefault(key);
            if (path == before) return null;
            if (path is null) _paths.Remove(key);
            else _paths[key] = path;
            if (_file.TryWrite(new() { Paths = new(_paths) }) is not { } error) return null;
            if (before is null) _paths.Remove(key);
            else _paths[key] = before;
            return error;
        }
    }

    private sealed class PathFile
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, string>? Paths { get; set; }
    }
}
