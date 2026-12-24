using Microsoft.AspNetCore.Mvc;

namespace HB.Chat.Pages;

/// <summary>하위 방의 마지막 보고. Kind는 보이는 이름(끝 · 막힘), Delivered가 false면 아직 총괄 방에 전하지 않은 것.</summary>
public sealed record SubReportJson(string Kind, bool Blocked, string Text, DateTimeOffset At, bool Delivered);

/// <summary>현황판 한 줄. Ahead는 워크트리가 시작 커밋보다 앞선 커밋 수 — 워크트리 방이 아니거나 git이 답하지 않으면 null. 실행 상태는 방 목록(RoomRow)의 것을 쓴다.</summary>
public sealed record SubRoomJson(string Id, string Title, string LevelName, string? Branch, int? Ahead, SubReportJson? Report);

/// <summary>총괄 방의 하위 방 현황판. Wake가 false면 보고가 와도 총괄 방을 깨우지 않는다.</summary>
public sealed record SubRoomsJson(bool Wake, IReadOnlyList<SubRoomJson> Rooms);

/// <summary>총괄 방 곁칸의 하위 방 현황판 (React 화면). 모델을 부르지 않고, 보고 전하기와 깨우기만 바꾼다.</summary>
public sealed partial class RoomModel
{
    public async Task<IActionResult> OnGetSubRoomsJson(string id, [FromServices] WorktreeGit git)
    {
        if (!Load(id)) return NotFound();
        var ct = HttpContext.RequestAborted;
        var rows = await Task.WhenAll(hub.SubRooms(id).OrderBy(r => r.CreatedAt).Select(async r => new SubRoomJson(
            r.Id, RoomList.TitleOf(r, transcripts.Read(r.SessionId)), RoomRules.LevelName(r.Level), r.Worktree?.Branch,
            r.Worktree is { } wt ? await git.AheadAsync(wt.Root, wt.BaseCommit, ct) : null,
            r.Report is { } p ? new(RoomRelay.KindName(p.Kind), p.Kind == RoomReportKind.Blocked, p.Text, p.At, p.DeliveredAt is not null) : null)));
        return Json(new SubRoomsJson(!Room.WakeOff, rows));
    }

    /// <summary>전하지 않은 보고를 지금 총괄 방에 — 깨우기를 껐거나 중지한 뒤여도.</summary>
    public IActionResult OnPostSubReports(string id)
    {
        if (!RoomStore.IsRoomId(id) || store.Get(id) is null) return NotFound();
        return hub.DeliverReports(id, force: true) is { } why ? BadRequest(why) : new JsonResult(new { ok = true });
    }

    /// <summary>보고가 오면 총괄 방을 깨울지. 켜면 밀린 보고도 전한다.</summary>
    public IActionResult OnPostSubWake(string id, bool on)
    {
        if (!RoomStore.IsRoomId(id) || store.Get(id) is null) return NotFound();
        try { store.Update(id, r => r with { WakeOff = !on }); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return BadRequest($"바꾸지 못했습니다: {ex.Message}");
        }
        hub.Touch(id);
        if (on) hub.DeliverReports(id);
        return new JsonResult(new { ok = true });
    }
}
