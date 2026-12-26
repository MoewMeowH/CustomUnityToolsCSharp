using HB.Orchestration.Shared;
using HB.Orchestration.ChatUi;
using Microsoft.AspNetCore.Mvc;

namespace HB.Chat.Pages;

/// <summary>말한 사람: 보이는 이름 · 아바타 글자 · 색 · 그림. Source는 프로필을 바꾸기 전 이름 (마우스를 올리면 보인다).</summary>
public sealed record PersonJson(string Name, string Letter, string? Color, string? Image, string? Source = null);

/// <summary>도구 칩. Count가 0이면 "앞 N개" 묶음.</summary>
public sealed record ChipJson(string Label, int Count);

/// <summary>답한 질문 하나. Answer가 null이면 답 글을 읽지 못한 것.</summary>
public sealed record AnswerJson(string Question, string? Answer);

/// <summary>
/// 대화 한 줄 (React 화면). Kind — user · conductor · subagent · system · stopped(중지된 턴) · tools(말풍선 밖 도구 칩) ·
/// run-start(외부 실행 시작) · run(외부 응답) · answer(질문에 답함) · declined(답하지 않음) · note(방 기록 줄) · files(지휘자가 보여 준 파일).
/// Line은 세션 기록 줄 번호 — 시각으로 끼운 것(run · answer · note · files)은 바로 뒤 말의 줄이고, 마지막 말보다 뒤면 null.
/// Html은 서버가 SafeMarkdown으로 그린 본문, Chars는 원문 글자 수, Head는 원문 앞부분 (진행 중 글과 겹치는지 볼 때).
/// </summary>
public sealed record MessageJson(string Key, string Kind, int? Line, DateTimeOffset? At)
{
    public PersonJson? Who { get; init; }
    public string? Html { get; init; }
    public string? Detail { get; init; }
    public string? Text { get; init; }
    /// <summary>외부 응답의 갈래: external · apireview · subagent.</summary>
    public string? Class { get; init; }
    public IReadOnlyList<ChipJson>? Chips { get; init; }
    public bool Narration { get; init; }
    public bool Interim { get; init; }
    /// <summary>길어서 접어 둘 말풍선.</summary>
    public bool Fold { get; init; }
    /// <summary>실패한 외부 응답 · 거절된 기록 줄.</summary>
    public bool Failed { get; init; }
    public int Chars { get; init; }
    public string? Head { get; init; }
    /// <summary>원문 Markdown (복사 단추). 사용자 말은 첨부 줄을 뺀 글.</summary>
    public string? Raw { get; init; }
    public string? Link { get; init; }
    /// <summary>외부 실행 시작 줄의 runId (비교 화면을 연다).</summary>
    public string? Run { get; init; }
    /// <summary>외부 응답 아래 붙는 스티커 HTML.</summary>
    public string? Sticker { get; init; }
    public IReadOnlyList<AnswerJson>? Answers { get; init; }
    public string? Shot { get; init; }
    public IReadOnlyList<ShownFileView>? Files { get; init; }
    public string? Room { get; init; }
}

/// <summary>
/// 대화 한 쪽. Trailing은 마지막 말보다 늦은 것 (앞 말 받기에는 없다). Reset이면 붙이지 말고 통째로 바꾼다.
/// Session은 기록의 세션 ID — 바뀌었으면 줄 번호가 이어지지 않는다.
/// UndoLine은 마지막 내 말의 줄 — 그 뒤의 답을 되돌릴 수 있다 (되돌릴 수 없는 방이면 null). Undone은 되살릴 수 있는 되돌리기.
/// </summary>
public sealed record MessagesJson(IReadOnlyList<MessageJson> Items, IReadOnlyList<MessageJson> Trailing, int LastLine, bool HasMore, bool Reset,
    string Session, int? UndoLine, UndoneJson? Undone);

/// <summary>대화 끝의 "되돌렸어요" 줄. Id는 되살리기를 부를 때 그대로 돌려준다.</summary>
public sealed record UndoneJson(string Id, string Text);

/// <summary>턴 도중 도착한 외부 실행 말풍선.</summary>
public sealed record RunsJson(IReadOnlyList<MessageJson> Items);

public sealed record FaceJson(string? Url, string Label);
public sealed record RuleJson(string Rule, string Source);

/// <summary>입력칸 스위치 하나. 이 방에서 쓸 수 없으면 null로 둔다.</summary>
public sealed record SwitchJson(bool On);

/// <summary>방 머리 · 배너 · 입력칸에 쓰는 값 (React 화면). TrashDays는 휴지통 방만.</summary>
public sealed record ChatJson(string Title, string Session, string Level, string LevelName, string LevelText, bool Codex, string Model, string? Effort,
    long? ContextTokens, long? ContextWindow, double? CostUsd, string? Dashboard, int? TrashDays, string? ForkOf, bool ForkSourceGrew, string? LastError,
    IReadOnlyList<RuleJson> InheritedRules, IReadOnlyDictionary<string, FaceJson> Faces, long FaceLeftMs, long EndFaceMs,
    PersonJson User, PersonJson Conductor, IReadOnlyDictionary<string, PersonJson> Subagents,
    bool CanModeRequest, SwitchJson? PlanNext, SwitchJson? AskRunMode, SwitchJson? Chrome, SwitchJson? Peers,
    int ReadUpTo, int MaxPromptChars, int MaxAttachments, long MaxAttachmentBytes);

/// <summary>대화 칸의 JSON. 말풍선 글 · 자리 계산은 Room.cshtml.cs.</summary>
public sealed partial class RoomModel
{
    private const int HeadChars = 80;

    public IActionResult OnGetMessagesJson(string id, int? before, int? after, [FromServices] ProfileView profiles)
    {
        Response.Headers.CacheControl = "no-store";
        if (!Load(id)) return NotFound();
        if (Transcript?.FormatError is { } error) return StatusCode(StatusCodes.Status503ServiceUnavailable, $"세션 기록을 읽지 못했어요: {error}");
        var page = RoomList.Page(Transcript?.Entries ?? [], before, after);
        var items = new List<MessageJson>();
        string Unique(string key) => items.Any(i => i.Key == key) ? Unique(key + "+") : key;
        void Add(MessageJson m) => items.Add(m with { Key = Unique(m.Key) });
        foreach (var e in page.Items)
        {
            var inBubble = e.Speaker == ChatSpeaker.Conductor && !IsStoppedTurn(e);
            if (e.ToolsBefore > 0 && !inBubble) Add(new($"tools:{e.Line}", "tools", e.Line, null) { Chips = Chips(e) });
            foreach (var placed in Placed(e, profiles)) Add(placed);
            Add(Message(e, inBubble, profiles));
        }
        var trailing = before is null || page.Reset ? Placed(null, profiles).ToList() : [];
        return Json(new MessagesJson(items, trailing, LastLine, page.HasMore, page.Reset, Room.SessionId, UndoLine, UndoneLine));
    }

    /// <summary>답하는 중인 글을 그려 준다 (저장하지 않음). open: 글이 더 이어질 때.</summary>
    public IActionResult OnPostLiveHtml(string id, string? text, bool open)
    {
        if (!RoomStore.IsRoomId(id) || store.Get(id) is null) return NotFound();
        return Json(LiveMarkdown.Render(text ?? "", open));
    }

    public IActionResult OnGetRunsJson(string id, int after, [FromServices] ProfileView profiles)
    {
        Response.Headers.CacheControl = "no-store";
        if (!Load(id)) return NotFound();
        if (Transcript?.FormatError is not null) return StatusCode(StatusCodes.Status503ServiceUnavailable);
        return Json(new RunsJson([.. LiveRunsAfter(Transcript?.Entries ?? [], Runs, after).Select(b => Run(b, null, profiles))]));
    }

    public IActionResult OnGetChatJson(string id, [FromServices] ProfileView profiles)
    {
        if (!Load(id)) return NotFound();
        var room = Room;
        var live = room.DeletedAt is null;
        var app = room.Level == PermissionLevel.App && live && room.Engine is null;
        SwitchJson? Switch(bool shown, bool on) => shown ? new(on) : null;
        return Json(new ChatJson(Title, room.SessionId, room.Level.ToString(), RoomRules.LevelName(room.Level), RoomRules.Describe(room.Level, options.Value.AskAppWrites),
            room.IsCodexConductor, ModelLabel, room.Effort, room.ContextTokens, room.ContextWindow, (double?)room.TotalCostUsd, DashboardLink,
            room.DeletedAt is null ? null : Trash.DaysLeft(room, DateTimeOffset.Now), room.ForkOf, ForkSourceGrew, room.LastError,
            room.IsCodexConductor ? [] : [.. InheritedRules.Select(r => new RuleJson(r.Rule, r.Source))],
            Enum.GetValues<Face>().ToDictionary(f => f.ToString(), f => new FaceJson(Faces.Url(f, Stickers), FaceCatalog.Label(f))), EndFaceLeftMs, EndFaceMs,
            Person(profiles, ProfileStore.User, profiles.UserName), Person(profiles, ProfileStore.Conductor, profiles.ConductorName),
            profiles.Store.Subagents().ToDictionary(t => t, t => Person(profiles, ProfileStore.SubPrefix + t, profiles.SubName(t), t), StringComparer.Ordinal),
            CanModeRequest, Switch(ClaudeArgs.PlanMode(room.Level) is not null && live && !room.IsCodexConductor, room.PlanNext),
            Switch(CanModeRequest, room.AskRunMode), Switch(app, room.Chrome), Switch(app, room.Peers),
            room.ReadUpTo ?? -1, RoomHub.MaxPromptChars, Attachments.MaxPerMessage, Attachments.MaxBytes));
    }

    private static PersonJson Person(ProfileView profiles, string? key, string name, string? source = null) =>
        new(name, profiles.Letter(key, name), key is null ? null : profiles.Store.Get(key).Color, profiles.ImageUrl(key), source);

    private static IReadOnlyList<ChipJson> Chips(ChatEntry e) =>
        e.Tools.Count == 0 ? [new($"도구 {e.ToolsBefore}개", 1)] : [.. RoomList.TargetChips(e.Tools, e.ToolTargets).Select(c => new ChipJson(c.Label, c.Count))];

    private MessageJson Message(ChatEntry e, bool inBubble, ProfileView profiles)
    {
        var kind = IsStoppedTurn(e) ? "stopped" : RoleClass(e.Speaker);
        var m = new MessageJson($"{kind}:{e.Line}", kind, e.Line, e.Timestamp);
        if (kind == "stopped") return m;
        var text = e.Speaker == ChatSpeaker.User ? Attachments.Split(e.Text).Body : e.Text.Trim();
        var said = Room.IsCodexConductor && text.EndsWith(CodexChatLog.StoppedMark, StringComparison.Ordinal) ? text[..^CodexChatLog.StoppedMark.Length].TrimEnd() : text; // 흐르던 글에는 없는 꼬리
        m = m with { Html = Render(e).Value, Chars = said.Length, Head = RoomList.Cut(said, HeadChars), Raw = said };
        return e.Speaker switch
        {
            ChatSpeaker.User => m with { Who = Person(profiles, ProfileStore.User, profiles.UserName) },
            ChatSpeaker.Conductor => m with
            {
                Who = Person(profiles, ProfileStore.Conductor, profiles.ConductorName), Narration = e.Narration,
                Chips = inBubble && e.ToolsBefore > 0 ? Chips(e) : null,
            },
            ChatSpeaker.Subagent => m with
            {
                Who = Person(profiles, ProfileStore.SubKey(e.Agent), profiles.SubName(e.Agent), e.Agent ?? "서브에이전트"),
                Detail = e.Title, Interim = e.Interim, Fold = e.Text.Length > RunFoldChars,
            },
            _ => m,
        };
    }

    /// <summary>그 말 앞(null이면 맨 뒤)에 시각으로 끼운 외부 실행 · 질문 답 · 방 기록 줄.</summary>
    private IEnumerable<MessageJson> Placed(ChatEntry? e, ProfileView profiles)
    {
        var merged = e is null ? AnswerPlacement.Merge(Runs.Trailing, Answers.Trailing, Notes.Trailing) : AnswerPlacement.Merge(Runs.For(e), Answers.For(e), Notes.For(e));
        foreach (var (run, answer, note) in merged)
            yield return run is not null ? Run(run, e?.Line, profiles) : answer is not null ? Answer(answer, e?.Line, profiles) : Note(note!, e?.Line, profiles);
    }

    private static string RunKey(RunBubble b) => "run:" + b.Key;

    private MessageJson Run(RunBubble b, int? line, ProfileView profiles)
    {
        var m = new MessageJson(RunKey(b), b.Kind == RunBubbleKind.Start ? "run-start" : "run", line, b.At) { Html = RenderRun(b).Value, Detail = b.Detail, Link = CallLink(b) };
        return b.Kind == RunBubbleKind.Start ? m with { Run = b.RunId } : m with
        {
            Class = RunClass(b), Who = Person(profiles, ProfileStore.AgentKey(b.Name), profiles.AgentName(b.Name), b.Name), Failed = b.IsError,
            Chars = b.Markdown.Length, Raw = b.Markdown, Fold = b.Markdown.Length > RunFoldChars, Sticker = RunSticker(b)?.Value,
        };
    }

    private static MessageJson Answer(ChatAnswer a, int? line, ProfileView profiles) => a.Declined is { } declined
        ? new($"answer:{a.Line}", "declined", line, a.Timestamp) { Text = AnswerPlacement.DeclinedLabel(declined), Detail = declined }
        : new($"answer:{a.Line}", "answer", line, a.Timestamp)
        {
            Who = Person(profiles, ProfileStore.User, profiles.UserName), Answers = [.. a.Items.Select(i => new AnswerJson(i.Question, i.Answer))],
        };

    private MessageJson Note(RoomNote n, int? line, ProfileView profiles) => ShownFiles.Find(options.Value.DataFolder, Room.Id, n.Files) is { } shown
        ? new("files:" + shown.Id, "files", line, shown.At)
        {
            Who = Person(profiles, ProfileStore.Conductor, profiles.ConductorName), Text = shown.Note, Files = ShownFiles.View(options.Value.DataFolder, Room.Id, shown).Files,
        }
        : new($"note:{n.At.UtcTicks}", "note", line, n.At)
        {
            Text = n.Text, Failed = n.Denied, Shot = n.Image is { Length: > 0 } ? n.Image : null, Room = n.Room is { } opened && RoomAlive(opened) ? opened : null,
        };
}
