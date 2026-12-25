namespace HB.Chat;

/// <summary>
/// 폴더 고르기 창의 한 단계. Path가 비면 드라이브 목록이고, Parent는 위로 갈 곳(드라이브 목록이면 null). Name은 이름 칸에 넣을 만한 이름,
/// Why는 지금 폴더를 고를 수 없는 까닭 (null이면 고를 수 있음), More는 <see cref="FolderBrowser.MaxFolders"/>에서 잘렸는지. Files는 실행 파일을 고를 때의 .exe 이름.
/// </summary>
public sealed record FoldersJson(string Path, string? Parent, string Name, IReadOnlyList<string> Folders, bool More, string? Why, IReadOnlyList<string> Files);

/// <summary>
/// 폴더 고르기 창에 보일 하위 폴더 이름 (파일 · 크기 없음). 브라우저의 폴더 고르기는 절대 경로를 주지 않아 서버가 목록을 준다.
/// 네트워크 드라이브와 숨김 · 시스템 폴더 · 링크는 빼고, 링크를 거치는 경로는 열지 않는다. 저장할 때 그곳의 검사를 다시 거친다.
/// 실행 파일을 고를 때는 .exe 이름도 주고 숨김 폴더도 보인다 — 도구가 깔리는 AppData가 숨김이다.
/// </summary>
public static class FolderBrowser
{
    public const int MaxFolders = 1000;

    /// <param name="why">고른 폴더를 쓸 곳의 검사 (폴더 → 고를 수 없는 까닭).</param>
    /// <param name="exes">실행 파일 고르기.</param>
    public static (FoldersJson? Folders, string? Error) List(string? path, Func<string, string?> why, bool exes = false)
    {
        if (string.IsNullOrWhiteSpace(path))
            return (new("", null, "", [.. DriveInfo.GetDrives()
                .Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Ram or DriveType.CDRom && d.IsReady).Select(d => d.Name)],
                false, "드라이브를 고르세요.", []), null);
        if (WorkspaceStore.WhyNotLocal(path, out var full) is { } error) return (null, error);
        try
        {
            var folder = new DirectoryInfo(full);
            // IgnoreInaccessible: 열 수 없는 폴더를 빈 폴더로 보이지 않게
            static List<string> Names(IEnumerable<FileSystemInfo> found) => [.. found.Select(f => f.Name).Order(StringComparer.CurrentCultureIgnoreCase)];
            var names = Names(folder.EnumerateDirectories("*", new EnumerationOptions
            {
                IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint | (exes ? 0 : FileAttributes.Hidden),
            }));
            var files = exes ? Names(folder.EnumerateFiles("*.exe", new EnumerationOptions { IgnoreInaccessible = false })) : [];
            return (new(full, Path.GetDirectoryName(full) ?? "", WorkspaceStore.SuggestName(full), [.. names.Take(MaxFolders)],
                names.Count > MaxFolders || files.Count > MaxFolders, why(full), [.. files.Take(MaxFolders)]), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, $"폴더를 열지 못했습니다: {ex.Message}"); }
    }
}
