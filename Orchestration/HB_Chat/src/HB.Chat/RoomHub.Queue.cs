namespace HB.Chat;

/// <summary>
/// 기다리는 말 남기기: 큐가 바뀔 때마다 파일에 적고, 앱을 다시 켜면 "보내지 못한 말"로 보인다. 저절로 보내지 않는다 — 사용자가 보내기 · 지우기를 고른다.
/// 하위 방 보고(Reports)는 적지 않는다 — 하위 방에 따로 남아 있어 켤 때 다시 전해진다 (<see cref="DeliverAllReports"/>).
/// </summary>
public sealed partial class RoomHub
{
    /// <summary>기다리는 말을 남기는 곳. 없으면 남기지 않는다 (시험).</summary>
    public RoomQueues? Queues { get; init; }

    /// <summary>앞서 남은 말을 한 번 읽는다. 읽지 못했으면 false — 다음에 다시 읽는다. 방 잠금 안에서.</summary>
    private bool LoadUnsent(Live live)
    {
        if (live.UnsentLoaded || Queues is null) return true;
        if (Queues.Read(live.Id) is not { } left) return false;
        live.Unsent.AddRange(left);
        return live.UnsentLoaded = true;
    }

    private const string UnsentUnreadable = "보내지 못한 말을 읽지 못했습니다 — 파일은 그대로 두었습니다.";

    /// <summary>기록에 들어가지 않은 말을 모두 적는다. 끄는 중이면 적지 않는다 — 큐를 비우는 것이 남은 말을 지우지 않게. 방 잠금 안에서.</summary>
    /// <param name="removing">보냈거나 지운 말을 빼는 저장 — 실패하면 잃는 것이 아니라 다시 보인다.</param>
    private void SaveQueue(Live live, bool removing = false)
    {
        if (Queues is null || _disposed) return;
        var error = !LoadUnsent(live) ? "앞서 남은 말의 파일을 읽지 못했습니다" : Queues.Save(live.Id,
        [
            .. live.Unsent,
            .. live.Running is { } running ? [running with { Unsure = true }] : Array.Empty<QueuedMessage>(),
            .. live.Pending.Where(p => p.Reports is null),
        ]);
        if (error is not null)
            Notice(live, (removing ? "기다리는 말 파일을 고치지 못했습니다 — 앱을 다시 켜면 이미 보냈거나 지운 말이 다시 보일 수 있습니다: "
                : "기다리는 말을 파일에 남기지 못했습니다 — 앱을 끄면 사라질 수 있습니다: ") + error);
    }

    /// <summary>이 턴의 말이 세션 기록에 들어갔다. 방 잠금 안에서.</summary>
    private void SetLogged(Live live)
    {
        live.TurnLogged = true;
        ClearRunning(live);
    }

    private void ClearRunning(Live live)
    {
        if (live.Running is null) return;
        live.Running = null;
        SaveQueue(live, removing: true);
    }

    /// <summary>실행을 시작하지 못한 말은 보내지 못한 말로 돌린다 — 입력칸에 돌려받은 화면이 목록에서 뺀다. 방 잠금 안에서.</summary>
    private void KeepNotStarted(Live live)
    {
        if (live.Running is not { } message) return;
        live.Running = null;
        live.Unsent.Add(message);
        SaveQueue(live);
    }

    /// <summary>보내지 못한 말 하나를 보낸다 — 고른 값 · 총괄 방 글 표시까지 그대로. 답하는 중이면 큐에 든다. 까닭, 되면 null.</summary>
    public string? SendUnsent(string roomId, string messageId)
    {
        if (store.Get(roomId) is null) return "없는 방입니다.";
        var live = _rooms.GetOrAdd(roomId, id => new Live(id, this));
        lock (_startGate) // 잠금 차례: _startGate → 방 Gate
        lock (live.Gate)
        {
            if (!LoadUnsent(live)) return UnsentUnreadable;
            var i = live.Unsent.FindIndex(m => m.Id == messageId);
            if (i < 0) return "이미 보냈거나 지운 말입니다.";
            var message = live.Unsent[i];
            live.Unsent.RemoveAt(i); // 먼저 뺀다 — Enqueue가 적는 파일에 같은 말이 둘 남지 않게
            if (Enqueue(roomId, message.Text, interrupt: false, message.Pick, fromLead: message.FromLead) is { } error)
            {
                live.Unsent.Insert(i, message);
                return error;
            }
        }
        return null;
    }

    /// <summary>보내지 못한 말 하나를 지운다. 까닭, 되면 null.</summary>
    public string? DropUnsent(string roomId, string messageId)
    {
        if (store.Get(roomId) is null) return "없는 방입니다.";
        var live = _rooms.GetOrAdd(roomId, id => new Live(id, this));
        lock (live.Gate)
        {
            if (!LoadUnsent(live)) return UnsentUnreadable;
            if (live.Unsent.RemoveAll(m => m.Id == messageId) == 0) return "이미 보냈거나 지운 말입니다.";
            SaveQueue(live, removing: true);
            Broadcast(live, QueueEvent("queued", live));
        }
        return null;
    }
}
