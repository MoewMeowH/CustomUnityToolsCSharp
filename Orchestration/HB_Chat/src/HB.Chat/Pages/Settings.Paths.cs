using Microsoft.AspNetCore.Mvc;

namespace HB.Chat.Pages;

/// <summary>새 화면만 쓰는 처리기: 폴더 고르기 창.</summary>
public sealed partial class SettingsModel
{
    /// <summary>폴더 고르기 창의 한 단계. 폴더 이름이 나가므로 읽기지만 저장과 같은 토큰 · 주소 확인(POST)을 거친다.</summary>
    /// <param name="use">고른 폴더를 쓸 곳 — 고를 수 없는 까닭을 그곳의 검사로 만든다.</param>
    public IActionResult OnPostFolders(string? path, string? use)
    {
        Func<string, string?>? why = use switch
        {
            "workspace" => folder => options.Value.AppWorkspaces!.WhyUnusable(folder),
            "write" => folder => AppWrites!.WhyNotFolder(folder),
            "unity" => folder => options.Value.AppUnityProjects!.WhyUnusable(folder),
            _ => null,
        };
        if (why is null) return BadRequest("알 수 없는 값입니다.");
        var (folders, error) = FolderBrowser.List(path, why);
        return error is null ? Json(folders!) : BadRequest(error);
    }
}
