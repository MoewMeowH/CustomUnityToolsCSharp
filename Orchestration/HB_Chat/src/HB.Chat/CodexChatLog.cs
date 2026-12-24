using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HB.Orchestration.Shared;

namespace HB.Chat;

/// <summary>
/// 혼자 쓰는 Codex 지휘자 방의 대화 기록: 데이터 폴더 codex-chat/&lt;세션 ID&gt;.jsonl (Codex 세션 기록 형식에 기대지 않는다).
/// 줄: <c>{"v":1,"ts","kind","text","tools","targets","narration"}</c> — kind는 user · assistant · partial · tools · note.
/// 글 조각(delta)은 적지 않고 끝난 항목만 줄마다 덧붙여 바로 Flush한다. 읽기는 <see cref="ChatTranscript"/>로 — 화면 · 목록 · 읽음 코드가 Claude 방과 같은 길을 쓴다
/// (<see cref="ChatTranscripts.Read"/>가 Claude 세션 기록이 없을 때 이 파일을 읽는다).
/// </summary>
public sealed class CodexChatLog(Func<string> dataFolder)
{
    private static readonly ConcurrentDictionary<string, Lock> _gates = new(StringComparer.OrdinalIgnoreCase);

    public const string User = "user", Assistant = "assistant", Partial = "partial", Tools = "tools", Note = "note";

    /// <summary>기록 폴더 (데이터 폴더 아래).</summary>
    public static string Folder(string dataFolder) => Path.Combine(dataFolder, "codex-chat");

    public string PathOf(string sessionId) => PathOf(dataFolder(), sessionId);

    public static string PathOf(string dataFolder, string sessionId) =>
        Guid.TryParseExact(sessionId, "D", out _) ? Path.Combine(Folder(dataFolder), sessionId + ".jsonl") : throw new ArgumentException("세션 ID 모양이 아닙니다.", nameof(sessionId));

    /// <summary>한 줄 덧붙이기. 실패하면 까닭 (부르는 쪽이 방 오류 · 경고로 남긴다 — 삼키지 않는다).</summary>
    public string? Append(string sessionId, string kind, string? text = null, IReadOnlyList<string>? tools = null, IReadOnlyList<string?>? targets = null, bool narration = false)
    {
        var line = new JsonObject { ["v"] = 1, ["ts"] = DateTimeOffset.Now.ToString("O"), ["kind"] = kind };
        if (text is not null) line["text"] = text;
        if (tools is { Count: > 0 }) line["tools"] = new JsonArray([.. tools.Select(t => (JsonNode?)t)]);
        if (targets is { Count: > 0 }) line["targets"] = new JsonArray([.. targets.Select(t => (JsonNode?)t)]);
        if (narration) line["narration"] = true;
        try
        {
            var path = PathOf(sessionId);
            lock (_gates.GetOrAdd(sessionId, _ => new Lock()))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
                // 앞 줄이 쓰다 끊겼으면(앱 강제 종료) 줄을 바꾸고 쓴다 — 이어 붙이면 이 줄까지 못 읽는다
                var cut = false;
                if (fs.Length > 0)
                {
                    fs.Seek(-1, SeekOrigin.End);
                    cut = fs.ReadByte() != '\n';
                }
                var bytes = Encoding.UTF8.GetBytes((cut ? "\n" : "") + line.ToJsonString() + "\n");
                fs.Write(bytes);
                fs.Flush();
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return ex.Message; }
    }

    public void Delete(string sessionId)
    {
        try { lock (_gates.GetOrAdd(sessionId, _ => new Lock())) File.Delete(PathOf(sessionId)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    /// <summary>중지된 답의 끝에 붙여 보이는 표시.</summary>
    public const string StoppedMark = "(중지됨)";

    /// <summary>이어 읽기 위치와 읽던 상태 (붙지 않은 도구 칩 포함).</summary>
    public sealed class Resume
    {
        public long Offset;
        internal int LineNo;
        internal readonly List<ChatEntry> Entries = [];
        internal readonly List<string> PendingTools = [];
        internal readonly List<string?> PendingTargets = [];
        internal int PendingLine;
        internal int Unknown;
    }

    /// <summary>
    /// 읽은 위치 뒤에 붙은 줄만 더 읽는다 (resume이 null이면 처음부터). 덜 쓴 마지막 줄(개행 없음)은 남겨 두고 다음에 다시 읽는다.
    /// 파일이 줄었으면(지우고 다시 씀) 처음부터. 읽기 실패는 FormatError가 있는 결과와 null 위치 (다음엔 처음부터).
    /// </summary>
    public static (ChatTranscript Chat, Resume? Next) ReadMore(string path, Resume? resume)
    {
        var s = resume ?? new Resume();
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < s.Offset) s = new Resume();
            fs.Seek(s.Offset, SeekOrigin.Begin);
            var rest = new byte[fs.Length - s.Offset];
            var read = 0;
            while (read < rest.Length && fs.Read(rest, read, rest.Length - read) is var n and > 0) read += n;
            var start = 0;
            for (var i = 0; i < read; i++)
            {
                if (rest[i] != (byte)'\n') continue;
                s.LineNo++;
                Feed(s, s.LineNo, Encoding.UTF8.GetString(rest, start, i - start).TrimEnd('\r'));
                start = i + 1;
            }
            s.Offset += start;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (new ChatTranscript { FilePath = path, FormatError = $"{ex.GetType().Name}: {ex.Message}" }, null);
        }
        return (new ChatTranscript
        {
            FilePath = path,
            SessionId = Path.GetFileNameWithoutExtension(path),
            Entries = [.. s.Entries],
            UnknownLines = s.Unknown,
        }, s);
    }

    private static void Feed(Resume s, int lineNo, string line)
    {
        if (line.Length == 0) return;
        JsonObject? o;
        try { o = JsonNode.Parse(line) as JsonObject; }
        catch (JsonException) { o = null; }
        if (o is null)
        {
            s.Unknown++;
            return;
        }
        DateTimeOffset? ts = DateTimeOffset.TryParse((string?)o["ts"], out var t) ? t : null;
        var text = (string?)o["text"] ?? "";
        switch ((string?)o["kind"])
        {
            case User:
                FlushTools(s, ts);
                s.Entries.Add(new ChatEntry(lineNo, ts, ChatSpeaker.User, text, 0));
                break;
            case Assistant:
            case Partial:
                if ((string?)o["kind"] == Partial) text = (text.Length > 0 ? text + "\n\n" : "") + StoppedMark;
                s.Entries.Add(new ChatEntry(lineNo, ts, ChatSpeaker.Conductor, text, s.PendingTools.Count)
                {
                    Tools = [.. s.PendingTools],
                    ToolTargets = [.. s.PendingTargets],
                    Narration = o["narration"]?.GetValueKind() == JsonValueKind.True,
                });
                s.PendingTools.Clear();
                s.PendingTargets.Clear();
                break;
            case Tools:
                var names = (o["tools"] as JsonArray ?? []).Select(n => (string?)n ?? "?").ToList();
                var targets = (o["targets"] as JsonArray ?? []).Select(n => (string?)n).ToList();
                for (var i = 0; i < names.Count; i++)
                {
                    s.PendingTools.Add(names[i]);
                    s.PendingTargets.Add(i < targets.Count ? targets[i] : null);
                }
                s.PendingLine = lineNo;
                break;
            case Note:
                FlushTools(s, ts);
                s.Entries.Add(new ChatEntry(lineNo, ts, ChatSpeaker.System, text, 0));
                break;
            default:
                s.Unknown++;
                break;
        }
    }

    /// <summary>답 없이 끝난 도구 묶음 (다음이 사용자 말 · 안내) — 빈 지휘자 말에 도구만 붙여 보인다.</summary>
    private static void FlushTools(Resume s, DateTimeOffset? ts)
    {
        if (s.PendingTools.Count == 0) return;
        s.Entries.Add(new ChatEntry(s.PendingLine, ts, ChatSpeaker.Conductor, "", s.PendingTools.Count)
        {
            Tools = [.. s.PendingTools],
            ToolTargets = [.. s.PendingTargets],
        });
        s.PendingTools.Clear();
        s.PendingTargets.Clear();
    }
}
