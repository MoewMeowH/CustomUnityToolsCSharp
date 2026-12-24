using HB.Orchestration.Shared;

namespace HB.Chat;

/// <summary>한 방 안에서 찾을 줄 하나. Entry가 null이면 질문 카드 답.</summary>
public sealed record RoomLine(int Line, DateTimeOffset? At, ChatEntry? Entry, string Text)
{
    /// <summary>줄 번호 차례: 말(앱 안내 줄 · 중지된 턴의 자리표시 답은 뺌)과 질문 카드 답. 도구 결과는 없다.</summary>
    public static IReadOnlyList<RoomLine> Of(ChatTranscript t) =>
    [
        .. t.Entries.Where(e => e.Speaker != ChatSpeaker.System && !RoomList.IsStoppedTurn(e)).Select(e => new RoomLine(e.Line, e.Timestamp, e, e.Text))
            .Concat(t.Answers.Where(a => a.Declined is null)
                .Select(a => new RoomLine(a.Line, a.Timestamp, null, string.Join("\n", a.Items.Select(i => $"{i.Question} → {i.Answer}")))))
            .OrderBy(l => l.Line),
    ];
}
