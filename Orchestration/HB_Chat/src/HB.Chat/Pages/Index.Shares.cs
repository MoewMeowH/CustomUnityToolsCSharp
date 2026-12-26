using Microsoft.AspNetCore.Mvc;

namespace HB.Chat.Pages;

/// <summary>한도를 쓴 몫 한 줄. Room이 없으면 묶은 줄. Percent는 그 표 안에서의 몫, SubPercent는 그 줄에서 서브에이전트가 쓴 몫.</summary>
public sealed record ShareRowJson(string? Room, string Title, double Percent, double SubPercent);

/// <summary>한 출처(Claude · Codex)의 최근 Hours 시간.</summary>
public sealed record ShareTableJson(string Source, int Hours, IReadOnlyList<ShareRowJson> Rows);

public sealed record SharesJson(IReadOnlyList<ShareTableJson> Tables);

public sealed partial class IndexModel
{
    /// <summary>따로 보일 방 수.</summary>
    private const int ShareRooms = 8;

    /// <summary>방마다 쓴 몫 (어림). 다 셀 때까지 기다린다 — 화면은 그동안 "세는 중"을 보인다.</summary>
    public async Task<IActionResult> OnGetSharesJson([FromServices] UsageShares shares)
    {
        var now = DateTimeOffset.Now;
        await shares.CountAsync(now);
        var rooms = store.All();
        // 답을 되돌린 방은 앞 세션에서 쓴 것도 그 방 몫이다
        var claude = rooms.Where(r => !r.IsCodexConductor).SelectMany(r => r.Sessions.Select(s => (Room: r, Session: s)))
            .ToLookup(x => x.Session, x => x.Room, StringComparer.OrdinalIgnoreCase);
        var codex = rooms.Where(r => r.CodexThread is not null).ToLookup(r => r.CodexThread!, StringComparer.OrdinalIgnoreCase);
        return Json(new SharesJson([.. from s in new[] { (Name: "Claude", Codex: false, Rooms: claude), (Name: "Codex", Codex: true, Rooms: codex) }
                                       from hours in new[] { 5, 24 * 7 }
                                       select new ShareTableJson(s.Name, hours, Rows(shares.Used(s.Codex, hours, now), s.Rooms))]));
    }

    private IReadOnlyList<ShareRowJson> Rows(IReadOnlyList<SessionUse> used, ILookup<string, Room> rooms)
    {
        var all = used.Sum(u => u.Total);
        if (all <= 0) return [];
        ShareRowJson Row(string? room, string title, params IEnumerable<SessionUse> of)
        {
            var (total, sub) = (of.Sum(u => u.Total), of.Sum(u => u.Sub));
            return new(room, title, total * 100 / all, total > 0 ? sub * 100 / total : 0);
        }
        var known = used.Where(u => rooms.Contains(u.Session)).GroupBy(u => rooms[u.Session].First()).OrderByDescending(g => g.Sum(u => u.Total)).ToList();
        var rows = known.Take(ShareRooms).Select(g => Row(g.Key.Id, RoomList.TitleOf(g.Key, transcripts.Read(g.Key.SessionId)), g)).ToList();
        if (known.Count > ShareRooms) rows.Add(Row(null, $"그 밖의 방 {known.Count - ShareRooms}개", known.Skip(ShareRooms).SelectMany(g => g)));
        var others = used.Where(u => !rooms.Contains(u.Session)).ToList();
        if (others.Count > 0) rows.Add(Row(null, "방이 아닌 세션", others));
        return rows;
    }
}
