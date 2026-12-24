using System.Text.Json;

namespace HB.Chat;

/// <summary>JSON 파일을 읽은 결과의 갈래.</summary>
internal enum JsonState
{
    /// <summary>파일이 없다 — 처음 쓰는 것.</summary>
    Missing,
    Ok,
    /// <summary>읽었지만 JSON이 아니거나 모양이 다르다.</summary>
    Broken,
    /// <summary>다른 프로그램이 잡고 있거나 권한이 없다 — 내용은 멀쩡할 수 있다.</summary>
    Unreadable,
    /// <summary>더 새 앱이 쓴 파일 — 저장하면 모르는 칸을 잃으므로 읽지도 덮지도 않는다.</summary>
    Newer,
}

/// <summary>읽은 결과. Error는 Missing · Ok가 아닐 때의 까닭, Value는 Ok일 때만.</summary>
internal readonly record struct JsonRead<T>(JsonState State, T? Value, string? Error) where T : class;

/// <summary>
/// 데이터 폴더의 JSON 파일 하나. 읽기는 예외 없이 결과를 갈래로 돌려주고, Missing · Ok가 아니면 부르는 쪽이 저장을 거절한다 — 못 읽은 파일을 빈 값으로 덮지 않게.
/// </summary>
/// <param name="version">파일의 version 칸이 이보다 크면 <see cref="JsonState.Newer"/>, 칸이 없으면 지금 판으로 본다. version 칸을 쓰지 않는 파일은 비운다.</param>
internal sealed class JsonFile<T>(string path, JsonSerializerOptions json, int? version = null) where T : class
{
    /// <param name="patient">켤 때 한 번 읽는 저장소 — 잠긴 파일을 더 오래 기다린다.</param>
    public JsonRead<T> Read(bool patient = false)
    {
        try
        {
            if (AtomicFile.ReadAllText(path, patient) is not { } text) return new(JsonState.Missing, null, null);
            if (version is { } mine && VersionOf(text) is { } theirs && theirs > mine)
                return new(JsonState.Newer, null, $"더 새 앱이 쓴 파일입니다 (파일 판 {theirs}, 이 앱은 {mine}까지) — 새 앱으로 여세요");
            return JsonSerializer.Deserialize<T>(text, json) is { } value
                ? new(JsonState.Ok, value, null)
                : new(JsonState.Broken, null, "내용이 null입니다");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(JsonState.Unreadable, null, Describe(ex)); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException) { return new(JsonState.Broken, null, Describe(ex)); }
    }

    /// <summary>저장. 실패하면 예외 그대로 (IOException · UnauthorizedAccessException) — 메모리를 되돌리는 것은 부르는 쪽.</summary>
    public void Write(T value) => AtomicFile.WriteAllText(path, Serialize(value));

    public string Serialize(T value) => JsonSerializer.Serialize(value, json);

    /// <summary>저장하고 오류 문구를 돌려준다 (null이면 저장).</summary>
    public string? TryWrite(T value)
    {
        try
        {
            Write(value);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return $"저장하지 못했습니다: {ex.Message}"; }
    }

    /// <summary>못 읽은 파일에 쓰려 할 때의 거절 문구.</summary>
    public string Refusal(string? error) => $"{Path.GetFileName(path)}을 읽지 못해 쓰지 않습니다: {error}";

    private static string Describe(Exception ex) => $"{ex.GetType().Name}: {ex.Message}";

    private static double? VersionOf(string text)
    {
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in doc.RootElement.EnumerateObject())
            if (p.Name.Equals("version", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Number) return p.Value.GetDouble();
        return null;
    }
}
