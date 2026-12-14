using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace HB.Chat;

/// <summary>diff 한 줄의 종류. Meta는 첫 @@ 앞 머리줄, Note는 '\ No newline at end of file', None은 끝의 빈 줄. 저장 JSON에는 이름으로.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DiffKind>))]
public enum DiffKind { Meta, Hunk, Add, Del, Ctx, Note, None }

/// <summary>diff 한 줄: 순서(0부터) · 원문 · 종류 · 옛 줄 번호 · 새 줄 번호 (해당 없으면 null).</summary>
public sealed record DiffLine(int Row, string Text, DiffKind Kind, int? Old, int? New)
{
    /// <summary>코멘트를 달 수 있는 줄 — 더한 · 지운 · 문맥 줄.</summary>
    public bool Anchored => Kind is DiffKind.Add or DiffKind.Del or DiffKind.Ctx;
}

/// <summary>
/// 변경 탭 diff 줄 나누기 · 줄 번호. 첫 @@를 만나기 전까지만 ---/+++/diff/index를 머리줄로 본다 —
/// 그 뒤의 '---…' · '+++…'는 내용이 '--' · '++'로 시작하는 지운 · 더한 줄이다.
/// </summary>
public static partial class DiffLines
{
    [GeneratedRegex(@"^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@")]
    private static partial Regex HunkHead();

    /// <summary>
    /// <see cref="GitChanges.DiffAsync"/> 글을 줄로. untracked면 그 글은 머리 없이 줄마다 '+'를 붙인 새 파일 앞부분이라 새 줄 번호를 1부터 센다.
    /// </summary>
    public static IReadOnlyList<DiffLine> Parse(string text, bool untracked)
    {
        var lines = text.Split('\n');
        var list = new List<DiffLine>(lines.Length);
        var inHunk = untracked;
        int oldNo = 0, newNo = untracked ? 1 : 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (untracked)
            {
                // 끝의 '+' 하나는 파일 끝 줄바꿈이 만든 빈 조각 (GitChanges.DiffAsync가 줄마다 '+'를 붙임) — 파일에 없는 줄
                var tail = i == lines.Length - 1 && line == "+";
                list.Add(line.StartsWith('+') && !tail ? new(i, line, DiffKind.Add, null, newNo++) : new(i, line, DiffKind.None, null, null));
                continue;
            }
            if (HunkHead().Match(line) is { Success: true } head)
            {
                inHunk = true;
                oldNo = int.Parse(head.Groups[1].Value);
                newNo = int.Parse(head.Groups[2].Value);
                list.Add(new(i, line, DiffKind.Hunk, null, null));
                continue;
            }
            if (!inHunk)
            {
                list.Add(new(i, line, line.Length == 0 ? DiffKind.None : DiffKind.Meta, null, null));
                continue;
            }
            list.Add(line.Length == 0 ? new(i, line, DiffKind.None, null, null)
                : line[0] switch
                {
                    '+' => new(i, line, DiffKind.Add, null, newNo++),
                    '-' => new(i, line, DiffKind.Del, oldNo++, null),
                    ' ' => new(i, line, DiffKind.Ctx, oldNo++, newNo++),
                    '\\' => new(i, line, DiffKind.Note, null, null),
                    // 두 번째 파일 머리(이름 바꿈 diff 등) — 다음 @@까지 머리줄
                    _ when line.StartsWith("diff ", StringComparison.Ordinal) => Header(ref inHunk, i, line),
                    _ => new(i, line, DiffKind.Meta, null, null),
                });
        }
        return list;
    }

    private static DiffLine Header(ref bool inHunk, int row, string line)
    {
        inHunk = false;
        return new(row, line, DiffKind.Meta, null, null);
    }

    /// <summary>diff 글의 열쇠 — 코멘트를 단 뒤 diff가 바뀌었는지 가른다.</summary>
    public static string Token(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

/// <summary>변경 탭 줄 코멘트 하나. Line은 그 줄 원문(앞 +·-·공백 포함, 300자까지).</summary>
public sealed record DiffComment(string Id, string Path, string Token, int Row, int? OldLine, int? NewLine, DiffKind Kind, string Line, string Text, DateTimeOffset At);

/// <summary>
/// 변경 탭 줄 코멘트 (결정 "방 기록에 영구"): 데이터 폴더 diff-comments/&lt;방 ID&gt;.json. 사용자가 지울 때까지 남고,
/// 방을 완전히 지울 때 같이 지운다 (<see cref="Trash"/>).
/// </summary>
public sealed class DiffComments(Func<string> dataFolder)
{
    /// <summary>방마다 코멘트 수 상한 · 글 상한 · 줄 원문 상한.</summary>
    public const int MaxPerRoom = 200, MaxText = 2000, MaxLine = 300;

    /// <summary>모든 인스턴스가 같은 잠금 (휴지통 정리가 따로 만들어 써도).</summary>
    private static readonly Lock _gate = new();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private string? PathOf(string roomId) =>
        RoomStore.IsRoomId(roomId) ? System.IO.Path.Combine(dataFolder(), "diff-comments", roomId + ".json") : null;

    /// <summary>이 방 코멘트 전부 (단 순서). 없거나 읽지 못하면 빈 목록 (읽지 못한 파일은 더하기 · 지우기가 덮어쓰지 않고 거절한다).</summary>
    public IReadOnlyList<DiffComment> All(string roomId)
    {
        lock (_gate) return Load(roomId).List;
    }

    /// <summary>
    /// 코멘트를 더한다. diff는 부르는 쪽이 방금 다시 계산한 것 — token이 다르면 화면이 옛 diff를 보고 있으므로 받지 않는다.
    /// (오류 문구, 더한 코멘트) — 오류가 있으면 코멘트는 null.
    /// </summary>
    public (string? Error, DiffComment? Comment) Add(string roomId, string path, string diffText, bool untracked, string token, int row, string? text)
    {
        if (PathOf(roomId) is not { } file) return ("방 ID 모양이 아닙니다.", null);
        var body = (text ?? "").Trim();
        if (body.Length == 0) return ("코멘트가 비었습니다.", null);
        if (body.Length > MaxText) return ($"코멘트가 너무 깁니다 ({body.Length:N0}자, {MaxText:N0}자까지).", null);
        if (DiffLines.Token(diffText) != token) return ("변경이 바뀌었습니다 — ↻ 다시 받기 뒤에 달아 주세요.", null);
        var lines = DiffLines.Parse(diffText, untracked);
        if (row < 0 || row >= lines.Count || !lines[row].Anchored) return ("코멘트를 달 수 없는 줄입니다.", null);
        var target = lines[row];
        var comment = new DiffComment(Guid.NewGuid().ToString("N")[..12], path, token, row, target.Old, target.New, target.Kind,
            target.Text.Length > MaxLine ? target.Text[..MaxLine] : target.Text, body, DateTimeOffset.Now);
        lock (_gate)
        {
            var (saved, unreadable) = Load(roomId);
            if (unreadable is not null) return (unreadable, null);
            var list = saved.ToList();
            if (list.Count >= MaxPerRoom) return ($"코멘트가 {MaxPerRoom}개 찼습니다 — 지운 뒤 다시 달아 주세요.", null);
            list.Add(comment);
            return Save(file, list) is { } error ? (error, null) : (null, comment);
        }
    }

    /// <summary>코멘트 하나를 지운다. 오류 문구 — null이면 지움(없던 것도).</summary>
    public string? Remove(string roomId, string commentId)
    {
        if (PathOf(roomId) is not { } file) return "방 ID 모양이 아닙니다.";
        lock (_gate)
        {
            var (saved, unreadable) = Load(roomId);
            if (unreadable is not null) return unreadable;
            var list = saved.ToList();
            return list.RemoveAll(c => c.Id == commentId) == 0 ? null : Save(file, list);
        }
    }

    /// <summary>방을 완전히 지울 때. 못 지우면 둔다.</summary>
    public void Delete(string roomId)
    {
        if (PathOf(roomId) is not { } file) return;
        lock (_gate)
        {
            try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>저장된 코멘트 (빈 · 모양이 깨진 항목은 뺌). 파일을 읽지 못하면 빈 목록과 오류 문구 — 그때 덮어쓰면 남은 코멘트를 잃는다.</summary>
    private (IReadOnlyList<DiffComment> List, string? Unreadable) Load(string roomId)
    {
        if (PathOf(roomId) is not { } file || !File.Exists(file)) return ([], null);
        try
        {
            var list = JsonSerializer.Deserialize<List<DiffComment?>>(File.ReadAllText(file), Json) ?? [];
            return ([.. list.Where(c => c is { Id: not null, Path: not null, Token: not null, Line: not null, Text: not null }).Select(c => c!)], null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return ([], $"코멘트 파일을 읽지 못해 바꾸지 않았습니다 ({ex.GetType().Name}) — 잠시 뒤 다시 해 주세요.");
        }
    }

    private static string? Save(string file, List<DiffComment> list)
    {
        try
        {
            if (list.Count > 0) AtomicFile.WriteAllText(file, JsonSerializer.Serialize(list, Json));
            else if (File.Exists(file)) File.Delete(file);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"저장하지 못했습니다: {ex.Message}";
        }
    }
}
