using HB.Orchestration.Shared;
using Microsoft.AspNetCore.Mvc;

namespace HB.Chat.Pages;

/// <summary>방 안 찾기 결과 하나. Line은 앞 쪽을 받아 갈 기록 줄(질문 카드 답은 바로 뒤 말의 줄, 뒤에 말이 없으면 null), Key는 질문 카드 답 말풍선의 이름.</summary>
public sealed record FindHitJson(int? Line, string? Key, string Who, DateTimeOffset? At, string Snippet);

/// <summary>최근 것부터 Max개까지. Total은 자르기 전 수.</summary>
public sealed record FindJson(IReadOnlyList<FindHitJson> Hits, int Total, int Max);

public sealed partial class RoomModel
{
    private const int FindMax = 200;

    /// <summary>이 방의 말 · 질문 카드 답에서 찾기 (대소문자 무시).</summary>
    public IActionResult OnGetFindJson(string id, string? q, [FromServices] ProfileView profiles)
    {
        Response.Headers.CacheControl = "no-store";
        if (!Load(id)) return NotFound();
        if (Transcript?.FormatError is { } error) return StatusCode(StatusCodes.Status503ServiceUnavailable, $"세션 기록을 읽지 못했습니다: {error}");
        var word = q?.Trim() ?? "";
        if (word.Length > RoomList.QueryMax) return BadRequest($"검색어는 {RoomList.QueryMax}자까지입니다.");
        if (word.Length == 0 || Transcript is not { } t) return Json(new FindJson([], 0, FindMax));
        var found = RoomLine.Of(t).Select(l => (Line: l, At: l.Text.IndexOf(word, StringComparison.OrdinalIgnoreCase))).Where(f => f.At >= 0).Reverse().ToList();
        return Json(new FindJson([.. found.Take(FindMax).Select(f => new FindHitJson(
            f.Line.Entry is null ? t.Entries.FirstOrDefault(e => e.Line > f.Line.Line)?.Line : f.Line.Line, f.Line.Entry is null ? $"answer:{f.Line.Line}" : null,
            f.Line.Entry switch
            {
                { Speaker: ChatSpeaker.Subagent, Agent: var agent } => profiles.SubName(agent),
                { Speaker: ChatSpeaker.Conductor } => profiles.ConductorName,
                { } said => RoomRelay.Speaker(said.Text) ?? profiles.UserName,
                null => profiles.UserName,
            }, f.Line.At, RoomList.Snippet(f.Line.Text, f.At, word.Length)))], found.Count, FindMax));
    }
}
