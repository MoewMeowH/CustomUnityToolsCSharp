using System.Collections.Concurrent;
using HB.Orchestration.Shared;

namespace HB.Chat;

/// <summary>
/// 방의 세션 기록 찾기 · 읽기. 세션 기록은 ~/.claude/projects/&lt;작업 폴더 이름&gt;/&lt;세션 ID&gt;.jsonl이고,
/// 폴더 이름 규칙에 기대지 않고 프로젝트 폴더들 바로 아래에서 파일 이름으로 찾아 기억한다 (대시보드 ClaudeSessionsService와 같은 방식).
/// 읽기는 <see cref="ClaudeChatReader.ReadMore"/>로 붙은 줄만 이어 읽는다 (방마다 잠금).
/// </summary>
/// <param name="dataFolder">앱 데이터 폴더 — Codex 지휘자 방 기록(<see cref="CodexChatLog"/>)이 있는 세션은 그것을 읽는다. null이면 보지 않는다.</param>
public sealed class ChatTranscripts(Func<string> projectsRoot, Func<string>? dataFolder = null)
{
    private sealed class Entry
    {
        public readonly Lock Gate = new();
        public ChatResume? Resume;
        public CodexChatLog.Resume? CodexResume;
    }

    private readonly ConcurrentDictionary<string, string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Entry> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>지운 방의 읽어 둔 기록을 버린다.</summary>
    public void Forget(string sessionId)
    {
        _paths.TryRemove(sessionId, out _);
        _cache.TryRemove(sessionId, out _);
    }

    /// <summary>세션 기록 파일. 아직 없으면(첫 말 전) null.</summary>
    public string? Find(string sessionId)
    {
        if (_paths.TryGetValue(sessionId, out var known) && File.Exists(known)) return known;
        var root = projectsRoot();
        if (!Directory.Exists(root)) return null;
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var path = Path.Combine(dir, sessionId + ".jsonl");
            if (File.Exists(path)) return _paths[sessionId] = path;
        }
        return null;
    }

    /// <summary>그 방 대화 기록 파일 (Codex 방이면 앱 데이터 폴더의 것). 없으면 null.</summary>
    public string? RecordPath(string sessionId) => CodexPath(sessionId) ?? Find(sessionId);

    public long? Size(string sessionId) => RecordPath(sessionId) is { } path ? new FileInfo(path).Length : null;

    /// <summary>Codex 지휘자 방 기록 파일 (있을 때만).</summary>
    private string? CodexPath(string sessionId) =>
        dataFolder is not null && Guid.TryParseExact(sessionId, "D", out _) && CodexChatLog.PathOf(dataFolder(), sessionId) is var path && File.Exists(path) ? path : null;

    /// <summary>세션 기록 본문. 파일이 없으면 null. 읽다 실패하면 FormatError가 있는 결과 (다음엔 처음부터).</summary>
    public ChatTranscript? Read(string sessionId)
    {
        // Codex 기록(파일 하나 확인)을 먼저 — Codex 방은 Claude 기록이 없어 Find가 매번 프로젝트 폴더를 다 훑는다
        if (ReadCodex(sessionId) is { } codex) return codex;
        if (Find(sessionId) is not { } path) return null;
        var entry = _cache.GetOrAdd(sessionId, _ => new Entry());
        lock (entry.Gate)
        {
            var (chat, resume) = ClaudeChatReader.ReadMore(path, entry.Resume);
            entry.Resume = resume;
            return chat;
        }
    }

    /// <summary>Codex 지휘자 방 기록 (세션 ID 이름의 파일). 없으면 null.</summary>
    private ChatTranscript? ReadCodex(string sessionId)
    {
        if (CodexPath(sessionId) is not { } path) return null;
        var entry = _cache.GetOrAdd(sessionId, _ => new Entry());
        lock (entry.Gate)
        {
            var (chat, resume) = CodexChatLog.ReadMore(path, entry.CodexResume);
            entry.CodexResume = resume;
            return chat;
        }
    }
}
