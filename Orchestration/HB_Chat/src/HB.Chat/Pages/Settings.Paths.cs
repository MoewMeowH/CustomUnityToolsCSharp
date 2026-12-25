using Microsoft.AspNetCore.Mvc;

namespace HB.Chat.Pages;

/// <summary>새 화면만 쓰는 처리기: 폴더 고르기 창 · 저장소 추가.</summary>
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
            "repos" => _ => null, // 찾기 시작할 폴더 — 저장소마다 다시 본다
            "publish" => RepoAdder.WhyNotPublish,
            _ => null,
        };
        if (why is null) return BadRequest("알 수 없는 값입니다.");
        var (folders, error) = FolderBrowser.List(path, why);
        return error is null ? Json(folders!) : BadRequest(error);
    }

    /// <summary>오케스트레이션 publish 폴더 고르기 — 다음 저장소 추가부터 .mcp.json에 들어간다.</summary>
    public IActionResult OnPostSetPublish(string? path)
    {
        var error = RepoAdder.WhyNotPublish(path) ?? options.Value.AppPaths!.Set(PathStore.Publish, WorkspaceStore.Full(path!));
        return error is null ? new OkResult() : BadRequest(error);
    }

    public IActionResult OnPostFindRepos(string? path, bool below)
    {
        var (found, error) = repos.Find(path, below, HttpContext.RequestAborted);
        return error is null ? Json(found!) : BadRequest(error);
    }

    public async Task<IActionResult> OnPostPreviewRepoAsync(string? path, string? name, bool rules) =>
        Json(await repos.PreviewAsync(path, name, rules, HttpContext.RequestAborted));

    /// <param name="hooks">이미 있는 settings.json에 빠진 훅 · 허용 줄을 더할지.</param>
    /// <param name="seen">확인한 미리 보기의 표지.</param>
    public async Task<IActionResult> OnPostAddRepoAsync(string? path, string? name, bool rules, bool hooks, string? seen, bool confirm)
    {
        if (!confirm) return BadRequest("편집 · 명령 · MCP 서버 · 프로젝트 훅이 그 폴더 기준으로 돈다는 확인에 체크해 주세요.");
        var (added, error) = await repos.AddAsync(path, name, rules, hooks, seen);
        return error is null ? Json(added!) : BadRequest(error);
    }
}
