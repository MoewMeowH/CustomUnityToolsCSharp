namespace HB.Chat;

/// <summary>
/// 방 하나에 딸린 데이터 폴더의 파일 · 폴더 목록 — 방 지우기(<see cref="Trash"/>)가 쓴다. 방 ID로 이름 짓는 파일을 새로 만들면 여기에 더한다.
/// 워크트리(worktrees/)는 사본 대조가 필요해 <see cref="WorktreeService"/>가, Claude 세션 기록은 앱 밖이라 아무도 지우지 않는다.
/// </summary>
internal static class RoomFiles
{
    /// <summary>방 ID 이름의 폴더: 첨부 · 지휘자 브라우저 프로필(쿠키 · 로그인) · 스크린샷.</summary>
    private static readonly string[] Folders = ["attachments", "browser", "browser-shots"];

    /// <summary>
    /// 방 ID가 든 파일 (폴더, ID 앞, ID 뒤): 고친 파일 기록 · 메모 · 변경 탭 코멘트 · 작업 승인, 실행 도중 앱이 죽어 남은 방별 MCP 설정(실행 토큰 · 서버 env가 들어 있다).
    /// </summary>
    private static readonly (string Folder, string Before, string After)[] Files =
    [
        ("room-edits", "", ".json"), ("room-memo", "", ".md"), ("diff-comments", "", ".json"), ("work-approvals", "", ".json"),
        ("", "mcp-room-", ".json"), ("", "mcp-terminal-", ".json"),
    ];

    /// <summary>그 방 것을 모두 지운다. 다른 프로그램이 잡고 있어 못 지운 것은 둔다.</summary>
    public static void Delete(string dataFolder, Room room)
    {
        if (!RoomStore.IsRoomId(room.Id)) return; // 색인을 손으로 고쳤어도 다른 폴더를 지우지 않게
        foreach (var folder in Folders)
        {
            // 방금 끝낸 터미널 · 브라우저가 아직 사라지는 중이면 폴더가 잠깐 잡혀 있다
            for (var attempt = 0; attempt < 6 && !TryDelete(new DirectoryInfo(Path.Combine(dataFolder, folder, room.Id))); attempt++) Thread.Sleep(50);
        }
        foreach (var (folder, before, after) in Files) TryDelete(new FileInfo(Path.Combine(dataFolder, folder, before + room.Id + after)));
        new CodexChatLog(() => dataFolder).Delete(room.SessionId); // Codex 방 대화 기록은 세션 ID 이름
    }

    /// <summary>지웠거나 이미 없으면 true.</summary>
    private static bool TryDelete(FileSystemInfo item)
    {
        try
        {
            if (!item.Exists) return true;
            if (item is DirectoryInfo folder) folder.Delete(recursive: true);
            else item.Delete();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
