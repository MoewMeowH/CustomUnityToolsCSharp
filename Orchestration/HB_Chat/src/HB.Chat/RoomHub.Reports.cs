namespace HB.Chat;

/// <summary>
/// 하위 방 보고를 총괄 방에 전하기: 하위 방의 턴이 끝났거나 총괄 방이 쉬게 됐을 때, 전하지 않은 보고를 모아 총괄 방의 말로 보낸다.
/// 총괄 방이 바쁘면 큐에 넣지 않고 기다린다 — 큐에 들면 기다리는 사이 바뀐 보고를 고칠 수 없고 사용자 말 사이에 끼어든다.
/// </summary>
public sealed partial class RoomHub
{
    /// <summary>보고를 모아 보내기와 전함 표시를 한 줄로 세운다 — 같은 보고를 두 번 보내지 않게. 잠금 차례: (워크트리 방을 저장하는 잠금 →) 이것 → _startGate → 방 Gate.</summary>
    private readonly Lock _reportGate = new();

    /// <summary>턴 결과를 받은 뒤 보고를 정리하기 바로 앞 (시험이 그 틈에 끼어든다).</summary>
    internal Action<string>? TurnSettling { get; init; }

    /// <summary>그 총괄 방의 하위 방 (휴지통 빼고).</summary>
    public IReadOnlyList<Room> SubRooms(string leadId) => [.. store.All().Where(r => r.Lead == leadId && r.DeletedAt is null)];

    /// <summary>하위 방의 보고를 남긴다. 전하기는 그 방의 턴이 끝난 뒤에. 까닭, 되면 null.</summary>
    internal string? SaveReport(string roomId, RoomReportKind kind, string text)
    {
        string? lead;
        lock (_reportGate)
        {
            if (store.Get(roomId) is not { Role: RoomRole.Sub } room) return "총괄 방에 보고하는 하위 방에서만 쓸 수 있습니다.";
            lead = room.Lead;
            if (store.Get(lead!) is null) return "총괄 방이 지워졌습니다 — 보고할 내용은 이 방의 답에 적으세요.";
            var report = new RoomReport(Guid.NewGuid().ToString("N")[..10], kind, text, DateTimeOffset.Now);
            if (store.Update(roomId, r => r with { Report = report }) is null) return "보고를 저장하지 못했습니다.";
        }
        Touch(roomId);
        Touch(lead!);
        return null;
    }

    /// <summary>카드에서 허용한 총괄 방 글을 하위 방에 보낸다. 기다리다 차례가 오면 관계 · 권한을 다시 본다. 까닭, 되면 null.</summary>
    internal string? Relay(string subId, string text) => Enqueue(subId, RoomRelay.SendText(text), interrupt: false, fromLead: true);

    /// <summary>
    /// 전하지 않은 보고를 총괄 방에 보낸다. force = 사용자가 직접 누름 — 깨우기를 껐거나 중지한 뒤여도 보낸다.
    /// 보냈거나 저절로 부른 때 보낼 것이 없으면 null, 아니면 까닭.
    /// </summary>
    public string? DeliverReports(string leadId, bool force = false)
    {
        lock (_reportGate)
        {
            if (_disposed || store.Get(leadId) is not { DeletedAt: null, IsSub: false, IsCodexConductor: false } lead) return "총괄 방이 없거나 휴지통에 있습니다.";
            _rooms.TryGetValue(leadId, out var live);
            if (!force && (lead.WakeOff || lead.ReportsStopped)) return null;
            if (!force && live is not null)
                lock (live.Gate) if (live.Busy || live.ReportHold) return null;
            var waiting = SubRooms(leadId).Where(r => r.Report is { DeliveredAt: null } && (force || !InTurn(r.Id))).OrderBy(r => r.Report!.At).ToList();
            if (waiting.Count == 0) return force ? "전할 보고가 없습니다." : null;
            var (text, used) = RoomRelay.Reports(waiting);
            return Enqueue(leadId, text, interrupt: false, reports: used);
        }
    }

    /// <summary>전하지 않은 보고가 있는 총괄 방 모두에 보낸다 (앱을 켰을 때 · 새 실행 막기를 풀었을 때).</summary>
    public void DeliverAllReports()
    {
        foreach (var lead in store.All().Where(r => r.Lead is not null && r.Report is { DeliveredAt: null }).Select(r => r.Lead!).Distinct().ToList())
            DeliverReports(lead);
    }

    /// <summary>방이 쉬게 됐거나 휴지통에서 되살아났다 — 하위 방이면 총괄 방에, 아니면 이 방에 밀린 보고를 전한다. 방 잠금 밖에서 부른다.</summary>
    public void DeliverFor(string roomId)
    {
        if (store.Get(roomId) is { } room && (room.IsSub ? room.Lead : room.Id) is { } lead) DeliverReports(lead);
    }

    /// <summary>
    /// /clear로 대화를 새로 시작한 방에 총괄 · 하위 관계를 옮긴다: 하위 방이면 새 방이 보고를 잇고, 총괄 방이면 하위 방들(휴지통 포함)이 새 방에 보고한다.
    /// 옮기면서 깨우지는 않는다 — 밀린 보고는 다음에 어느 쪽이든 턴이 끝날 때 간다.
    /// 새 방은 옛 방의 지금 자리를 잇는다 — 새 방을 만든 뒤 여기까지 오는 사이 옛 방을 넣거나 뺐을 수 있다.
    /// </summary>
    public void MoveRelation(string oldId, string freshId)
    {
        lock (_reportGate)
        {
            if (store.Get(oldId) is not { } old || store.Get(freshId) is not { } fresh) return;
            if (old.Lead is null && old.IsSub == fresh.IsSub && !store.All().Any(r => r.Lead == oldId)) return;
            store.UpdateAll(r =>
                r.Lead == oldId ? r with { Lead = freshId }
                : r.Id == freshId && old.Lead is null ? r with { IsSub = old.IsSub }
                : old.Lead is null ? r
                : r.Id == freshId ? r with { IsSub = true, Lead = old.Lead, Report = old.Report, AskRunMode = old.AskRunMode }
                : r.Id == oldId ? r with { Lead = null, Report = null }
                : r);
            if (old.Lead is not null) Touch(old.Lead);
        }
        Touch(oldId);
    }

    private bool InTurn(string roomId)
    {
        if (!_rooms.TryGetValue(roomId, out var live)) return false;
        lock (live.Gate) return live.Busy;
    }

    /// <summary>
    /// 턴이 끝났다: 실은 보고가 기록에 들어갔으면 전함으로 적는다. 들어가지 않았으면 전하지 않은 채로 둔다.
    /// 보내지 못했거나 적지 못했으면 <see cref="Live.ReportHold"/>를 켜 같은 보고를 되풀이하지 않는다 — 다음에 끝까지 간 턴이 푼다.
    /// 턴이 끝난 뒤에라도 중지했으면(세대가 바뀜) 풀지 않는다.
    /// </summary>
    private void SettleReports(Live live, IReadOnlyList<string>? reports, RunResult result, int generation)
    {
        var ran = !result.NotStarted && !result.Cancelled;
        lock (_reportGate)
        {
            bool logged, release;
            lock (live.Gate)
            {
                logged = live.TurnLogged || ran;
                release = ran && live.Generation == generation;
                if (release) live.ReportHold = false;
                else if (reports is not null && !logged && result.NotStarted) live.ReportHold = true;
            }
            if (release) SaveStopped(live.Id, false);
            if (reports is not null && logged) MarkDelivered(live, reports);
        }
    }

    /// <summary>보고를 전함으로 적는다 (이미 적었으면 그대로). 저장하지 못하면 알리고 저절로 깨우기를 멈춘다. 방 잠금 밖에서.</summary>
    private void MarkDelivered(Live live, IReadOnlyList<string> reports)
    {
        lock (_reportGate)
            try
            {
                foreach (var room in store.All().Where(r => r.Report is { DeliveredAt: null } p && reports.Contains(p.Id)).ToList())
                {
                    store.Update(room.Id, r => r.Report is { } p && reports.Contains(p.Id) ? r with { Report = p with { DeliveredAt = DateTimeOffset.Now } } : r);
                    Touch(room.Id);
                    Touch(live.Id);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                lock (live.Gate) live.ReportHold = true;
                Notice(live, $"하위 방 보고를 전함으로 적지 못했습니다 — 같은 보고가 다시 올 수 있습니다: {ex.Message}");
            }
    }

    /// <summary>총괄 방을 중지했다 — 앱을 다시 켜도 밀린 보고로 깨우지 않게 적는다. 방 잠금 밖에서.</summary>
    private void KeepStopped(Live live)
    {
        lock (_reportGate)
        {
            lock (live.Gate) if (!live.ReportHold) return; // 쉬던 방이거나, 그사이 다음 턴이 풀었다
            if (store.All().Any(r => r.Lead == live.Id)) SaveStopped(live.Id, true);
        }
    }

    /// <summary>하위 방이 없던 방에 첫 하위 방이 붙었다 — 그 전에 중지한 것은 보고와 상관없으니, 보고에 깨어나게 멈춤을 푼다. <see cref="_reportGate"/> 안에서.</summary>
    private void ReleaseReports(string leadId)
    {
        if (_rooms.TryGetValue(leadId, out var live))
            lock (live.Gate) live.ReportHold = false;
        SaveStopped(leadId, false);
    }

    private void SaveStopped(string roomId, bool stopped)
    {
        if (store.Get(roomId) is not { } room || room.ReportsStopped == stopped) return;
        try { store.Update(roomId, r => r with { ReportsStopped = stopped }); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { } // 앱이 떠 있는 동안은 ReportHold가 지킨다
    }
}
