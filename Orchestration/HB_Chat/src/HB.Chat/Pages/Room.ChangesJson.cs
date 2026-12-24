using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;

namespace HB.Chat.Pages;

/// <summary>변경 파일 한 줄 (JSON). Status는 화면 한 글자(A · M · D · R · C · U · ?).</summary>
public sealed record ChangeFileJson(string Path, string? OldPath, char Status, bool Staged,
    [property: JsonConverter(typeof(JsonStringEnumConverter<ChangeOrigin>))] ChangeOrigin Origin, string? OtherName, int OtherCount)
{
    public static ChangeFileJson From(ChangeRow r) => new(r.Entry.Path, r.Entry.OldPath, r.Entry.Shown, r.Entry.Staged, r.Origin, r.OtherName, r.OtherCount);
}

/// <summary>변경 목록 (JSON) — <see cref="ChangesView"/>에서 화면이 쓰는 것만. Files는 <see cref="RoomModel.MaxChanges"/>개, StagedNotMine은 <see cref="MaxStagedNotMine"/>개까지, 개수는 전부 기준.</summary>
public sealed record ChangesJson(string? Root, string? Error, IReadOnlyList<string> Working, IReadOnlyList<RoomEdit> MyEdits,
    int Mine, int Other, int Unknown, bool Truncated, int Hidden, string? FilterNote, IReadOnlyList<ChangeFileJson> Files, IReadOnlyList<ChangeFileJson> StagedNotMine,
    int StagedNotMineCount, IReadOnlyList<DiffComment> Orphans, string? AddCommand)
{
    /// <summary>경고에 이름을 보일 개수 — 지금 화면(_RoomChanges.cshtml)과 같다.</summary>
    public const int MaxStagedNotMine = 20;

    public static ChangesJson From(ChangesView v) => new(v.Root, v.Error, [.. v.Working.Select(p => p.Name)], v.MyEdits,
        v.Count(ChangeOrigin.Mine), v.Count(ChangeOrigin.Other), v.Count(ChangeOrigin.Unknown), v.Truncated, v.Hidden, v.FilterNote,
        [.. v.Shown.Select(ChangeFileJson.From)], [.. v.StagedNotMine.Take(MaxStagedNotMine).Select(ChangeFileJson.From)], v.StagedNotMine.Count, v.Orphans, v.Add?.Command);
}

/// <summary>파일 하나 diff (JSON). 보일 diff가 없으면 Token은 null · Lines는 빈 목록이고, 코멘트는 그래도 싣는다 (지울 수 있게).</summary>
public sealed record ChangeDiffJson(string Path, string? Note, string? Token, IReadOnlyList<DiffLine> Lines, IReadOnlyList<DiffComment> Comments);

/// <summary>React 화면이 읽는 변경 탭 JSON. 판정 · 경로 검사는 HTML 조각과 같은 길을 쓴다.</summary>
public sealed partial class RoomModel
{
    public async Task<IActionResult> OnGetChangesJson(string id)
    {
        Response.Headers.CacheControl = "no-store";
        return await LoadChangesAsync(id) is { } view ? new JsonResult(ChangesJson.From(view), JsonSerializerOptions.Web) : NotFound();
    }

    public async Task<IActionResult> OnGetChangeDiffJson(string id, string? path)
    {
        Response.Headers.CacheControl = "no-store";
        if (await ChangeDiffAsync(id, path) is not { } found) return NotFound();
        var (entry, text, note) = found;
        return new JsonResult(new ChangeDiffJson(entry.Path, note, text is null ? null : DiffLines.Token(text),
            text is null ? [] : DiffLines.Parse(text, entry.Untracked), [.. comments.All(id).Where(c => c.Path == entry.Path)]), JsonSerializerOptions.Web);
    }
}
