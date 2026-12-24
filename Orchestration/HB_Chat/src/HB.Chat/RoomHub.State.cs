namespace HB.Chat;

/// <summary>방이 지금 하는 일.</summary>
public enum RoomNow
{
    /// <summary>쉼 — 다음 말을 받는다.</summary>
    Idle,
    Answering,
    /// <summary>승인 카드가 답을 기다린다 (질문 카드도 떠 있으면 승인이 먼저).</summary>
    Approval,
    Question,
}

public enum TurnOutcome
{
    Ok,
    Failed,
    Stopped,
}

/// <summary>끝난 턴 하나: 어떻게 · 언제.</summary>
public sealed record TurnEnd(TurnOutcome Outcome, DateTimeOffset At);

/// <summary>
/// 방의 지금과 마지막 턴의 끝. LastEnd는 이 앱을 켠 뒤 끝난 턴이 없으면 null (그 전의 실패는 방 색인의 <see cref="Room.LastError"/>).
/// 카드는 턴이 끝난 뒤 백그라운드 작업이 띄울 수도 있다 — 그때도 Now는 기다림이다.
/// </summary>
public sealed record RoomState(RoomNow Now, TurnEnd? LastEnd);

/// <summary>방 상태 한 자리: 목록 · 표정 · 다른 방에서 볼 상태가 모두 여기서 나온다.</summary>
public sealed partial class RoomHub
{
    public RoomState StateOf(string roomId)
    {
        if (!_rooms.TryGetValue(roomId, out var live)) return new(RoomNow.Idle, null);
        lock (live.Gate)
            return new(live.Cards.WaitingFace switch
            {
                Face.Approval => RoomNow.Approval,
                Face.Question => RoomNow.Question,
                _ => live.Busy ? RoomNow.Answering : RoomNow.Idle,
            }, live.LastEnd);
    }

    /// <summary>방 목록에 보일 실행 상태: 쉼 · 실행 중 · 답 기다림(승인 · 질문 카드) (실패는 방 색인의 LastError로 따로 본다).</summary>
    public RoomActivity ActivityOf(string roomId) => StateOf(roomId).Now switch
    {
        RoomNow.Idle => RoomActivity.Idle,
        RoomNow.Answering => RoomActivity.Busy,
        _ => RoomActivity.Approval,
    };

    /// <summary>끝난 턴의 표정.</summary>
    private static Face EndFace(TurnOutcome outcome) => outcome switch
    {
        TurnOutcome.Ok => Face.Done,
        TurnOutcome.Stopped => Face.Stopped,
        _ => Face.Failed,
    };
}
