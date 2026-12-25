using System.Text.Json;
using HB.Orchestration.Shared;
using Microsoft.AspNetCore.Mvc;

namespace HB.Chat.Pages;

/// <summary>고르는 칸의 한 줄. Disabled는 지금 값이지만 다시 고를 수 없는 것 (허용 목록에서 빠진 모델).</summary>
public sealed record OptionJson(string Value, string Label, bool Disabled = false);

/// <summary>권한 단계 한 줄 — Description은 고르기 전에 보이는 설명.</summary>
public sealed record LevelJson(string Value, string Label, string Description);

/// <summary>곁칸 "방 정보" (JSON). Model · Effort는 빈 값이 기본. Packs가 비면 스티커 팩 줄을 숨긴다. CanLead는 하위 방을 둘 수 있는 방인지.</summary>
public sealed record RoomInfoJson(string? Title, string FirstWords, bool Codex, bool RunsCommands,
    string Model, IReadOnlyList<OptionJson> Models, string Effort, IReadOnlyList<OptionJson> Efforts, string Level, IReadOnlyList<LevelJson> Levels,
    string Workspace, string? Folder, string? Branch, string? BranchFrom,
    string? Session, long? ContextTokens, long? ContextWindow, double? CostUsd, long InputTokens, long OutputTokens,
    DateTimeOffset CreatedAt, DateTimeOffset? LastRunAt, string Pack, IReadOnlyList<OptionJson> Packs,
    bool AllowsAgents, IReadOnlyList<string>? Agents, string? Dashboard, string? Memo, DateTimeOffset? MemoAt, IReadOnlyList<OptionJson> Shells, bool CanLead);

/// <summary>곁칸 "첨부" 한 줄.</summary>
public sealed record AttachmentJson(string Name, long Bytes, DateTimeOffset At, bool Image);

/// <summary>곁칸 "첨부" (JSON): 최근 것부터 Max개까지, 더 있으면 More.</summary>
public sealed record AttachmentsJson(IReadOnlyList<AttachmentJson> Files, bool More, int Max);

/// <summary>연결의 도구 하나 (설명은 앞 160자).</summary>
public sealed record ToolJson(string Name, string? Description);

/// <summary>"확인" 결과.</summary>
public sealed record ProbeJson(bool Ok, bool NeedsLogin, string? Error, int Tools, long Millis, DateTimeOffset At);

/// <summary>연결 한 줄 (JSON) — <see cref="RoomModel.Connection"/>에서 화면이 쓰는 것만. ToolCount는 전부, Tools는 앞 300개.</summary>
public sealed record ConnectionJson(string Name, string Kind, string Transport, string? Command, bool On, bool Applies, string? Note, string? Init,
    ProbeJson? Probe, bool Probing, bool Shadowed, bool AlwaysOn, bool NeedsLogin, int ToolCount, IReadOnlyList<ToolJson> Tools)
{
    public const int MaxTools = 300;

    public static ConnectionJson From(RoomModel.Connection c) => new(c.Name, c.Kind, c.Transport, c.Command, c.On, c.Applies, c.Note, c.Init,
        c.Probe is { } p ? new(p.Ok, p.NeedsLogin, p.Error, p.Tools.Count, p.Millis, p.At) : null, c.Probing, c.Shadowed, c.AlwaysOn, c.NeedsLogin,
        c.ShownTools.Count, [.. c.ShownTools.Take(MaxTools).Select(t => new ToolJson(t.Name, t.Description is { Length: > 160 } d ? d[..160] + "…" : t.Description))]);
}

/// <summary>곁칸 "연결" (JSON). Unity는 연결한 프로젝트 이름(빈 값 = 없음), UnityProjects가 비면 고를 것이 없다.</summary>
public sealed record ConnectionsJson(IReadOnlyList<ConnectionJson> Connections, DateTimeOffset? StatusAt, bool Codex, bool RunsCommands,
    string Unity, IReadOnlyList<OptionJson> UnityProjects);

/// <summary>문서 하나로 가는 링크 — Path는 작업 폴더 기준.</summary>
public sealed record DocLinkJson(string Path, string Title);

/// <summary>문서 목록 한 줄: 계획서(없으면 로그) · 짝 로그. Note는 이 방에서 다룬 방식 · 시각 또는 날짜.</summary>
public sealed record DocRowJson(DocLinkJson Doc, bool IsLog, DocLinkJson? Log, string Note, string? Status);

/// <summary>docs 폴더 하나.</summary>
public sealed record DocGroupJson(string Name, string Folder, DocLinkJson? Index, string? IndexAt, IReadOnlyList<DocRowJson> Rows, IReadOnlyList<DocRowJson> LooseLogs);

/// <summary>곁칸 "문서" (JSON). Room이 null이면 이 방 목록을 보이지 않는다 (아직 세션 기록 없음).</summary>
public sealed record DocsJson(bool HasWorkspace, bool RoomFailed, IReadOnlyList<DocGroupJson>? Room, IReadOnlyList<DocGroupJson> Recent);

/// <summary>React 화면의 곁칸 JSON — 탭마다 따로 받는다. 계산은 HTML 조각(_RoomSide · _RoomDocs)과 같은 속성을 쓴다.</summary>
public sealed partial class RoomModel
{
    private IActionResult Json(object value)
    {
        Response.Headers.CacheControl = "no-store";
        return new JsonResult(value, JsonSerializerOptions.Web);
    }

    public IActionResult OnGetInfoJson(string id)
    {
        if (!Load(id)) return NotFound();
        var room = Room;
        var (models, efforts) = RunOptions();
        var memo = Memo;
        return Json(new RoomInfoJson(room.Title, RoomList.TitleOf(room with { Title = null }, Transcript), room.IsCodexConductor, ClaudeArgs.RunsCommands(room.Level),
            room.Model, models, room.Effort ?? "", efforts,
            room.Level.ToString(), [.. Enum.GetValues<PermissionLevel>().Select(l => new LevelJson(l.ToString(), RoomRules.LevelName(l), RoomRules.Describe(l, options.Value.AskAppWrites)))],
            room.Workspace, WorkspacePath, room.Worktree?.Branch, room.Worktree is { } wt ? $"{wt.RepoRoot} · {wt.BaseCommit[..Math.Min(8, wt.BaseCommit.Length)]}" : null,
            room.IsCodexConductor ? room.CodexThread : room.SessionId, room.ContextTokens, room.ContextWindow, (double?)room.TotalCostUsd,
            room.CodexInputTokens, room.CodexOutputTokens, room.CreatedAt, room.LastRunAt, room.StickerPack ?? "", PackOptions(),
            !room.IsCodexConductor && ClaudeArgs.AllowsAgents(room.Level), Agents, DashboardLink, memo?.Text, memo?.At,
            [.. Terminals.Shells.Select(s => new OptionJson(s.Key, s.Value))], RoomHub.WhyNotLead(room) is null));
    }

    /// <summary>모델 · 추론 강도 목록. 목록에 없는 지금 값도 넣는다 — 바꾼 적 없는데 다른 값으로 보이지 않게.</summary>
    private (IReadOnlyList<OptionJson> Models, IReadOnlyList<OptionJson> Efforts) RunOptions()
    {
        if (!Room.IsCodexConductor)
        {
            var claude = Models.Select(m => new OptionJson(m, m)).ToList();
            if (Room.Engine == RoomEngines.Codex) claude.Add(new(Room.Model, ModelLabel, true));
            else if (!Models.Contains(Room.Model)) claude.Add(new(Room.Model, $"{Room.Model} (허용 목록에 없음)", true));
            return (claude, [new("", RoomEffort.Name(null)), .. RoomEffort.Levels.Select(e => new OptionJson(e, RoomEffort.Name(e)))]);
        }
        var list = CodexModelList;
        var levels = list.FirstOrDefault(m => m.Slug == Room.Model) is { Efforts.Count: > 0 } known ? known.Efforts : CodexModels.Efforts;
        List<OptionJson> models = [new("", "Codex 기본 모델"), .. list.Select(m => new OptionJson(m.Slug, m.Name))];
        if (models.All(m => m.Value != Room.Model)) models.Add(new(Room.Model, $"{Room.Model} (목록에 없음)"));
        List<OptionJson> efforts = [new("", "Codex 기본 강도"), .. levels.Select(e => new OptionJson(e, e))];
        if (Room.Effort is { } now && !levels.Contains(now)) efforts.Add(new(now, $"{now} (이 모델 목록에 없음)"));
        return (models, efforts);
    }

    private IReadOnlyList<OptionJson> PackOptions()
    {
        var list = packs.List();
        if (list.Count == 0 && Room.StickerPack is null) return [];
        var global = packs.Effective((string?)null);
        var name = global is null ? packs.DefaultName() : list.FirstOrDefault(p => p.Id == global)?.Name ?? global;
        List<OptionJson> rows = [new("", $"전체 설정 따름 ({name})"), .. list.Select(p => new OptionJson(p.Id, p.Name))];
        if (Room.StickerPack is { } gone && list.All(p => p.Id != gone)) rows.Add(new(gone, $"{gone} (폴더 없음 — 전체 설정 '{name}'(으)로 보임)"));
        return rows;
    }

    public IActionResult OnGetSideRunsJson(string id) => Load(id) ? Json(SideRuns) : NotFound();

    public IActionResult OnGetAttachmentsJson(string id)
    {
        if (!RoomStore.IsRoomId(id) || store.Get(id) is not { } room) return NotFound();
        Room = room;
        var files = AttachmentFiles;
        return Json(new AttachmentsJson([.. files.Take(Attachments.MaxListed).Select(f => new AttachmentJson(f.Name, f.Bytes, f.At, Attachments.IsImage(f.Name)))],
            files.Count > Attachments.MaxListed, Attachments.MaxListed));
    }

    public IActionResult OnGetConnectionsJson(string id)
    {
        if (!RoomStore.IsRoomId(id) || store.Get(id) is not { } room) return NotFound();
        Room = room;
        var runs = ClaudeArgs.RunsCommands(room.Level);
        var unity = UnityProjects.Select(u => new OptionJson(u.Name, u.Name + (IsMeasureUnity(u.Name) ? " (실측 전용)" : ""), !runs)).ToList();
        // 저장된 이름은 대소문자가 다를 수 있다 — 목록의 이름으로 맞춰야 화면이 고른 줄을 찾는다
        var picked = unity.FirstOrDefault(u => string.Equals(u.Value, room.UnityProject, StringComparison.OrdinalIgnoreCase))?.Value ?? room.UnityProject ?? "";
        if (picked.Length > 0 && unity.All(u => u.Value != picked)) unity.Add(new(picked, $"{picked} (설정에 없음)"));
        return Json(new ConnectionsJson([.. Connections.Select(ConnectionJson.From)], room.McpStatusAt, room.IsCodexConductor, runs, picked, unity));
    }

    public IActionResult OnGetDocsJson(string id)
    {
        if (!LoadDocs(id)) return NotFound();
        static DocLinkJson Link(ProjectDocs.Doc d) => new(d.Rel, d.Title);
        static string Day(ProjectDocs.Doc d) => d.Date ?? d.Modified.ToString("yyyy-MM-dd");
        static string Touched(FileMentionKind kind) => kind switch { FileMentionKind.Edit => "고침", FileMentionKind.Read => "읽음", _ => "다룸" };
        return Json(new DocsJson(WorkspacePath is not null, RoomDocsState == "error",
            RoomDocsState != "ok" ? null : [.. RoomDocs.Select(p => new DocGroupJson(p.Name, p.DocsRel, null, null,
                [.. p.Rows.Select(r => new DocRowJson(Link((r.Plan ?? r.Log)!), r.Plan is null, r.Plan is not null && r.Log is { } log ? Link(log) : null,
                    Touched(r.Kind) + (r.At is { } at ? " · " + at.ToLocalTime().ToString("MM-dd HH:mm") : ""), r.Status))], []))],
            [.. DocProjects.Select(p => new DocGroupJson(p.Name, p.DocsRel, p.Index is { } index ? Link(index) : null, p.Index?.Modified.ToString("MM-dd HH:mm"),
                [.. p.Plans.Select(r => new DocRowJson(Link(r.Plan), false, r.Log is { } log ? Link(log) : null, Day(r.Plan), r.Status))],
                [.. p.LooseLogs.Select(l => new DocRowJson(Link(l), true, null, Day(l), null))]))]));
    }
}
