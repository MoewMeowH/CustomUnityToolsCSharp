using System.Text.Json;

namespace HB.Chat;

/// <summary>
/// 아직 대화 기록에 들어가지 않은 말 (데이터 폴더 room-queue/&lt;방ID&gt;.json) — 앱이 꺼져도 남긴다. 남은 말이 없으면 파일도 없다.
/// 파일의 말은 모두 다음에 켰을 때 "보내지 못한 말"이 된다.
/// </summary>
public sealed class RoomQueues(Func<string> dataFolder)
{
    private const int Version = 1;

    private sealed record SavedQueue(int Version, List<SavedMessage> Items);

    private sealed record SavedMessage(string Id, string Text, ModePick? Pick, bool FromLead, bool Unsure);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private string FilePath(string roomId) => Path.Combine(dataFolder(), "room-queue", roomId + ".json");

    private JsonFile<SavedQueue> Open(string roomId) => new(FilePath(roomId), Json, Version);

    /// <summary>남은 말. 깨진 파일은 .broken으로 옮기고 빈 목록. 읽지 못했으면 null — 덮어쓰지 말고 다음에 다시 읽는다.</summary>
    internal List<QueuedMessage>? Read(string roomId)
    {
        var path = FilePath(roomId);
        var read = Open(roomId).Read();
        if (read.State == JsonState.Broken)
        {
            try { File.Move(path, path + ".broken", overwrite: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
        else if (read.Error is not null) return null;
        return [.. (read.Value?.Items ?? []).Where(m => m is { Id.Length: > 0, Text.Length: > 0 })
            .Select(m => new QueuedMessage(m.Id, m.Text) { Pick = m.Pick, FromLead = m.FromLead, Unsure = m.Unsure ? true : null })];
    }

    /// <summary>통째로 바꿔 쓴다. 까닭, 되면 null.</summary>
    internal string? Save(string roomId, IReadOnlyList<QueuedMessage> items)
    {
        if (items.Count > 0)
            return Open(roomId).TryWrite(new(Version, [.. items.Select(m => new SavedMessage(m.Id, m.Text, m.Pick, m.FromLead, m.Unsure is true))]));
        try
        {
            if (File.Exists(FilePath(roomId))) File.Delete(FilePath(roomId));
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return $"지우지 못했습니다: {ex.Message}"; }
    }
}
