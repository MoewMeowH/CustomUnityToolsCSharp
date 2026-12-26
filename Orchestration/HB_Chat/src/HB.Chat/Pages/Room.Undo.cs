using HB.Orchestration.Shared;
using Microsoft.AspNetCore.Mvc;

namespace HB.Chat.Pages;

/// <summary>마지막 답 되돌리기 · 되살리기 (<see cref="RoomHub.UndoAsync"/>).</summary>
public sealed partial class RoomModel
{
    /// <summary>되돌리기 확인 창에 보일 것 — 아무것도 바꾸지 않지만 claude를 잠깐 띄우므로 POST.</summary>
    public async Task<IActionResult> OnPostUndoPreview(string id) => Answer(await hub.PreviewUndoAsync(id));

    public async Task<IActionResult> OnPostUndo(string id, string? ask, bool files) => Answer(await hub.UndoAsync(id, ask ?? "", files));

    public async Task<IActionResult> OnPostRedo(string id, string? step) => Answer(await hub.RedoAsync(id, step ?? ""));

    private IActionResult Answer<T>((T? Value, string? Error) result) where T : class =>
        result.Value is { } value ? new JsonResult(value) : BadRequest(result.Error!);

    private int? UndoLine => Room.DeletedAt is null && !Room.IsCodexConductor
        ? Transcript?.Entries.LastOrDefault(e => e.Speaker == ChatSpeaker.User)?.Line : null;

    private UndoneJson? UndoneLine
    {
        get
        {
            if (Room.DeletedAt is not null || Room.Undone is not [.., var last] all) return null;
            var text = all.Count == 1 ? "답 하나를 되돌렸어요" : $"답 {all.Count}개를 되돌렸어요";
            if (last is { Restored: { } restored, Skipped: { } skipped })
                text += (all.Count == 1 ? " · " : " · 마지막 답의 ") + (restored, skipped) switch
                {
                    (0, 0) => "돌릴 파일은 없었어요",
                    (_, 0) => $"파일 {restored}개를 돌렸어요",
                    (0, _) => $"파일 {skipped}개는 건너뛰었어요",
                    _ => $"파일 {restored}개를 돌렸고 {skipped}개는 건너뛰었어요",
                };
            return new(last.Id, text);
        }
    }
}
