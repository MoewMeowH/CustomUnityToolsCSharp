using System.Text.Json;

namespace HB.Chat;

/// <summary>
/// 설정 화면에서 고른 경로 (데이터 폴더 paths.json). 이름 → 경로뿐이고, 무엇을 받을지 · 어떻게 검사할지는 쓰는 쪽이 정한다.
/// 못 읽으면 저장된 것 없이(자동 값으로) 돌고 쓰기를 거절한다 — 못 읽은 파일을 덮지 않게. 켤 때 한 번 읽는다.
/// </summary>
public sealed class PathStore
{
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

    /// <summary>고른 경로. 고르지 않았으면 null.</summary>
    public string? Get(string key)
    {
        lock (_lock) return _paths.GetValueOrDefault(key);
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
