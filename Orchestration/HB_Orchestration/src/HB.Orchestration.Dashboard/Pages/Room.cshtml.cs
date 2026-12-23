using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using HB.Orchestration.ChatUi;
using HB.Orchestration.Shared;

namespace HB.Orchestration.Dashboard.Pages;

/// <summary>
/// 세션 하나: 대화(읽기 전용) · 이어진 실행 · 불러온 지침.
/// 채팅 앱(HB_Chat)의 방은 대화를 앱에서 보므로 여기서는 나머지만 보인다 (앱 주소가 설정돼 있지 않으면 대화도 보인다).
/// </summary>
public sealed class RoomModel(ChatRoomService rooms, ChatAppRooms appRooms) : PageModel
{
    /// <summary>이보다 긴 에이전트 응답은 접어 둔다 (사용자 · 지휘자 말은 접지 않는다).</summary>
    public const int FoldChars = 1500;

    public ChatRoomService.SessionDetail Detail { get; private set; } = null!;

    /// <summary>이 세션이 채팅 앱의 방이면 그 방.</summary>
    public ChatAppRoom? AppRoom { get; private set; }

    public string SessionTitle => AppRoom?.Title ?? Detail.Chat?.Title ?? rooms.TitleOf(Detail.Session);

    /// <summary>실행으로 이어지지 않은 run_mode 호출 (실행 전 거절 · 후보 여럿 · 겹침).</summary>
    public int UnlinkedCalls => Detail.Links.Count(l => l.Kind is not (RunLinkKind.Confirmed or RunLinkKind.Estimated));

    public int InstructionFiles => Detail.Session.Instructions.SelectMany(i => i.Files).Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    public IActionResult OnGet(string id)
    {
        AppRoom = appRooms.For(id);
        if (rooms.Detail(id, withChat: AppRoom?.Link is null) is not { } detail) return NotFound();
        Detail = detail;
        return Page();
    }

    private readonly HashSet<string> _anchored = new(StringComparer.Ordinal);

    /// <summary>#run-… 링크가 닿을 자리. 대화에 그 실행의 말풍선이 있으면 대화 쪽에 있으므로 표에는 두지 않는다. 같은 실행이 두 줄이면 첫 줄만.</summary>
    public string? RunAnchor(string? runId) =>
        runId is not null && Detail.Chat?.Messages.Any(m => m.RunId == runId) != true && _anchored.Add(runId) ? $"run-{runId}" : null;

    public static string KindLabel(RunLink l) => l.Kind switch
    {
        RunLinkKind.Confirmed => "확정",
        RunLinkKind.Estimated => "추정(시각·모드)",
        RunLinkKind.Ambiguous => $"후보 {l.Candidates}개",
        RunLinkKind.Contested => $"겹침 (같은 실행을 {l.Candidates}개 호출이 추정)",
        _ when l.Call.ResultSource == ClaudeTranscriptReader.RejectedSource => "실행 전 거절",
        _ => "연결 없음",
    };

    public HtmlString Render(RoomMessage m) =>
        new(StickerRenderer.Replace(SafeMarkdown.ToHtml(m.Markdown, m.Role == RoomRole.User ? SafeMarkdown.KeepLineBreaks : SafeMarkdown.Default), rooms.Stickers));

    public HtmlString Sticker(string tag) => new(StickerRenderer.Html(tag, rooms.Stickers));

    public static bool Folds(RoomMessage m) =>
        m.Role is not (RoomRole.User or RoomRole.Conductor) && m.Markdown.Length > FoldChars;

    public static string RoleClass(RoomRole role) => role.ToString().ToLowerInvariant();

    /// <summary>아바타 글자: 이름의 첫 글자 (영문은 대문자).</summary>
    public static string Initial(RoomMessage m) =>
        string.IsNullOrEmpty(m.Name) ? "?" : char.ToUpperInvariant(m.Name[0]).ToString();
}
