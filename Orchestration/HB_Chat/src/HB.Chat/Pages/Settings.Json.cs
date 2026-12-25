using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace HB.Chat.Pages;

/// <summary>프로필 한 줄 — Name · Color는 저장한 값(없으면 null = 기본값), Letter는 그림이 없을 때 글자.</summary>
public sealed record ProfileRowJson(string Key, string Label, string DefaultName, string? Name, string? Color, string? ImageUrl, string Letter);

public sealed record SnippetJson(string Name, string Text);

/// <summary>설정 "일반" 탭.</summary>
public sealed record GeneralJson(string Theme, IReadOnlyList<OptionJson> Themes, bool NotifyBody, string? ProfilesError, IReadOnlyList<ProfileRowJson> Profiles,
    int MaxProfileName, int MaxImageKb, IReadOnlyList<SnippetJson> Snippets, int MaxSnippetName, int MaxSnippetText, int MaxSnippets);

/// <param name="Mcp">그 폴더 .mcp.json의 서버 항목 (<see cref="RepoAdder.McpState"/>).</param>
public sealed record WorkspaceRowJson(string Name, string Path, bool FromConfig, bool Exists, string? Unusable, string Mcp, string? McpCommand, bool HasHooks, int Rooms);

/// <summary>앱 단계 폴더 밖 쓰기.</summary>
public sealed record AppWritesJson(bool Ask, string? LoadError, IReadOnlyList<string> Warnings, IReadOnlyList<string> Folders);

public sealed record UnityRowJson(string Name, string Path, bool FromConfig, bool Exists, string? Unusable, int Rooms, bool Measure);

/// <summary>방 이름 바꾸기 줄 — Title은 저장한 이름(없으면 null), Shown은 화면에 보이는 이름.</summary>
public sealed record RoomTitleJson(string Id, string? Title, string Shown, string Workspace, string Level);

/// <summary>설정 "작업" 탭.</summary>
public sealed record WorkJson(string McpServer, string? WorkspacesError, IReadOnlyList<string> WorkspaceWarnings, IReadOnlyList<WorkspaceRowJson> Workspaces,
    AppWritesJson? AppWrites, string ChromeBrowser, string? UnityCli, string? UnityError, IReadOnlyList<string> UnityWarnings, IReadOnlyList<UnityRowJson> Unity,
    IReadOnlyList<RoomTitleJson> Rooms);

/// <summary>CLI 도구 한 줄. Command는 설치할 때 확인 창에 보일 명령(+ 안내), WhyNot은 올릴 수 없는 까닭.</summary>
public sealed record CliToolJson(string Name, string Label, string? Exe, string? Installed, string? Latest, bool CanaryAgain, bool Install, string? InstallText, string? WhyNot);

public sealed record CliUpdateJson(string Label, DateTimeOffset At, bool Install, string? Before, string? After, bool Ok, string Output);

public sealed record CliStepJson(string Name, string State, string? Detail);

public sealed record CliTestJson(DateTimeOffset At, string? Version, bool Passed, string? Error, IReadOnlyList<CliStepJson> Steps);

/// <summary>claude CLI 판과 카드 자가 시험.</summary>
public sealed record CliJson(string? Seen, string? Checked, DateTimeOffset? CheckedAt, bool NeedsCheck, bool Running, CliTestJson? LastTest);

/// <summary>agy 절. Settings로 끝나는 것은 파일 경로.</summary>
public sealed record AgyJson(bool Enabled, bool TelemetryOff, string? LoadError, string? Exe, string? Version, bool Verified, string? VerifiedVersion, DateTimeOffset? VerifiedAt,
    string CurrentFolder, string? RelayProblem, string RunModeFolder, bool Busy, int ArchiveCount, string RelaySettings, IReadOnlyList<string> Problems, string? RelayText,
    string GlobalSettings, IReadOnlyList<string> Warnings, string SuggestedText, bool OpenSuggestion, string? LastCanary);

public sealed record CodexFolderJson(string Name, bool On);

/// <summary>앱에서 더한 MCP 서버 한 줄 — env · headers는 이름만 (Command는 AppMcpStore.Describe).</summary>
public sealed record AppMcpJson(string Name, string Transport, string Command, int Rooms, IReadOnlyList<string> Secrets, bool AlwaysOn);

public sealed record McpImportJson(string Scope, string Name, string Command, bool Added);

/// <summary>설정 "연결" 탭.</summary>
public sealed record ConnectJson(IReadOnlyList<CliToolJson> Tools, bool ToolsBusy, DateTimeOffset? ToolsCheckedAt, CliUpdateJson? LastUpdate,
    IReadOnlyList<PathJson> Paths, string? PathsError, CliJson Cli, AgyJson Agy,
    string? CodexError, string? CodexExe, IReadOnlyList<string> CodexModels, IReadOnlyList<CodexFolderJson> CodexFolders,
    string? McpError, IReadOnlyList<string> McpWarnings, IReadOnlyList<AppMcpJson> Mcp, IReadOnlyList<McpImportJson> Imports);

/// <summary>상태 하나의 표정 — Tag는 저장한 스티커(없으면 null).</summary>
public sealed record FaceRowJson(string Name, string Label, string? Tag, string DefaultTag, string? Url);

/// <summary>설정 "꾸미기" 탭. Packs가 비면 팩 폴더가 없다.</summary>
public sealed record DecorJson(string Pack, IReadOnlyList<OptionJson> Packs, IReadOnlyList<FaceRowJson> Faces, IReadOnlyList<string> Tags);

/// <summary>설정 "데이터" 탭 — 지금 백업하면 담길 것.</summary>
public sealed record DataJson(int Files, int Sessions, long Bytes, int RunningRooms);

/// <summary>React 설정 화면의 JSON — 탭마다 따로 받는다. 계산과 바꾸기는 Settings.cshtml.cs (바꾸기의 답은 <see cref="JsonPosts"/>).</summary>
public sealed partial class SettingsModel
{
    private JsonResult Json(object value)
    {
        Response.Headers.CacheControl = "no-store";
        return new JsonResult(value, JsonSerializerOptions.Web);
    }

    public override void OnPageHandlerExecuted(PageHandlerExecutedContext context) => JsonPosts.Answer(context, () => Error, code =>
    {
        Done = code;
        return (DoneText ?? AgyMessage, code switch
        {
            "cli" => Cli.LastTest is { Passed: false },
            "cli-updated" => CliTools.LastUpdate is { Ok: false },
            _ => AgyFailed,
        });
    });

    public IActionResult OnGetGeneralJson()
    {
        FillProfiles();
        var saved = profiles.Store;
        return Json(new GeneralJson(saved.Theme(), [.. ProfileStore.Themes.Select(t => new OptionJson(t, ThemeName(t)))], saved.NotifyBody(), saved.LoadError,
            [.. ProfileRows.Select(r =>
            {
                var p = saved.Get(r.Key);
                return new ProfileRowJson(r.Key, r.Label, r.DefaultName, p.Name, p.Color, profiles.ImageUrl(r.Key), profiles.Letter(r.Key, p.Name ?? r.DefaultName));
            })],
            ProfileStore.MaxNameChars, ProfileStore.MaxImageBytes / 1024,
            [.. SnippetList.Select(s => new SnippetJson(s.Name, s.Text))], Snippets.MaxName, Snippets.MaxText, Snippets.MaxCount));
    }

    public IActionResult OnGetWorkJson()
    {
        FillWork();
        return Json(new WorkJson(McpServer, WorkspaceLoadError, WorkspaceWarnings,
            [.. Workspaces.Select(w => new WorkspaceRowJson(w.Entry.Name, w.Entry.Path, w.Entry.FromConfig, w.Exists, w.Unusable, RepoAdder.McpState(w.Entry.Path, McpServer), w.McpCommand, w.HasHooks, w.Rooms))],
            AppWrites is { } writes ? new(writes.Ask, writes.LoadError, writes.LoadWarnings, writes.SavedFolders()) : null, profiles.Store.ChromeBrowser() ?? "",
            UnityCli, UnityLoadError, UnityWarnings,
            [.. UnityRows.Select(u => new UnityRowJson(u.Entry.Name, u.Entry.Path, u.Entry.FromConfig, u.Exists, u.Unusable, u.Rooms, u.Measure))],
            [.. Rooms.Select(r => new RoomTitleJson(r.Room.Id, r.Room.Title, r.Title, r.Room.Workspace, RoomRules.LevelName(r.Room.Level)))]));
    }

    public IActionResult OnGetConnectJson()
    {
        FillMcp();
        return Json(new ConnectJson([.. CliTools.Tools.Select(t => ToolRow(t.Name, t.Label))], cliTools.Busy, cliTools.LastCheck?.At,
            cliTools.LastUpdate is { } u ? new(CliToolLabel(u.Tool), u.At, u.Install, u.Before, u.After, u.Ok, u.Output) : null,
            PathRows(), options.Value.AppPaths!.LoadError, CliRow(), AgyRow(),
            codexSettings.LoadError, CodexExe, [.. CodexModelList.Select(m => m.Name)],
            [.. AllWorkspaceList.Select(w => new CodexFolderJson(w.Name, CodexWorkspaces.Contains(w.Name, StringComparer.OrdinalIgnoreCase)))],
            McpLoadError, McpWarnings, [.. McpRows.Select(m => new AppMcpJson(m.Name, m.Transport, m.Command, m.Rooms, m.Secrets, m.AlwaysOn))],
            [.. McpImports.Select(i => new McpImportJson(i.Scope, i.Name, AppMcpStore.Describe(i.Entry),
                McpRows.Any(m => string.Equals(m.Name, i.Name, StringComparison.OrdinalIgnoreCase))))]));
    }

    private CliToolJson ToolRow(string name, string label)
    {
        var paths = cliTools.CurrentPaths;
        var versions = cliTools.LastCheck?.Tools.GetValueOrDefault(name);
        var (command, whyNot) = CliTools.UpdateCommand(name, paths);
        var install = CliTools.Installs(name, paths);
        return new(name, label, paths.Exe(name), versions?.Installed, versions?.Latest,
            name == CliTools.Agy && versions?.Installed is { } agyInstalled && !AgyRelay.Verified(AgyState, agyInstalled), install,
            install && command is not null ? command.Display + (CliTools.InstallNote(name) is { } note ? "\n\n" + note : "") : null, whyNot);
    }

    private CliJson CliRow()
    {
        var cli = Cli;
        return new(cli.Seen, cli.Checked, cli.CheckedAt, cli.NeedsCheck, CliTestRunning,
            cli.LastTest is { } t ? new(t.At, t.Version, t.Passed, t.Error, [.. t.Steps.Select(s => new CliStepJson(s.Name, s.State, s.Detail))]) : null);
    }

    private AgyJson AgyRow()
    {
        var state = AgyState;
        var check = AgyChecked;
        var version = agy.LastVersion;
        return new(state.Enabled, state.TelemetryOffAt is not null, AgyLoadError, options.Value.ResolveAgy(), version, AgyRelay.Verified(state, version),
            state.VerifiedVersion, state.VerifiedAt, agy.CurrentFolder, AgyRelayProblem, agy.RunModeFolder, agy.Busy, agy.ArchiveCount, agy.RelaySettingsPath,
            check.Problems, check.RelayJson, agy.SettingsPath, check.Warnings, check.SuggestedJson, check.OpenSuggestion, state.LastCanary);
    }

    public IActionResult OnGetDecorJson()
    {
        var saved = profiles.Store;
        var pack = saved.StickerPack();
        var list = packs.List();
        var total = packs.Total();
        List<OptionJson> options = list.Count == 0 && pack is null ? []
            : [new("", packs.DefaultName()), .. list.Select(p => new OptionJson(p.Id, $"{p.Name} (그림 {p.Files}/{total})"))];
        if (pack is not null && list.All(p => p.Id != pack)) options.Add(new(pack, $"{pack} (폴더 없음 — 기본으로 보임)"));
        return Json(new DecorJson(pack ?? "", options,
            [.. Enum.GetValues<Face>().Select(f => new FaceRowJson(f.ToString(), FaceCatalog.Label(f), saved.FaceTag(f), FaceCatalog.DefaultTag(f), faces.Url(f, GlobalStickers)))],
            faces.KnownTags));
    }

    public IActionResult OnGetDataJson()
    {
        var plan = BackupPlan;
        return Json(new DataJson(plan.Files.Count, plan.Sessions, plan.Bytes, RunningRooms));
    }
}
