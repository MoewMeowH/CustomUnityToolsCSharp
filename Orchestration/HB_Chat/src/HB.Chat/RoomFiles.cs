namespace HB.Chat;

/// <summary>
/// 방 하나에 딸린 데이터 폴더의 파일 · 폴더 목록 — 방 지우기(<see cref="Trash"/>)와 주인 없는 파일 쓸기(<see cref="Sweep"/>)가 같이 쓴다. 방 ID로 이름 짓는 파일을 새로 만들면 여기에 더한다.
/// 워크트리(worktrees/)는 쓰다 만 임시 파일만 치운다 — 나머지는 사본 대조가 필요해 <see cref="WorktreeService"/>가, Claude 세션 기록은 앱 밖이라 아무도 지우지 않는다.
/// </summary>
internal static class RoomFiles
{
    /// <summary>방 ID 이름의 폴더: 첨부 · 지휘자 브라우저 프로필(쿠키 · 로그인) · 스크린샷 · 지휘자가 보여 준 파일 · 답 되돌리기 자료(떠 둔 파일).</summary>
    private static readonly string[] Folders = [AttachmentFolder, "browser", "browser-shots", "shown-files", RoomUndo.FolderName];

    private const string AttachmentFolder = "attachments", ChatFolder = "codex-chat";

    /// <summary>
    /// 방 ID가 든 파일 (폴더, ID 앞, ID 뒤): 고친 파일 기록 · 보내지 못한 말 · 메모 · 변경 탭 코멘트 · 작업 승인, 실행 도중 앱이 죽어 남은 방별 MCP 설정(실행 토큰 · 서버 env가 들어 있다).
    /// </summary>
    private static readonly (string Folder, string Before, string After)[] Files =
    [
        ("room-edits", "", ".json"), ("room-edits", "", ".json.broken"), ("room-queue", "", ".json"), ("room-queue", "", ".json.broken"), ("room-memo", "", ".md"), ("diff-comments", "", ".json"), ("work-approvals", "", ".json"),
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

    /// <summary>쓸기가 남겨 두는 시간 — 만드는 중인 것을 지우지 않게.</summary>
    private static readonly TimeSpan OrphanKeep = TimeSpan.FromDays(1);

    /// <summary>서버별 MCP 설정을 남겨 두는 시간. 오래 쓴 것도 내용이 같으면 다시 쓰지 않아 옛날 것으로 보이지만, 다음 실행이 다시 만든다.</summary>
    private static readonly TimeSpan ServerConfigKeep = TimeSpan.FromDays(30);

    /// <summary>방의 파일 · 폴더가 하나라도 남아 있는지. 데이터 폴더 바로 아래 것(실행 때 다시 만드는 MCP 설정)은 보지 않는다.</summary>
    public static bool Any(string dataFolder) =>
        Folders.Any(name => Items(dataFolder, name).Any(i => i is DirectoryInfo && RoomStore.IsRoomId(i.Name)))
        || Files.Any(f => f.Folder.Length > 0 && Items(dataFolder, f.Folder).Any(i => i is FileInfo && RoomStore.IsRoomId(IdIn(i.Name, f.Before, f.After))))
        || Items(dataFolder, ChatFolder).Any(i => i is FileInfo && Guid.TryParseExact(IdIn(i.Name, "", ".jsonl"), "D", out _));

    /// <summary>
    /// 방 목록(휴지통 포함)에 없는 방의 것과 쓰다 만 임시 파일을 지운다 — 하루 넘게 바뀌지 않은 것만. 지운 수.
    /// 이름이 방 ID(대화 기록은 세션 ID) 모양이 아닌 것 · 링크 · 산 방이 이어받은 첨부는 남긴다.
    /// 방 목록을 믿을 수 없거나(<see cref="RoomStore.Untrusted"/>) 비었으면 아무것도 하지 않는다.
    /// </summary>
    public static int Sweep(string dataFolder, RoomStore store, DateTimeOffset now)
    {
        if (store.Untrusted is not null) return 0;
        bool Old(FileSystemInfo i) => IsOld(i, now, OrphanKeep);
        // 파일을 먼저, 방 목록을 나중에 읽는다 — 그 사이 만든 방의 것을 주인 없다고 보지 않게
        var folders = Folders.SelectMany(name => Items(dataFolder, name).OfType<DirectoryInfo>().Where(Old).Select(d => (Name: name, Item: d))).ToList();
        var files = Files.SelectMany(f => Items(dataFolder, f.Folder).OfType<FileInfo>().Where(Old).Select(i => (Id: IdIn(i.Name, f.Before, f.After), Item: i)))
            .Where(f => RoomStore.IsRoomId(f.Id)).ToList();
        var chats = Items(dataFolder, ChatFolder).OfType<FileInfo>().Where(Old).Select(i => (Id: IdIn(i.Name, "", ".jsonl"), Item: i))
            .Where(f => Guid.TryParseExact(f.Id, "D", out _)).ToList();
        var unfinished = Files.Select(f => f.Folder).Append(ChatFolder).Append("worktrees").Distinct()
            .SelectMany(name => Items(dataFolder, name).OfType<FileInfo>()).Where(f => f.Extension == ".tmp" && Old(f)).ToList();

        var rooms = store.All();
        if (rooms.Count == 0) return 0;
        var ids = rooms.Select(r => r.Id).ToHashSet();
        var inherited = rooms.SelectMany(r => r.AttachFrom).ToHashSet();
        var sessions = rooms.Select(r => r.SessionId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        IEnumerable<FileSystemInfo> orphans =
        [
            .. folders.Where(f => RoomStore.IsRoomId(f.Item.Name) && !ids.Contains(f.Item.Name) && !(f.Name == AttachmentFolder && inherited.Contains(f.Item.Name)))
                .Select(f => f.Item),
            .. files.Where(f => !ids.Contains(f.Id!)).Select(f => f.Item),
            .. chats.Where(f => !sessions.Contains(f.Id!)).Select(f => f.Item),
            .. unfinished,
        ];
        return orphans.Count(TryDelete);
    }

    /// <summary>
    /// 30일 넘은 서버별 MCP 설정(mcp-서버-해시.json — 서버 env가 들어 있다)을 지운다. 지운 수.
    /// 실행 중인 claude가 읽을 수 있으므로 앱이 요청을 받기 전에만 부른다.
    /// </summary>
    public static int SweepServerConfigs(string dataFolder, DateTimeOffset now) =>
        Items(dataFolder, "").OfType<FileInfo>()
            .Where(f => IdIn(f.Name, "mcp-", ".json") is { Length: > 13 } name && name[^13] == '-' && RoomStore.IsRoomId(name[^12..]) // 해시도 12자 16진
                && !Files.Any(r => RoomStore.IsRoomId(IdIn(f.Name, r.Before, r.After))) && IsOld(f, now, ServerConfigKeep))
            .ToList().Count(TryDelete);

    /// <summary>그 폴더 바로 아래 것들 (링크는 빼고). 폴더가 없거나 링크거나 읽지 못하면 빈 목록.</summary>
    private static List<FileSystemInfo> Items(string dataFolder, string name)
    {
        try
        {
            var folder = new DirectoryInfo(Path.Combine(dataFolder, name));
            if (!folder.Exists || name.Length > 0 && IsLink(folder)) return [];
            return [.. folder.EnumerateFileSystemInfos().Where(i => !IsLink(i))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static bool IsLink(FileSystemInfo item) => item.Attributes.HasFlag(FileAttributes.ReparsePoint);

    private static bool IsOld(FileSystemInfo item, DateTimeOffset now, TimeSpan keep) => now.UtcDateTime - item.LastWriteTimeUtc > keep;

    /// <summary>이름에서 앞 · 뒤를 뗀 가운데. 모양이 다르면 null.</summary>
    private static string? IdIn(string name, string before, string after) =>
        name.Length > before.Length + after.Length && name.StartsWith(before, StringComparison.Ordinal) && name.EndsWith(after, StringComparison.Ordinal)
            ? name[before.Length..^after.Length] : null;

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
