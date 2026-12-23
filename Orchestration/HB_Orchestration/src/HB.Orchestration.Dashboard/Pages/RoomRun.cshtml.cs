using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HB.Orchestration.Dashboard.Pages;

/// <summary>
/// 실행 → 그 실행이 이어진 세션의 대화 속 자리로 보낸다. 채팅 앱의 방이면 대화를 여기서 보이지 않으므로 실행 기록(그 실행만)으로 보낸다.
/// 이어진 세션이 없으면 그렇다고 알린다.
/// </summary>
public sealed class RoomRunModel(ChatRoomService rooms, ChatAppRooms appRooms) : PageModel
{
    public string RunId { get; private set; } = "";

    public IActionResult OnGet(string runId)
    {
        if (rooms.SessionOfRun(runId) is { } session)
            return Redirect(appRooms.For(session)?.Link is null ? $"/Room/{session}#run-{runId}" : RunUrl(runId));
        RunId = runId;
        return Page();
    }

    /// <summary>실행 기록 화면에서 이 실행만 (기간 제한 없이).</summary>
    public static string RunUrl(string runId) => $"/?Run={Uri.EscapeDataString(runId)}&Days=0";
}
