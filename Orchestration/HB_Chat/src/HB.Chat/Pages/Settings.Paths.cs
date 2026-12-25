using Microsoft.AspNetCore.Mvc;

namespace HB.Chat.Pages;

/// <summary>
/// 설정 "연결" 탭 "경로"의 한 줄. From은 auto(자동 · 기본) · screen(화면에서 고름) · file(설정 파일에 적힘 — 화면에서 못 바꿈), Setting은 그 설정 파일 키,
/// Why는 지금 쓸 수 없는 까닭.
/// </summary>
public sealed record PathJson(string Key, string? Path, string From, string? Setting, string? Why);

/// <summary>새 화면만 쓰는 처리기: 폴더 고르기 창 · 저장소 추가 · 경로.</summary>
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
            "exe" => _ => null, // 파일을 고르는 창 — 고른 파일은 저장할 때 본다
            _ when WhyNotFolder(use) is { } check => check,
            _ => null,
        };
        if (why is null) return BadRequest("알 수 없는 값입니다.");
        var (folders, error) = FolderBrowser.List(path, why, exes: use == "exe");
        return error is null ? Json(folders!) : BadRequest(error);
    }

    /// <summary>화면에서 고르는 폴더(<see cref="PathStore"/>의 이름)의 검사. 폴더가 아니거나 모르는 이름이면 null.</summary>
    private Func<string, string?>? WhyNotFolder(string? key) => key switch
    {
        PathStore.Worktrees => folder => options.Value.AppWorkspaces!.WhyUnsafe(folder)
            ?? (!ClaudeArgs.IsRuleSafePath(folder) ? "경로에 괄호 · * ? [ ] { } 글자가 있어 쓸 수 없습니다 (편집 금지 규칙을 달 수 없음)."
                : WorkspaceStore.SameOrInside(WorkspaceStore.Full(folder)!, options.Value.AgyRelayFolder) || WorkspaceStore.SameOrInside(options.Value.AgyRelayFolder, WorkspaceStore.Full(folder)!)
                    ? $"agy 중계 폴더와 겹칩니다 (agy가 워크트리를 읽거나, 안을 비울 때 지워집니다): {options.Value.AgyRelayFolder}" : null),
        PathStore.AgyRelay => agy.WhyNotRelay,
        PathStore.Publish => RepoAdder.WhyNotPublish,
        _ => null,
    };

    /// <summary>
    /// 경로 고르기 (path가 비면 자동 · 기본 자리로). 앱을 다시 켜지 않아도 다음 실행 · 다음 워크트리 · 다음 저장소 추가부터 쓴다.
    /// 실행 파일은 확인 칸을 거치고, --version에 답해야 저장한다.
    /// </summary>
    public async Task<IActionResult> OnPostSetPathAsync(string? key, string? path, bool confirm)
    {
        var o = options.Value;
        var folderCheck = WhyNotFolder(key);
        if (key is null || (folderCheck is null && !PathStore.IsExe(key))) return BadRequest("알 수 없는 값입니다.");
        if (o.PathInFile(key) is { Value: not null, Key: var setting }) return BadRequest($"설정 파일({setting})에 적혀 있어 화면에서는 바꿀 수 없습니다.");
        var chosen = string.IsNullOrWhiteSpace(path) ? null : path.Trim();
        string? error, version = null;
        if (folderCheck is null)
        {
            if (chosen is not null)
            {
                if (!confirm) return BadRequest("앱이 이 파일을 그대로 실행한다는 확인에 체크해 주세요.");
                if (PathStore.WhyNotExe(chosen, out var exe) is { } why) return BadRequest(why);
                version = await CliVersions.AskVersionAsync(exe, TimeSpan.FromSeconds(15));
                if (version is null) return BadRequest($"--version에 판 번호로 답하지 않아 저장하지 않았습니다: {exe}");
                chosen = exe;
            }
            error = cliTools.Busy ? CliTools.BusyError
                : key == PathStore.Agy ? agy.WhileIdle(() => o.AppPaths!.Set(key, chosen))
                : o.AppPaths!.Set(key, chosen);
            if (error is null)
            {
                cliTools.Forget();
                if (key == PathStore.Claude && cliVersions.Note(version ?? await CliVersions.AskVersionAsync(o.ResolveClaude(), TimeSpan.FromSeconds(15)))) hub.TouchAll();
                if (key == PathStore.Agy) await agy.VersionAsync();
            }
        }
        else
        {
            error = chosen is null ? null : folderCheck(chosen);
            // 편집 금지 · deny 규칙과 견주는 폴더라 짧은 이름 · subst를 푼 최종 이름으로 다시 보고 저장한다
            if (error is null && chosen is not null && key != PathStore.Publish) error = folderCheck(chosen = WorkspaceStore.FinalFolder(chosen)!);
            error ??= key == PathStore.AgyRelay ? agy.SetRelay(chosen, folder => o.AppPaths!.Set(key, folder))
                : o.AppPaths!.Set(key, chosen is null ? null : WorkspaceStore.Full(chosen));
        }
        return error is null ? Json(new PostedJson(null, version is null ? null : $"저장했어요 — 판 {version}", false)) : BadRequest(error);
    }

    private IReadOnlyList<PathJson> PathRows()
    {
        var o = options.Value;
        PathJson Row(string key, string? path, string? why)
        {
            var (inFile, setting) = o.PathInFile(key);
            return new(key, path, inFile is not null ? "file" : o.AppPaths!.Get(key) is not null || o.AppPaths.Problem(key) is not null ? "screen" : "auto",
                setting, why ?? o.AppPaths!.Problem(key));
        }
        PathJson Exe(string key, string? found) => o.PathSet(key) is { } set
            ? Row(key, set, System.IO.File.Exists(set) ? null : "없는 파일입니다.")
            : Row(key, System.IO.File.Exists(found) ? found : null, null);
        PathJson View(string key, string? path, string setting, string? inFile) => new(key, path, string.IsNullOrWhiteSpace(inFile) ? "auto" : "file", setting, null);
        var publish = repos.PublishDir();
        return
        [
            Exe(PathStore.Claude, o.ResolveClaude()), Exe(PathStore.Codex, o.ResolveCodex()), Exe(PathStore.Unity, o.ResolveUnityCli()), Exe(PathStore.Agy, o.ResolveAgy()),
            Row(PathStore.Worktrees, o.WorktreeFolder, Directory.Exists(o.WorktreeFolder) ? WhyNotFolder(PathStore.Worktrees)!(o.WorktreeFolder) : null),
            Row(PathStore.AgyRelay, o.AgyRelayFolder, AgyRelayProblem),
            Row(PathStore.Publish, publish, RepoAdder.WhyNotPublish(publish)),
            View("data", o.DataFolder, "Chat:DataDir", o.DataDir),
            View("claudeProjects", o.ProjectsRoot, "Chat:ClaudeProjectsDir", o.ClaudeProjectsDir),
            View("codexHome", o.CodexHomeDir(), "Chat:CodexHome", o.CodexHome),
            View("callLog", o.CallLogFile, "Chat:CallLogPath", o.CallLogPath),
            View("stickers", packs.For(null).Options.Dir, "Dashboard:Stickers:Dir", packs.For(null).Options.Dir),
        ];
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
