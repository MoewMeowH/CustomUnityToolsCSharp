using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace HB.Chat.Pages;

/// <summary>방 목록 칸에 방 줄 말고 보일 것 (JSON). CliBanner는 claude CLI 판을 확인하라는 띠 (없으면 null).</summary>
public sealed record SideJson(int Trash, string? CliBanner);

/// <summary>한도 창 하나 — Text는 "42%" 같은 보일 글, Level은 warn · err (낮으면 null).</summary>
public sealed record LimitWindowJson(string Label, string Text, string? Level, double Percent, string Reset);

/// <summary>한도 출처 하나 (Claude · Codex · AGY). Missing은 받은 값이 없을 때의 안내, Summary는 접힌 줄에 보일 창.</summary>
public sealed record LimitSourceJson(string Name, string? Plan, bool UsingOverage, bool Stale, string? Missing, IReadOnlyList<LimitWindowJson> Summary,
    IReadOnlyList<LimitWindowJson> Windows, int? ResetCredits, DateTimeOffset? At, string? From);

public sealed record LimitAlertJson(string Id, string Title, string Text, string? Level);

/// <summary>구독 한도 (JSON).</summary>
public sealed record LimitsJson(IReadOnlyList<LimitSourceJson> Sources, IReadOnlyList<LimitAlertJson> Alerts);

/// <summary>새 방을 만들 수 있는 작업 폴더 — Codex는 Codex 방도 되는지.</summary>
public sealed record HomeWorkspaceJson(string Name, string Path, bool Codex);

/// <summary>워크트리를 남겼다 · 정리하지 못했다는 알림.</summary>
public sealed record WorktreeNoticeJson(string Id, string Path, string Text);

/// <summary>첫 화면 (JSON): 방 색인 알림과 새 방에서 고를 것.</summary>
public sealed record HomeJson(string? LoadError, bool ListLost, string? BrokenRooms, IReadOnlyList<WorktreeNoticeJson> Notices,
    IReadOnlyList<HomeWorkspaceJson> Workspaces, IReadOnlyList<LevelJson> Levels, IReadOnlyList<OptionJson> Models, string DefaultModel, IReadOnlyList<OptionJson> Efforts,
    IReadOnlyList<OptionJson> CodexModels, IReadOnlyList<OptionJson> CodexEfforts, string WorktreeFolder);

public sealed record TrashRoomJson(string Id, string Title, DateTimeOffset DeletedAt, int DaysLeft);

public sealed record TrashJson(IReadOnlyList<TrashRoomJson> Rooms);

/// <summary>하위 방으로 고를 방 하나. Why는 넣을 수 없는 까닭 (null이면 넣을 수 있다), WillAsk는 넣으면 그 방도 외부 요청 전에 묻게 바뀌는지.</summary>
public sealed record SubPickJson(string Id, string Title, string Workspace, string LevelName, string? Why, bool WillAsk);

/// <summary>React 첫 화면 · 방 목록 · 휴지통의 JSON. 계산은 옛 화면(Index · _RoomList · _Limits)과 같은 것을 쓴다.</summary>
public sealed partial class IndexModel
{
    private JsonResult Json(object value)
    {
        Response.Headers.CacheControl = "no-store";
        return new JsonResult(value, JsonSerializerOptions.Web);
    }

    public override void OnPageHandlerExecuted(PageHandlerExecutedContext context) => JsonPosts.Answer(context, () => Error, _ => (null, false));

    public IActionResult OnGetSideJson([FromServices] CliVersions cli) =>
        Json(new SideJson(store.All().Count(r => r.DeletedAt is not null), CliVersions.Banner(cli.Read())));

    public async Task<IActionResult> OnGetLimitsJson()
    {
        await WaitCodexAsync();
        var now = DateTimeOffset.Now;
        var sources = new (string Name, LimitSnapshot? Value)[] { ("Claude", limits.Claude()), ("Codex", limits.Codex(now)), ("AGY", limits.Agy()) };
        limits.CheckAlerts([.. sources.Select(s => s.Value)]);
        return Json(new LimitsJson([.. sources.Select(s => Source(s.Name, s.Value, now))],
            [.. (limits.Alerts?.Active(now) ?? []).Select(a => new LimitAlertJson(a.Id, a.Title, a.Text, LimitText.Level(a.Level)))]));
    }

    private static LimitSourceJson Source(string name, LimitSnapshot? s, DateTimeOffset now)
    {
        if (s is null || s.Windows.Count == 0) return new(name, s?.Plan, s?.UsingOverage == true, s?.IsStale(now) == true, LimitText.Missing(name), [], [], null, null, null);
        LimitWindowJson Window(LimitWindow w)
        {
            var shown = LimitText.Shown(w, now);
            return new(w.Label, LimitText.Percent(shown, w, now, name == "AGY"), LimitText.Level(shown), Math.Clamp(shown ?? 0, 0, 100), LimitText.Reset(w.ResetsAt, now));
        }
        return new(name, s.Plan, s.UsingOverage == true, s.IsStale(now), null, [.. LimitText.InSummary(name, s, now).Select(Window)], [.. s.Windows.Select(Window)],
            s.ResetCredits, s.At, s.From switch { LimitSnapshot.FromAccount => "계정 조회", LimitSnapshot.FromRollout => "세션 기록", _ => null });
    }

    public IActionResult OnGetHomeJson()
    {
        var o = options.Value;
        return Json(new HomeJson(LoadError, RoomListLost, BrokenRooms, [.. WorktreeNotices.Select(n => new WorktreeNoticeJson(n.Id, n.Path, n.Text))],
            [.. o.AllWorkspaces.Select(w => new HomeWorkspaceJson(w.Name, w.Path, codexSettings.Allowed(w.Name)))],
            [.. Enum.GetValues<PermissionLevel>().Select(l => new LevelJson(l.ToString(), RoomRules.LevelName(l), RoomRules.Describe(l, o.AskAppWrites)))],
            [.. o.ModelList.Select(m => new OptionJson(m, m))], o.DefaultModel,
            [new("", RoomEffort.Name(null)), .. RoomEffort.Levels.Select(e => new OptionJson(e, RoomEffort.Name(e)))],
            [new("", "Codex 기본 모델"), .. CodexModelList.Select(m => new OptionJson(m.Slug, m.Name))],
            [new("", "Codex 기본 강도"), .. CodexModels.Efforts.Select(e => new OptionJson(e, e))], o.WorktreeFolder));
    }

    /// <summary>
    /// 하위 방으로 고를 방들 — 넣을 수 있는 것 먼저, 최근 쓴 차례. lead가 있으면 그 총괄 방 기준(이미 딸린 방은 뺀다), 없으면 이 권한으로 새로 만들 총괄 방 기준.
    /// </summary>
    public IActionResult OnGetSubPickJson(string? lead, PermissionLevel level)
    {
        var from = lead is null ? new Room { Id = "", SessionId = "", Workspace = "", Level = level, Model = "", CreatedAt = default } : store.Get(lead);
        if (from is null) return NotFound();
        return Json(store.All().Where(r => r.DeletedAt is null && r.Id != from.Id && r.Lead != from.Id)
            .Select(r => (Room: r, Why: hub.WhyNotLink(from, r)))
            .OrderBy(x => x.Why is not null).ThenByDescending(x => x.Room.LastRunAt ?? x.Room.CreatedAt)
            .Select(x => new SubPickJson(x.Room.Id, TitleOf(x.Room), x.Room.Workspace, RoomRules.LevelName(x.Room.Level), x.Why, from.AskRunMode && !x.Room.AskRunMode)).ToList());
    }

    public IActionResult OnGetTrashJson()
    {
        var now = DateTimeOffset.Now;
        return Json(new TrashJson([.. store.All().Where(r => r.DeletedAt is not null).OrderByDescending(r => r.DeletedAt)
            .Select(r => new TrashRoomJson(r.Id, TitleOf(r), r.DeletedAt!.Value, Trash.DaysLeft(r, now)))]));
    }
}
