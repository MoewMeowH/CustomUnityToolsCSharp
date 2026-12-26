using System.Text;
using System.Text.Json;
using HB.Orchestration.Shared;

namespace HB.Chat;

/// <summary>
/// 세션 기록을 어느 사용자 말 앞에서 잘라 새 세션으로 옮긴다 — 원래 기록은 고치지 않는다.
/// CLI의 자르기 인자는 쓰지 않는다: 압축한 대화를 자르면 새 기록에 압축 뒤 것만 남았다 (2.1.355 실측).
/// </summary>
internal static class TranscriptCut
{
    /// <summary>자를 자리. Uuid · At · Line = 걷어낼 사용자 말, Offset 앞까지 남기고 남는 줄은 Kept개. HasTalk가 false면 남는 대화가 없다.</summary>
    public sealed record Point(int Line, string Uuid, DateTimeOffset At, long Offset, int Kept, bool HasTalk);

    /// <summary>되돌릴 사용자 말 뒤에서 앞으로 찾아 본다 — 도는 턴에 끼어든 말(attachment 줄)은 따로 되돌릴 수 없어 그 턴을 부른 말까지 간다.</summary>
    /// <returns>없거나(사용자 말 없음) 줄 모양이 다르면 null.</returns>
    public static Point? Find(string path, IReadOnlyList<ChatEntry> entries)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var starts = LineStarts(file);
        foreach (var said in entries.Reverse().Where(e => e.Speaker == ChatSpeaker.User))
        {
            var line = Read(file, starts, said.Line);
            if (line is { Type: "attachment" }) continue;
            if (said.Timestamp is not { } at || line is not { Type: "user", Uuid: { } uuid }) return null;
            var cut = StartOf(file, starts, said.Line, line.Compact);
            return new Point(said.Line, uuid, at, starts[cut - 1], cut - 1, HasTalkBefore(file, starts, cut));
        }
        return null;
    }

    /// <summary>
    /// 그 말이 시작한 줄: 바로 앞의 큐 줄(enqueue · dequeue)부터. 큐 줄과 말 사이에는 앱이 붙인 줄(isMeta)과 대화가 아닌 줄이 낄 수 있고,
    /// /compact는 압축 경계와 요약이 그 명령 줄보다 먼저 온다.
    /// </summary>
    private static int StartOf(FileStream file, List<long> starts, int line, bool compact)
    {
        var start = line;
        for (var n = line - 1; n >= 1; n--)
        {
            if (Read(file, starts, n) is not { } before) continue;
            var boundary = before is { Type: "system", Boundary: true };
            if (before.Type is "assistant" or "attachment" || before is { Type: "user", Meta: false } && !(compact && before.Summary)
                || before.Type == "system" && !(compact && boundary)) break;
            if (before.Type == "queue-operation" || boundary) start = n;
        }
        return start;
    }

    private static bool HasTalkBefore(FileStream file, List<long> starts, int cut)
    {
        for (var n = cut - 1; n >= 1; n--)
            if (Read(file, starts, n) is { Meta: false, Type: "user" or "assistant" }) return true;
        return false;
    }

    /// <summary>
    /// 기록의 앞 length바이트를 새 세션 파일로 옮긴다 (세션 ID만 바꿈 — 길이가 같아 자리에서 덮는다). 큰 기록은 수백 MB라 흘려 옮긴다.
    /// 바꾼 줄이 하나도 없으면(기록 모양이 바뀜) 실패로 본다 — CLI가 새 세션으로 읽지 못한다. 실패하면 만들던 파일을 지운다.
    /// </summary>
    public static void Copy(string path, long length, string oldId, string newId, string target)
    {
        var find = Encoding.UTF8.GetBytes($"\"sessionId\":\"{oldId}\"");
        var put = Encoding.UTF8.GetBytes($"\"sessionId\":\"{newId}\"");
        if (find.Length != put.Length) throw new ArgumentException("세션 ID 모양이 달라요.", nameof(newId));
        var to = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.Read); // 이미 있는 파일이면 여기서 실패 — 남의 것은 지우지 않는다
        try
        {
            var changed = false;
            using (to)
            using (var from = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var buffer = new byte[1 << 20];
                var held = 0; // 앞 덩어리에서 아직 쓰지 않은 끝 — 찾는 글이 덩어리 사이에 걸칠 수 있다
                for (var left = length; left > 0;)
                {
                    var read = from.Read(buffer, held, (int)Math.Min(left, buffer.Length - held));
                    if (read == 0) throw new EndOfStreamException("세션 기록이 읽는 사이에 짧아졌어요.");
                    left -= read;
                    var filled = held + read;
                    for (int at = 0, hit; (hit = buffer.AsSpan(at, filled - at).IndexOf(find)) >= 0; at += hit + put.Length)
                    {
                        put.CopyTo(buffer, at + hit);
                        changed = true;
                    }
                    held = left > 0 ? Math.Min(find.Length - 1, filled) : 0;
                    to.Write(buffer, 0, filled - held);
                    buffer.AsSpan(filled - held, held).CopyTo(buffer);
                }
                to.Flush(flushToDisk: true);
            }
            if (!changed) throw new InvalidDataException("세션 기록에서 세션 ID를 찾지 못했어요 — 기록 모양이 바뀐 것 같아요.");
        }
        catch
        {
            try { File.Delete(target); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>줄마다 시작 자리 (줄 번호 - 1로 찾는다). 끝에 파일 끝 자리가 하나 더 있다.</summary>
    private static List<long> LineStarts(FileStream file)
    {
        var starts = new List<long> { 0 };
        var buffer = new byte[1 << 20];
        long at = 0;
        for (int read; (read = file.Read(buffer)) > 0; at += read)
            for (int from = 0, hit; (hit = buffer.AsSpan(from, read - from).IndexOf((byte)'\n')) >= 0; from += hit + 1)
                starts.Add(at + from + hit + 1);
        if (starts[^1] != at) starts.Add(at);
        return starts;
    }

    private sealed record Line(string? Type, string? Uuid, bool Meta, bool Summary, bool Boundary, bool Compact);

    private static Line? Read(FileStream file, List<long> starts, int number)
    {
        if (number < 1 || number >= starts.Count) return null;
        var bytes = new byte[starts[number] - starts[number - 1]];
        file.Position = starts[number - 1];
        file.ReadExactly(bytes);
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var e = doc.RootElement;
            if (e.ValueKind != JsonValueKind.Object) return null;
            string? Text(JsonElement of, string name) => of.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            bool Is(string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
            var content = e.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.Object ? Text(m, "content") : null;
            return new Line(Text(e, "type"), Text(e, "uuid"), Is("isMeta"), Is("isCompactSummary"), Text(e, "subtype") == "compact_boundary",
                content?.TrimStart().StartsWith("<command-name>/compact</command-name>", StringComparison.Ordinal) == true);
        }
        catch (JsonException) { return null; } // 빈 줄 · 앱이 꺼지며 쓰다 만 줄
    }
}
