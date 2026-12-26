using Microsoft.Extensions.Options;

namespace HB.Chat;

/// <summary>
/// 휴지통. 방은 DeletedAt을 적어 목록 · 검색 · 보내기에서 빼고, 30일이 지나면(또는 휴지통 화면에서 바로) 방 색인과 그 방에 딸린 파일(<see cref="RoomFiles"/>)을 지운다.
/// 세션 기록(~/.claude/projects)은 지우지 않는다 — 사용자 결정 2026-10-28 "추천대로" (대시보드 기록 · 비용 근거가 남는다).
/// </summary>
public static class Trash
{
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(30);

    /// <summary>완전히 지울 때까지 남은 날 (올림, 0 이상).</summary>
    public static int DaysLeft(Room room, DateTimeOffset now) =>
        room.DeletedAt is { } at ? Math.Max(0, (int)Math.Ceiling((at + KeepFor - now).TotalDays)) : 0;

    /// <summary>
    /// 30일이 지난 방을 지운다: 방 색인에서 빼고 딸린 파일을 지운다. 지운 방 ID 목록.
    /// 방 ID는 12자 16진만 경로에 쓴다 (색인이 손으로 고쳐졌어도 다른 폴더를 지우지 않게). 방 색인을 믿을 수 없으면(<see cref="RoomStore.Untrusted"/>) 아무것도 하지 않는다
    /// — 되살린 목록에는 휴지통에서 방금 꺼낸 방이 아직 휴지통에 있을 수 있다.
    /// </summary>
    /// <param name="worktrees">워크트리 방이 있으면 — 방을 빼기 전에 같은 잠금 안에서 마지막 방이 지워지는 워크트리를 정리 대기에 적는다 (정리는 백그라운드, 적지 못하면 방도 빼지 않고 예외).</param>
    /// <param name="release">색인에서 뺀 방마다, 파일을 지우기 전에.</param>
    public static IReadOnlyList<string> Purge(RoomStore store, string dataFolder, DateTimeOffset now, WorktreeService? worktrees = null,
        Action<Room>? release = null) =>
        store.Untrusted is not null ? [] : Remove(store, dataFolder, r => r.DeletedAt is { } at && now - at >= KeepFor, worktrees, release);

    /// <summary>
    /// 휴지통 즉시 비우기 (4차 C1 — 사용자 희망 "휴지통 즉시 비우기"): 준 방들 중 휴지통에 있는 방만 지운다 — 조건은 잠금 안에서 보므로
    /// 같은 순간 되살린 방은 남는다. "비우기"도 화면에 보인 방 ID만 받는다 — 확인한 범위 밖(그사이 다른 탭이 넣은 방)을 지우지 않게
    ///. 세션 기록은 남김 (4차 결정 C1 "남김").
    /// </summary>
    public static IReadOnlyList<string> DeleteNow(RoomStore store, string dataFolder, IReadOnlyCollection<string> ids, WorktreeService? worktrees = null,
        Action<Room>? release = null) =>
        Remove(store, dataFolder, r => r.DeletedAt is not null && ids.Contains(r.Id), worktrees, release);

    private static IReadOnlyList<string> Remove(RoomStore store, string dataFolder, Func<Room, bool> which, WorktreeService? worktrees, Action<Room>? release)
    {
        if (store.LoadError is not null) return [];
        var before = store.All(); // 세션 ID는 색인에서 빠지면 알 수 없다
        List<string> RemoveRooms() => [.. store.RemoveWhere(which)];
        var removed = worktrees is null ? RemoveRooms() : worktrees.RemoveRooms(which, RemoveRooms);
        foreach (var room in before.Where(r => removed.Contains(r.Id)))
        {
            release?.Invoke(room);
            RoomFiles.Delete(dataFolder, room);
        }
        return removed;
    }
}

/// <summary>앱에서 방을 완전히 지우는 한 길 (30일 정리 · 휴지통 화면): <see cref="Trash"/>에 더해 그 방이 메모리 · 프로세스로 쥔 것도 놓고 화면에 알린다.</summary>
public sealed class RoomRemover(RoomStore store, IOptions<ChatOptions> options, WorktreeService worktrees, Terminals terminals, AgentBrowser browser,
    RoomEdits edits, RoomHub hub, ChatTranscripts transcripts)
{
    public IReadOnlyList<string> Purge(DateTimeOffset now) => Announce(Trash.Purge(store, options.Value.DataFolder, now, worktrees, Release));

    public IReadOnlyList<string> DeleteNow(IReadOnlyCollection<string> ids) =>
        Announce(Trash.DeleteNow(store, options.Value.DataFolder, ids, worktrees, Release));

    /// <summary>파일을 지우기 전에 — 터미널 · 브라우저가 잡고 있으면 지워지지 않는다.</summary>
    private void Release(Room room)
    {
        terminals.Forget(room.Id);
        browser.Close(room.Id, "방 삭제");
        edits.Forget(room.Id);
        hub.ForgetCommands(room.Id);
        foreach (var session in room.Sessions) transcripts.Forget(session);
    }

    private IReadOnlyList<string> Announce(IReadOnlyList<string> removed)
    {
        foreach (var id in removed) hub.Touch(id);
        return removed;
    }
}
