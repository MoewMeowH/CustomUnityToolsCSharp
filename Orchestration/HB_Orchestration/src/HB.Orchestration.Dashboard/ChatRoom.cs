using System.Collections.Concurrent;
using System.Text;
using HB.Orchestration.Agents;
using HB.Orchestration.ChatUi;
using HB.Orchestration.Shared;

namespace HB.Orchestration.Dashboard;

/// <summary>대화 말풍선의 화자 종류.</summary>
public enum RoomRole
{
    User,
    Conductor,
    /// <summary>외부 에이전트 (GPT · Gemini · DeepSeek 등 run_mode).</summary>
    External,
    /// <summary>검토형 리뷰 (sub_*, 옛 claude-cli 기록).</summary>
    ApiReview,
    /// <summary>검토형 서브에이전트 (Agent 도구 · /self-review 기록).</summary>
    Subagent,
    /// <summary>지휘자가 record_verdicts로 남긴 판정 묶음.</summary>
    Verdict,
    /// <summary>실행 시작 · 백그라운드 알림 · 대화 압축 같은 안내.</summary>
    System,
}

/// <summary>
/// 말풍선 하나. Markdown은 화면이 Markdig로 그린 뒤 [[icon:…]]을 바꾼다. Sticker는 화면이 자동으로 붙인 스티커 (Files 태그).
/// RunId가 있으면 그 실행 스레드에 속한다. Link는 기존 대시보드 화면 (호출 상세 · 서브에이전트 결과 등).
/// </summary>
public sealed record RoomMessage
{
    public required DateTimeOffset? At { get; init; }
    public required RoomRole Role { get; init; }
    public required string Name { get; init; }
    public string? Detail { get; init; }
    public required string Markdown { get; init; }
    public string? Sticker { get; init; }
    public bool IsError { get; init; }
    public int ToolsBefore { get; init; }
    public string? RunId { get; init; }
    public string? Link { get; init; }
    public string? LinkLabel { get; init; }
}

/// <summary>방 하나 = Claude 세션 하나.</summary>
public sealed record ChatRoom
{
    public required ChatTranscript Transcript { get; init; }
    public required string Title { get; init; }
    public required IReadOnlyList<RoomMessage> Messages { get; init; }

    /// <summary>이 방에 이어진 실행 (시작 순).</summary>
    public required IReadOnlyList<string> RunIds { get; init; }

    /// <summary>RunIds 중 추정 연결로만 이어진 실행 (확정 연결 · record_verdicts runId가 없음). 화면이 "추정"으로 표시한다.</summary>
    public IReadOnlySet<string> EstimatedRunIds { get; init; } = new HashSet<string>();

    public string SessionId => Transcript.FileSessionId;
}

/// <summary>
/// 세션 기록 · 호출 기록 · 서브에이전트 결과 · 판정을 시간순 말풍선으로 엮는다.
/// 읽기만 하고 파일을 건드리지 않는다. auto는 상황 → 스티커 태그 (설정이 없으면 null).
/// </summary>
public static class ChatRoomBuilder
{
    /// <summary>판정 묶음 스티커 문턱: (채택 + 부분 × 0.5) / (채택 + 부분 + 기각).</summary>
    public const double MostlyAdopted = 2.0 / 3, MostlyRejected = 1.0 / 3;

    public static ChatRoom Build(
        ChatTranscript transcript,
        IReadOnlyCollection<string> runIds,
        IReadOnlyList<CallRecord> calls,
        IReadOnlyList<SubagentView> subagents,
        IReadOnlyList<VerdictRecord> verdicts,
        Func<string, string?> auto)
    {
        var runSet = runIds.ToHashSet(StringComparer.Ordinal);
        var messages = new List<RoomMessage>();

        // 세션을 이어 열면 기록 안 첫 sessionId(앞 세션)와 파일 이름이 다르다 — 둘 중 하나만 맞아도 이 방의 서브에이전트다.
        var roomSubagents = subagents.Where(v => string.Equals(v.Result.SessionId, transcript.FileSessionId, StringComparison.OrdinalIgnoreCase)
            || (transcript.SessionId is { } recorded && string.Equals(v.Result.SessionId, recorded, StringComparison.OrdinalIgnoreCase))).ToList();
        // 서브에이전트 결과(SubagentHandback — 검토형)로 아래에서 따로 그리는 agentId: 기록의 같은 답은 두 번 두지 않는다
        var handedBack = roomSubagents.Select(v => v.Result.AgentId).ToHashSet(StringComparer.Ordinal);

        foreach (var e in transcript.Entries)
        {
            if (e.Speaker == ChatSpeaker.Subagent && e.AgentId is { } shownId && handedBack.Contains(shownId)) continue;
            messages.Add(new RoomMessage
            {
                At = e.Timestamp,
                Role = e.Speaker switch
                {
                    ChatSpeaker.User => RoomRole.User,
                    ChatSpeaker.Conductor => RoomRole.Conductor,
                    ChatSpeaker.Subagent => RoomRole.Subagent,
                    _ => RoomRole.System,
                },
                Name = e.Speaker switch
                {
                    ChatSpeaker.User => "나",
                    ChatSpeaker.Conductor => "지휘자",
                    ChatSpeaker.Subagent => e.Agent ?? "서브에이전트",
                    _ => "안내",
                },
                Markdown = e.Text,
                // 서버가 요약한 중간 글 — 원문이 아니다. 서브에이전트는 지휘자가 붙인 설명 (중간 보고 표시)
                Detail = e.Narration ? "요약" : e.Speaker == ChatSpeaker.Subagent ? SubagentDetail(e) : null,
                ToolsBefore = e.ToolsBefore,
            });
        }
        // /self-review 기록(self_review 호출)은 서브에이전트 결과 원문과 같은 글이다 — 서브에이전트 말풍선 하나만 둔다.
        var selfReviewShown = roomSubagents
            .Where(v => v.Link is { Kind: SubagentLinkKind.Exact or SubagentLinkKind.Near, Via: "selfReview", RunId: not null })
            .Select(v => v.Link.RunId!)
            .ToHashSet(StringComparer.Ordinal);

        var runCalls = calls.Where(c => c.RunId is not null && runSet.Contains(c.RunId)).ToList();
        // 실행 시작 줄 · 단계마다 마지막 시도 말풍선은 Shared RunBubbles가 만든다 (HB_Chat과 같이 씀, 2-2 e — 옮기기만).
        foreach (var run in runCalls.GroupBy(c => c.RunId!))
            messages.AddRange(RunBubbles.ForRun(run.Key, run, selfReviewShown.Contains(run.Key)).Select(b => FromBubble(b, auto)));

        foreach (var v in roomSubagents)
        {
            var linkedRun = v.Link.RunId is { } r && runSet.Contains(r) ? r : null;
            messages.Add(new RoomMessage
            {
                At = v.Result.ReturnedAt,
                Role = RoomRole.Subagent,
                Name = v.Result.AgentType,
                Detail = v.Result.Description,
                Markdown = v.Result.Message,
                Sticker = auto(AutoSticker.SubagentResult),
                RunId = linkedRun,
                Link = $"/Subagents?Id={Uri.EscapeDataString(v.Result.Key)}",
                LinkLabel = "서브에이전트 결과",
            });
        }

        // record_verdicts 한 번 = 판정 묶음 하나 (같은 실행 · 같은 기록 시각).
        var firstCallOfRun = runCalls.GroupBy(c => c.RunId!).ToDictionary(g => g.Key, g => g.OrderBy(c => c.Timestamp).First().Id, StringComparer.Ordinal);
        foreach (var batch in verdicts.Where(v => runSet.Contains(v.RunId))
                     .GroupBy(v => (v.RunId, At: new DateTimeOffset(v.Timestamp.UtcTicks - v.Timestamp.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero))))
        {
            messages.Add(FromVerdicts(batch.Key.RunId, batch.ToList(), firstCallOfRun.GetValueOrDefault(batch.Key.RunId), auto));
        }

        // 시각이 없는 말(형식 변경)은 맨 앞으로 몰리지 않게 바로 앞 말의 시각을 이어 쓴다 (안정 정렬).
        DateTimeOffset last = DateTimeOffset.MinValue;
        var keyed = new List<(RoomMessage Message, int Index, DateTimeOffset At)>(messages.Count);
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i].At is { } at) last = at;
            keyed.Add((messages[i], i, last));
        }
        var sorted = keyed.OrderBy(x => x.At).ThenBy(x => x.Index).Select(x => x.Message).ToList();

        var orderedRuns = runCalls.GroupBy(c => c.RunId!).OrderBy(g => g.Min(c => c.Timestamp)).Select(g => g.Key).ToList();
        return new ChatRoom { Transcript = transcript, Title = TitleOf(transcript), Messages = sorted, RunIds = orderedRuns };
    }

    /// <summary>세션 제목: 붙인 이름 → 첫 사용자 말 → 세션 ID. 목록과 세션 화면이 같이 쓴다.</summary>
    public static string TitleOf(ChatTranscript transcript) =>
        transcript.Title
        ?? (transcript.Entries.FirstOrDefault(e => e.Speaker == ChatSpeaker.User)?.Text is { } firstUser ? Shorten(firstUser, 60) : transcript.FileSessionId);

    /// <summary>Shared 실행 말풍선 → 대화 말풍선 (시작 줄은 안내, 스티커는 상황 → 태그, 링크는 호출 상세).</summary>
    /// <summary>기록의 서브에이전트 답 머리 옆 글: 설명 · 중간 보고 (없으면 null).</summary>
    private static string? SubagentDetail(ChatEntry e)
    {
        var parts = new[] { e.Title, e.Interim ? "중간 보고" : null }.OfType<string>().ToList();
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    private static RoomMessage FromBubble(RunBubble b, Func<string, string?> auto) => new()
    {
        At = b.At,
        Role = b.Kind switch
        {
            RunBubbleKind.Start => RoomRole.System,
            RunBubbleKind.SelfReview => RoomRole.Subagent,
            RunBubbleKind.ApiReview => RoomRole.ApiReview,
            _ => RoomRole.External,
        },
        Name = b.Name,
        Detail = b.Detail,
        Markdown = b.Markdown,
        Sticker = b.Situation is null ? null : auto(b.Situation),
        IsError = b.IsError,
        RunId = b.RunId,
        Link = $"/Call/{b.CallId}",
        LinkLabel = "호출 상세",
    };

    private static RoomMessage FromVerdicts(string runId, List<VerdictRecord> batch, string? firstCallId, Func<string, string?> auto)
    {
        var sb = new StringBuilder();
        foreach (var v in batch)
        {
            var ids = v.FindingIds is { Count: > 0 } f ? string.Join(", ", f) : v.FindingKey;
            sb.Append("- **").Append(Verdicts.Label(v.Verdict)).Append("** `").Append(ids).Append("` ").Append(v.Summary);
            if (!string.IsNullOrWhiteSpace(v.Reason)) sb.Append(" — ").Append(v.Reason);
            sb.Append('\n');
        }

        var findings = batch.Where(v => !v.IsRequest).ToList();
        var adopted = findings.Count(v => v.Verdict == Verdicts.Adopted) + findings.Count(v => v.Verdict == Verdicts.Partial) * Verdicts.PartialWeight;
        var denominator = findings.Count(v => v.Verdict is Verdicts.Adopted or Verdicts.Partial or Verdicts.Rejected);
        string? situation = denominator == 0 ? null
            : adopted / denominator >= MostlyAdopted ? AutoSticker.VerdictMostlyAdopted
            : adopted / denominator <= MostlyRejected ? AutoSticker.VerdictMostlyRejected
            : AutoSticker.VerdictMixed;

        return new RoomMessage
        {
            At = batch.Max(v => v.Timestamp),
            Role = RoomRole.Verdict,
            Name = "지휘자 판정",
            Detail = $"{batch.Count}건",
            Markdown = sb.ToString(),
            Sticker = situation is null ? null : auto(situation),
            RunId = runId,
            Link = firstCallId is null ? "/Verdicts" : $"/Call/{firstCallId}",
            LinkLabel = firstCallId is null ? "판정" : "호출 상세 · 판정",
        };
    }

    private static string Shorten(string text, int max)
    {
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        return line.Length <= max ? line : line[..max] + "…";
    }
}

/// <summary>실행이 이어진 방: 세션 파일 ID와, 추정 연결로만 이어졌는지.</summary>
public sealed record RunRoom(string SessionId, bool IsEstimated);

/// <summary>
/// 세션 목록 · 세션 하나 · 실행 → 세션 찾기. 실행 → 세션은 세션 요약(run_mode 연결 · record_verdicts runId)만 보고 본문은 읽지 않는다.
/// 본문은 대화를 그릴 때와 목록에 보일 제목 · 말 수를 처음 셀 때만 읽고, 최근 쓴 것부터 한 쪽(Dashboard:ClaudeSessionLimit) + 20개만 들고 있는다.
/// </summary>
public sealed class ChatRoomService(
    CallLogCache log,
    VerdictLogCache verdicts,
    ClaudeSessionsService sessions,
    SubagentResultsService subagents,
    StickerCatalog stickers,
    Microsoft.Extensions.Options.IOptions<DashboardOptions> options)
{
    /// <summary>목록 한 쪽을 매번 다 읽어도 캐시가 갈리지 않게 한 쪽보다 이만큼 크게.</summary>
    public const int CacheSpare = 20;

    private readonly ChatTranscriptCache _cache = new(() => PageSize(options.Value) + CacheSpare);

    /// <summary>세션 파일 → 목록에 보일 제목 · 말 수. 본문과 달리 작아서 모두 들고 있는다 — 쪽을 오갈 때 본문을 다시 읽지 않게.</summary>
    private readonly ConcurrentDictionary<string, (long Bytes, DateTime WriteUtc, SessionLabel Label)> _labels = new(StringComparer.OrdinalIgnoreCase);

    private sealed record SessionLabel(string Title, int Entries);

    private static int PageSize(DashboardOptions o) => Math.Max(1, o.ClaudeSessionLimit);

    /// <param name="Entries">대화의 말 수.</param>
    public sealed record SessionRow(TranscriptSummary Session, int Entries, int RunCount, string Title, IReadOnlyList<RunLink> Links);

    /// <summary>세션을 연 폴더와 그 폴더의 세션 수 (거르기 목록).</summary>
    public sealed record FolderCount(string Dir, int Count);

    /// <param name="Total">거른 뒤 세션 수.</param>
    /// <param name="AllTotal">거르기 전 세션 수.</param>
    public sealed record SessionPage(
        string Root, string? RootError, IReadOnlyList<SessionRow> Rows, IReadOnlyList<FolderCount> Folders, int Total, int AllTotal, int Page, int PageCount);

    /// <summary>세션 하나: 연결된 실행과 (withChat이면) 엮은 대화.</summary>
    /// <param name="VerdictRunIds">run_mode 연결은 없고 record_verdicts로만 이어진 실행.</param>
    /// <param name="RunCount">이어진 실행 수 (확정 · 추정 · 판정의 서로 다른 runId) — 목록의 "실행"과 같은 값.</param>
    /// <param name="FirstCallOfRun">RunId → 그 실행의 첫 기록 Id (호출 상세 링크).</param>
    public sealed record SessionDetail(
        TranscriptSummary Session, IReadOnlyList<RunLink> Links, IReadOnlyList<string> VerdictRunIds, int RunCount, IReadOnlyDictionary<string, string> FirstCallOfRun, ChatRoom? Chat);

    public StickerCatalog Stickers => stickers;

    /// <summary>세션 목록 한 쪽 (최근 수정 순). folder가 있으면 그 폴더에서 연 세션만. 범위를 벗어난 쪽 번호는 가까운 쪽으로 맞춘다.</summary>
    public SessionPage List(string? folder, int page)
    {
        var snap = sessions.Load(log.All);
        var folders = snap.AllSessions.Where(s => !string.IsNullOrEmpty(s.Cwd))
            .GroupBy(s => s.Cwd!, StringComparer.OrdinalIgnoreCase)
            .Select(g => new FolderCount(g.Key, g.Count()))
            .OrderByDescending(f => f.Count).ThenBy(f => f.Dir, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var matched = string.IsNullOrEmpty(folder)
            ? snap.AllSessions
            : snap.AllSessions.Where(s => string.Equals(s.Cwd, folder, StringComparison.OrdinalIgnoreCase)).ToList();

        var size = PageSize(options.Value);
        var pageCount = Math.Max(1, (matched.Count + size - 1) / size);
        page = Math.Clamp(page, 1, pageCount);
        var rows = matched.Skip((page - 1) * size).Take(size).Select(s =>
        {
            var label = LabelOf(s);
            return new SessionRow(s, label.Entries, RunIdsFor(s, snap.Links).Count, label.Title, LinksOf(s, snap));
        }).ToList();
        return new SessionPage(snap.Root, snap.RootError, rows, folders, matched.Count, snap.AllSessions.Count, page, pageCount);
    }

    /// <summary>세션 ID로 세션 하나. 없으면 null. withChat이 false면 대화 본문을 읽지 않는다.</summary>
    public SessionDetail? Detail(string sessionId, bool withChat)
    {
        var calls = log.All;
        var snap = sessions.Load(calls);
        var session = snap.AllSessions.FirstOrDefault(s => string.Equals(s.FileSessionId, sessionId, StringComparison.OrdinalIgnoreCase));
        if (session is null) return null;

        var links = LinksOf(session, snap);
        var runIds = RunIdsFor(session, snap.Links);
        var linked = links.Where(l => l.Kind is RunLinkKind.Confirmed or RunLinkKind.Estimated).Select(l => l.RunId).ToHashSet();
        var firstCalls = calls.Where(c => c.RunId is not null)
            .GroupBy(c => c.RunId!)
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.Timestamp).ThenBy(c => c.Step).First().Id);
        var chat = withChat
            ? ChatRoomBuilder.Build(_cache.Get(session), runIds, calls, subagents.Load(calls).Views, verdicts.Latest, stickers.ForSituation)
                with { EstimatedRunIds = EstimatedRunIds(session, snap.Links) }
            : null;
        return new SessionDetail(session, links, session.VerdictRunIds.Where(r => !linked.Contains(r)).ToList(), runIds.Count, firstCalls, chat);
    }

    /// <summary>세션 제목 (목록과 같은 값).</summary>
    public string TitleOf(TranscriptSummary session) => LabelOf(session).Title;

    /// <summary>파일이 그대로면 본문을 읽지 않는다. 읽기에 실패한 값은 기억하지 않는다.</summary>
    private SessionLabel LabelOf(TranscriptSummary session)
    {
        if (_labels.TryGetValue(session.FilePath, out var had) && had.Bytes == session.FileBytes && had.WriteUtc == session.LastWriteUtc) return had.Label;
        var chat = _cache.Get(session);
        var label = new SessionLabel(ChatRoomBuilder.TitleOf(chat), chat.Entries.Count);
        if (chat.FormatError is null) _labels[session.FilePath] = (session.FileBytes, session.LastWriteUtc, label);
        return label;
    }

    private static List<RunLink> LinksOf(TranscriptSummary session, ClaudeSessionsService.Snapshot snap) =>
        snap.Links.TryGetValue(session, out var links) ? links : [];

    /// <summary>실행이 이어진 세션 ID. 어느 세션에도 없으면 null.</summary>
    public string? SessionOfRun(string runId) => RunRooms().GetValueOrDefault(runId)?.SessionId;

    /// <summary>runId → 이어진 세션 (판정 화면 · 호출 상세의 세션 링크). 세션 요약만 읽는다.</summary>
    public IReadOnlyDictionary<string, RunRoom> RunRooms() => RunRooms(sessions.Load(log.All));

    public static IReadOnlyDictionary<string, RunRoom> RunRooms(ClaudeSessionsService.Snapshot snap) => RunRooms(snap.AllSessions, snap.Links);

    /// <summary>
    /// 순위: run_mode 확정 연결(실행한 세션) > record_verdicts runId(판정만 남긴 세션 — 소급 판정은 다른 세션일 수 있다) > run_mode 추정 연결.
    /// 같은 순위가 여러 세션에 있으면(이어 연 세션은 앞 대화가 새 파일로 복사된다) 먼저 오는 세션 — 최근 수정된 것.
    /// 호출 상세 · 판정 화면 · /Room/Run이 모두 이 규칙을 쓴다 (/self-review 20b90a0a65 C1).
    /// </summary>
    public static IReadOnlyDictionary<string, RunRoom> RunRooms(
        IReadOnlyList<TranscriptSummary> sessions, IReadOnlyDictionary<TranscriptSummary, List<RunLink>> links)
    {
        const int Confirmed = 0, Verdict = 1, Estimated = 2;
        var best = new Dictionary<string, (string Session, int Rank)>(StringComparer.Ordinal);
        void Offer(string runId, string session, int rank)
        {
            if (!best.TryGetValue(runId, out var had) || rank < had.Rank) best[runId] = (session, rank);
        }

        foreach (var session in sessions)
        {
            var list = links.TryGetValue(session, out var l) ? l : [];
            foreach (var link in list)
                if (link.RunId is { } runId && link.Kind is RunLinkKind.Confirmed or RunLinkKind.Estimated)
                    Offer(runId, session.FileSessionId, link.Kind == RunLinkKind.Confirmed ? Confirmed : Estimated);
            foreach (var runId in session.VerdictRunIds)
                Offer(runId, session.FileSessionId, Verdict);
        }
        return best.ToDictionary(kv => kv.Key, kv => new RunRoom(kv.Value.Session, kv.Value.Rank == Estimated), StringComparer.Ordinal);
    }

    private static HashSet<string> EstimatedRunIds(TranscriptSummary session, IReadOnlyDictionary<TranscriptSummary, List<RunLink>> links)
    {
        if (!links.TryGetValue(session, out var list)) return [];
        var confirmed = list.Where(l => l.Kind == RunLinkKind.Confirmed && l.RunId is not null).Select(l => l.RunId!).ToHashSet(StringComparer.Ordinal);
        return list.Where(l => l.Kind == RunLinkKind.Estimated && l.RunId is { } id && !confirmed.Contains(id) && !session.VerdictRunIds.Contains(id))
            .Select(l => l.RunId!).ToHashSet(StringComparer.Ordinal);
    }

    private static List<string> RunIdsFor(TranscriptSummary session, IReadOnlyDictionary<TranscriptSummary, List<RunLink>> links)
    {
        var ids = new HashSet<string>(session.VerdictRunIds, StringComparer.Ordinal);
        if (links.TryGetValue(session, out var list))
            foreach (var l in list)
                if (l.RunId is { } id && l.Kind is RunLinkKind.Confirmed or RunLinkKind.Estimated)
                    ids.Add(id);
        return ids.ToList();
    }
}

/// <summary>
/// 세션 본문 캐시. (경로 · 크기 · 수정 시각)이 같으면 다시 읽지 않고, 파일이 커졌으면 붙은 줄만 이어 읽는다
/// (진행 중인 세션). 상한을 넘으면 가장 오래 안 쓴 것부터 뺀다.
/// 상한은 넣을 때마다 limit()으로 묻는다 (대시보드는 IOptions라 켤 때 값 그대로). 읽기에 실패한 본문(FormatError)은 넣지 않는다 —
/// 잠금 같은 일시적 실패가 파일이 바뀔 때까지 빈 방으로 남지 않게 (/self-review 20b90a0a65 C4).
/// 같은 파일은 항목 잠금으로 한 번에 하나만 읽는다 (이어 읽기 위치를 함께 고쳐 쓰므로).
/// </summary>
public sealed class ChatTranscriptCache(Func<int> limit, ChatTranscriptCache.Reader? read = null)
{
    /// <summary>from이 있으면 이어 읽고, 없으면 처음부터. Resume이 null이면 다음엔 처음부터 읽는다.</summary>
    public delegate (ChatTranscript Chat, ChatResume? Resume) Reader(string path, ChatResume? from);

    private sealed class Entry
    {
        public long Length;
        public DateTime WriteUtc;
        public ChatTranscript? Chat;
        public ChatResume? Resume;
        public long LastUsed;
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Reader _read = read ?? ((path, from) => ClaudeChatReader.ReadMore(path, from));
    private long _clock;

    public int Count => _entries.Count(kv => kv.Value.Chat is not null);

    public bool Contains(string path) => _entries.TryGetValue(path, out var e) && e.Chat is not null;

    public ChatTranscript Get(TranscriptSummary session)
    {
        var path = session.FilePath;
        var entry = _entries.GetOrAdd(path, _ => new Entry());
        ChatTranscript chat;
        lock (entry)
        {
            entry.LastUsed = Interlocked.Increment(ref _clock);
            if (entry.Chat is not null && entry.Length == session.FileBytes && entry.WriteUtc == session.LastWriteUtc) return entry.Chat;

            // 이어 읽을지: 작아진 파일은 ReadMore가 실제 크기로 잡는다 (요청 시점 크기는 동시 요청 사이에 낡을 수 있어 쓰지 않는다,
            // /self-review bcba4ebfcb C4). 크기는 같은데 수정 시각만 다르면 제자리에서 다시 쓰인 것으로 보고 처음부터 (같은 리뷰 C2).
            var rewritten = entry.Chat is not null && entry.Length == session.FileBytes && entry.WriteUtc != session.LastWriteUtc;
            (chat, var resume) = _read(path, rewritten ? null : entry.Resume);
            if (chat.FormatError is not null)
            {
                entry.Chat = null;
                entry.Resume = null;
                _entries.TryRemove(new KeyValuePair<string, Entry>(path, entry));
                return chat;
            }
            // 늦게 도착한 요청의 낡은 크기 · 시각으로 되돌리지 않는다 (C4).
            if (entry.Chat is null || session.LastWriteUtc >= entry.WriteUtc) (entry.Length, entry.WriteUtc) = (session.FileBytes, session.LastWriteUtc);
            (entry.Chat, entry.Resume) = (chat, resume);
        }
        Trim();
        return chat;
    }

    private void Trim()
    {
        var over = _entries.Count - Math.Max(1, limit());
        if (over <= 0) return;
        foreach (var path in _entries.OrderBy(kv => kv.Value.LastUsed).Take(over).Select(kv => kv.Key).ToList())
            _entries.TryRemove(path, out _);
    }
}
