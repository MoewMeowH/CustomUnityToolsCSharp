namespace HB.Chat;

/// <summary>
/// 있는 방을 총괄 방의 하위 방으로 넣고 빼기. 방 · 대화 · 워크트리는 그대로 두고 관계만 바꾼다 — 앱 도구와 규칙은 다음 말부터 그 자리의 것으로 바뀐다.
/// 답하는 중이거나 백그라운드 작업이 도는 방은 바꾸지 않는다 (도구를 바꾸려면 프로세스를 새로 띄워야 해서 그 작업이 끝난다).
/// </summary>
public sealed partial class RoomHub
{
    /// <summary>방 목록에 보이는 제목.</summary>
    internal string TitleOf(Room room) => RoomList.TitleOf(room, transcripts.Read(room.SessionId));

    /// <summary>이 방이 하위 방을 둘 수 없는 까닭 (되면 null).</summary>
    public static string? WhyNotLead(Room? lead) =>
        lead is null || lead.DeletedAt is not null ? "총괄 방이 없거나 휴지통에 있습니다."
        : lead.IsCodexConductor ? "Codex 방에는 하위 방을 둘 수 없습니다."
        : lead.IsSub ? "하위 방에는 하위 방을 둘 수 없습니다."
        : null;

    /// <summary>그 방을 이 총괄 방의 하위 방으로 넣을 수 없는 까닭 (되면 null). lead는 아직 만들지 않은 방이어도 된다 — 권한 단계만 본다.</summary>
    public string? WhyNotLink(Room? lead, Room? room) =>
        WhyNotLead(lead)
        ?? (room is null || room.DeletedAt is not null ? "넣을 방이 없거나 휴지통에 있습니다."
        : room.Id == lead!.Id ? "자기 자신은 하위 방으로 넣을 수 없습니다."
        : room.IsCodexConductor ? "Codex 방은 하위 방이 될 수 없습니다."
        : room.Lead == lead.Id ? "이미 이 방에 딸린 하위 방입니다."
        : room.Lead is { } other && store.Get(other) is { DeletedAt: null } ? "다른 총괄 방에 딸린 방입니다 — 먼저 그 방에서 빼야 합니다."
        : store.All().Any(r => r.Lead == room.Id) ? "하위 방을 둔 방입니다 (휴지통에 있는 것도 셉니다) — 먼저 그 하위 방을 빼거나 지워야 합니다."
        : room.Level > lead.Level ? $"그 방의 권한({RoomRules.LevelName(room.Level)})이 총괄 방({RoomRules.LevelName(lead.Level)})보다 높습니다."
        : WhyNotNow(room.Id));

    /// <summary>그 방을 이 총괄 방에서 뺄 수 없는 까닭 (되면 null).</summary>
    public string? WhyNotUnlink(string leadId, Room? room) =>
        room is null || room.Lead != leadId || room.DeletedAt is not null ? "이 방에 딸린 하위 방이 아닙니다." : WhyNotNow(room.Id);

    private string? WhyNotNow(string roomId) =>
        IsBusy(roomId) ? "답하는 중입니다 — 끝난 뒤에 할 수 있습니다."
        : HasRestingTasks(roomId) ? "백그라운드 작업이 도는 중입니다 — 끝난 뒤에 할 수 있습니다."
        : null;

    /// <summary>
    /// 있는 방을 하위 방으로 넣는다. 총괄 방이 외부 요청 전에 물으면 그 방도 묻게 하고(안 그러면 글을 보낼 수 없다), 이름 없는 방은 목록에 보이는 제목으로
    /// 굳힌다(보고 · 카드가 같은 이름을 쓰게). 까닭, 되면 null.
    /// </summary>
    public string? Link(string leadId, string roomId)
    {
        // 기록을 통째로 읽을 수 있어 잠금 전에. 아직 말이 없는 방은 굳히지 않는다 — 첫 말이 제목이 되게
        var title = store.Get(roomId) is { Title: null } unnamed ? TitleOf(unnamed) : null;
        if (title == RoomList.NoTitle) title = null;
        return Relate(leadId, roomId, () =>
        {
            var lead = store.Get(leadId);
            if (WhyNotLink(lead, store.Get(roomId)) is { } not) return not;
            store.Update(roomId, r => r with { IsSub = true, Lead = leadId, Report = null, AskRunMode = r.AskRunMode || lead!.AskRunMode, Title = r.Title ?? title });
            return null;
        });
    }

    /// <summary>하위 방을 빼서 보통 방으로 되돌린다. 전하지 않은 보고는 버린다. 까닭, 되면 null.</summary>
    public string? Unlink(string leadId, string roomId) => Relate(leadId, roomId, () =>
    {
        if (WhyNotUnlink(leadId, store.Get(roomId)) is { } not) return not;
        store.Update(roomId, r => r with { IsSub = false, Lead = null, Report = null });
        return null;
    });

    /// <summary>새 하위 방을 저장한다. save가 총괄 방을 검사하고 저장하는 동안 그 총괄 방이 다른 방의 하위로 들어가지 못한다.</summary>
    internal Room SaveSub(string leadId, Func<Room> save)
    {
        lock (_reportGate)
        {
            var first = SubRooms(leadId).Count == 0;
            var room = save();
            if (first) ReleaseReports(leadId);
            return room;
        }
    }

    /// <summary>검사와 저장을 한 잠금 안에서 — 두 방이 동시에 서로를 넣거나, 보고가 끼어들거나, 그 방의 턴이 그사이 시작하지 않게.</summary>
    private string? Relate(string leadId, string roomId, Func<string?> change)
    {
        if (store.Get(roomId) is null) return "없는 방입니다.";
        var live = _rooms.GetOrAdd(roomId, id => new Live(id, this));
        try
        {
            lock (_reportGate)
            {
                var first = SubRooms(leadId).Count == 0;
                lock (live.Gate)
                    if (change() is { } not) return not;
                if (first) ReleaseReports(leadId);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return "저장하지 못했습니다: " + ex.Message;
        }
        Touch(roomId);
        Touch(leadId);
        return null;
    }

    /// <summary>
    /// 지휘자가 댄 이름이나 id로 넣거나 뺄 방 하나를 찾는다 (넣을 방은 모든 방에서, 뺄 방은 이 방의 하위 방에서). 제목이 똑같은 방이 하나면 그 방, 아니면 제목에 든 방이 하나일 때만.
    /// 못 찾은 것과 여럿인 것을 가르지 않는다 — 다른 방의 제목을 알아내는 데 쓰지 못하게.
    /// </summary>
    internal LinkTarget? FindLink(string leadId, string name, bool add)
    {
        name = name.Trim();
        if (name.Length == 0) return null;
        IReadOnlyList<Room> rooms = add ? [.. store.All().Where(r => r.DeletedAt is null && r.Id != leadId)] : SubRooms(leadId);
        LinkTarget Found(Room r, bool exact) => new(r, RoomRelay.OneLine(TitleOf(r)), add ? WhyNotLink(store.Get(leadId), r) : WhyNotUnlink(leadId, r), exact);
        if (rooms.FirstOrDefault(r => r.Id == name) is { } byId) return Found(byId, exact: true);
        var titled = rooms.Select(r => (Room: r, Title: TitleOf(r))).ToList();
        var same = titled.Where(t => t.Title.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        var exact = same.Count > 0;
        if (!exact) same = [.. titled.Where(t => t.Title.Contains(name, StringComparison.OrdinalIgnoreCase))];
        return same.Count == 1 ? Found(same[0].Room, exact) : null;
    }
}
