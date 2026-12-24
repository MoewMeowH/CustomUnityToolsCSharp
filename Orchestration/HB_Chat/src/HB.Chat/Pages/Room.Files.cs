using HB.Orchestration.ChatUi;
using Microsoft.AspNetCore.Mvc;

namespace HB.Chat.Pages;

/// <summary>대화 글에 적힌 경로(Ref 그대로)가 가리키는 작업 폴더 파일.</summary>
public sealed record FileRefJson(string Ref, string Path, int? Line);

public sealed record FileRefsJson(IReadOnlyList<FileRefJson> Files);

/// <summary>파일 하나를 읽기 전용으로. Text가 null이면 Why가 까닭, Html은 .md만 (SafeMarkdown).</summary>
public sealed record FileJson(string Path, string? Text, string? Html, string? Why);

/// <summary>대화 글 속 파일 경로 (React 화면) — 있는 파일만 링크로 만들고, 누르면 글로 보인다.</summary>
public sealed partial class RoomModel
{
    /// <summary>글 속 경로들 가운데 작업 폴더에 있는 것만 돌려준다. 읽기만 하지만 목록이 길어 POST로 받는다.</summary>
    public async Task<IActionResult> OnPostFileRefs(string id, string[]? refs)
    {
        if (!RoomStore.IsRoomId(id) || store.Get(id) is not { } room) return NotFound();
        Room = room;
        if (WorkspacePath is not { } folder) return Json(new FileRefsJson([]));
        var found = await WorkspaceFiles.FindAsync(folder, refs ?? [], () => git.FilesAsync(folder));
        return Json(new FileRefsJson([.. found.Select(f => new FileRefJson(f.Key, f.Value.Path, f.Value.Line))]));
    }

    public IActionResult OnGetFileJson(string id, string? path)
    {
        if (!RoomStore.IsRoomId(id) || store.Get(id) is not { } room) return NotFound();
        Room = room;
        if (WorkspaceFiles.Open(WorkspacePath, path) is not { } file) return NotFound("작업 폴더에 없는 파일입니다.");
        var (text, why) = WorkspaceFiles.Read(file);
        var html = text is not null && file.Extension.Equals(".md", StringComparison.OrdinalIgnoreCase) ? SafeMarkdown.ToHtml(text, SafeMarkdown.Default) : null;
        return Json(new FileJson(path!, text, html, why));
    }
}
