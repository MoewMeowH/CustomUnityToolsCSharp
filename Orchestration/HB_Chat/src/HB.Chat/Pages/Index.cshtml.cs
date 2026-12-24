using System.Text.Json;
using HB.Orchestration.Shared;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace HB.Chat.Pages;

/// <summary>검색 결과 하나 (JSON). Line · Who가 없으면 방 이름에서 찾은 것.</summary>
public sealed record SearchHitJson(string RoomId, string Title, int? Line, string? Who, DateTimeOffset? At, string Snippet);

public sealed record SearchJson(IReadOnlyList<SearchHitJson> Hits, int Max, int MaxQuery);

/// <summary>
/// 방을 고르지 않은 첫 화면: 왼쪽 방 목록 + 오른쪽 새 방 만들기.
/// ?handler=RoomList: 앱 전체 알림을 받은 화면이 목록 부분만 다시 받는다.
/// </summary>
public sealed partial class IndexModel(RoomStore store, RoomHub hub, RoomList list, ChatTranscripts transcripts, IOptions<ChatOptions> options, CodexSettings codexSettings, UsageLimits limits,
    WorktreeService worktrees, RoomRemover remover) : PageModel
{
    /// <summary>Codex 모델 목록 (이 계정 — ~/.codex/models_cache.json). 비면 "Codex 기본"만.</summary>
    public IReadOnlyList<CodexModels.Model> CodexModelList => CodexModels.Available();

    /// <summary>Codex 방을 만들 수 있는 작업 폴더 (설정 화면).</summary>
    public IReadOnlyList<string> CodexWorkspaces => codexSettings.Workspaces();

    /// <summary>휴지통 목록의 방 제목 — 화면 다른 곳과 같은 규칙 (이름 없으면 첫 말, /self-review 95e8b1c242 C6).</summary>
    public string TitleOf(Room room) => RoomList.TitleOf(room, transcripts.Read(room.SessionId));

    public SidebarView Sidebar { get; private set; } = new([], null);
    public ChatOptions Options => options.Value;
    public string? LoadError => store.LoadError;
    /// <summary>방 색인을 되살릴 때 남긴 깨진 파일 — 있는 동안 첫 화면에 알린다.</summary>
    public string? BrokenRooms => store.BrokenCopy;
    /// <summary>되살리지 못하고 빈 목록으로 시작했는지 (BrokenRooms는 그 표시 파일).</summary>
    public bool RoomListLost => store.ListLost;
    public string? Error { get; private set; }

    /// <summary>?trash=1이면 오른쪽에 휴지통.</summary>
    public bool ShowTrash { get; private set; }
    public IReadOnlyList<Room> TrashRooms { get; private set; } = [];

    /// <summary>워크트리를 남겼다 · 정리하지 못했다는 알림 (사용자가 닫을 때까지).</summary>
    public IReadOnlyList<WorktreeNotice> WorktreeNotices => worktrees.State.Notices();

    /// <summary>trash는 문자열로 받는다 — bool 바인딩은 "1"을 받지 않아 휴지통이 안 보였다 (2-2 c 실제 확인).</summary>
    public void OnGet(string? trash = null)
    {
        Sidebar = new SidebarView(list.All(), null) { TrashCount = store.All().Count(r => r.DeletedAt is not null) };
        ShowTrash = trash is "1" or "true";
        if (ShowTrash) TrashRooms = [.. store.All().Where(r => r.DeletedAt is not null).OrderByDescending(r => r.DeletedAt)];
    }

    /// <summary>계정 조회를 기다리는 상한 — 넘으면 있는 값으로 그리고, 조회는 뒤에서 마저 끝나 다음 갱신 때 보인다.</summary>
    private static readonly TimeSpan LimitsWait = TimeSpan.FromSeconds(3);

    /// <summary>사이드바 구독 한도 줄 — 목록을 다시 받을 때 화면이 같이 받는다. Codex 계정 조회가 5분 지났으면 한 번 돌리고 잠깐 기다린다.</summary>
    public async Task<IActionResult> OnGetLimits()
    {
        Response.Headers.CacheControl = "no-store";
        await WaitCodexAsync();
        return Partial("_Limits");
    }

    private async Task WaitCodexAsync()
    {
        try { await limits.RefreshCodexAsync().WaitAsync(LimitsWait, HttpContext.RequestAborted); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
    }

    public IActionResult OnGetRoomList(string? current)
    {
        Response.Headers.CacheControl = "no-store";
        return Partial("_RoomList", new SidebarView(list.All(), RoomStore.IsRoomId(current) ? current : null)
        {
            TrashCount = store.All().Count(r => r.DeletedAt is not null),
        });
    }

    /// <summary>검색: 휴지통 밖 모든 방의 제목 · 말. 결과는 왼쪽 칸에 목록 대신.</summary>
    public IActionResult OnGetSearch(string? q)
    {
        Response.Headers.CacheControl = "no-store";
        return Partial("_SearchResults", list.Search(q ?? ""));
    }

    /// <summary>검색 (React 화면, JSON). 찾는 규칙은 위와 같다.</summary>
    public IActionResult OnGetSearchJson(string? q, [FromServices] ProfileView profiles)
    {
        Response.Headers.CacheControl = "no-store";
        return new JsonResult(new SearchJson([.. list.Search(q ?? "").Select(h => new SearchHitJson(h.RoomId, h.Title, h.Line, h.Line is null ? null : h.Speaker switch
        {
            ChatSpeaker.Subagent => profiles.SubName(h.Name),
            ChatSpeaker.User => h.Name ?? profiles.UserName,
            ChatSpeaker.Conductor => profiles.ConductorName,
            _ => "안내",
        }, h.At, h.Snippet))], RoomList.SearchMax, RoomList.QueryMax), JsonSerializerOptions.Web);
    }

    /// <summary>휴지통에서 되살리기 (휴지통 화면의 단추, 양식 POST).</summary>
    public IActionResult OnPostRestore(string id)
    {
        if (!RoomStore.IsRoomId(id)) return NotFound();
        try
        {
            if (store.Update(id, r => r with { DeletedAt = null }) is null) Error = "이미 지워진 방입니다.";
            else hub.DeliverFor(id);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Error = $"되살리지 못했습니다: {ex.Message}";
        }
        if (Error is not null)
        {
            OnGet(trash: "1");
            return Page();
        }
        hub.Touch(id);
        return Redirect($"/Room/{id}");
    }

    /// <summary>워크트리 알림 닫기 (알림만 지운다 — 남은 워크트리 · 브랜치는 그대로).</summary>
    public IActionResult OnPostDismissWorktreeNotice(string id, string? trash = null)
    {
        try { worktrees.State.DismissNotice(id); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Error = $"알림을 닫지 못했습니다: {ex.Message}";
            OnGet(trash);
            return Page();
        }
        return Redirect(trash is "1" ? "/?trash=1" : "/"); // 휴지통 화면에서 닫았으면 휴지통으로
    }

    /// <summary>
    /// 휴지통 즉시 비우기 (4차 C1): 줄의 "지금 지우기"는 id 하나, "휴지통 비우기"는 화면에 보인 방 ID들(ids — /self-review bd52c6f0d1 C3).
    /// 휴지통 밖 방은 지우지 않는다(Trash.DeleteNow). 세션 기록은 남는다. 휴지통 방이 쓰던 작업 폴더를 설정에서 뺄 수 있게 된다.
    /// </summary>
    public IActionResult OnPostDeleteTrash(string? id, string[]? ids)
    {
        string[] targets = ids is { Length: > 0 } ? ids : id is null ? [] : [id];
        if (targets.Length == 0 || !targets.All(RoomStore.IsRoomId)) return NotFound();
        try
        {
            remover.DeleteNow(targets);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Error = $"휴지통에서 지우지 못했습니다: {ex.Message}";
            OnGet(trash: "1");
            return Page();
        }
        return Redirect("/?trash=1");
    }

    /// <summary>
    /// 새 방. engine: 비거나 "claude"면 Claude 방, "codex"면 혼자 쓰는 Codex 지휘자 방 — Codex를 켠 작업 폴더만, 모델 · 강도는 Codex 목록
    /// (사용자 결정 "방 만들 때 엔진 고르기" — 한 방은 끝까지 한 엔진). 그 밖의 엔진 값은 거절.
    /// </summary>
    public async Task<IActionResult> OnPostCreate(string workspace, PermissionLevel level, string model, string? title, string? effort = null, string? engine = null,
        bool worktree = false)
    {
        var o = options.Value;
        var codex = engine == RoomEngines.Codex;
        var (cleanEffort, effortError) = codex ? (string.IsNullOrWhiteSpace(effort) ? null : effort.Trim(), null) : RoomEffort.Clean(effort);
        var cleanModel = codex ? (model ?? "").Trim() : model;
        Error = engine is not (null or "" or "claude" or RoomEngines.Codex) ? "알 수 없는 엔진입니다."
            : o.WorkspacePath(workspace) is null ? "허용 목록에 없는 작업 폴더입니다."
            : codex && !codexSettings.Allowed(workspace) ? $"작업 폴더 '{workspace}'에서는 Codex를 켜지 않았습니다 — 설정 화면의 'Codex'에서 고르세요."
            : codex ? CodexModels.Check(cleanModel, cleanEffort, CodexModels.Available())
            : !o.ModelList.Contains(model, StringComparer.Ordinal) ? "허용 목록에 없는 모델입니다."
            : null;
        Error ??= !Enum.IsDefined(level) ? "알 수 없는 권한 단계입니다."
            : effortError
            ?? (title is { Length: > 200 } ? "제목이 너무 깁니다." : null);
        if (Error is null)
        {
            try
            {
                // 워크트리 방: 작업 폴더 저장소의 지금 커밋에서 새 브랜치 · 워크트리를 만들어 그 안에서 돈다
                var (room, worktreeError) = worktree
                    ? await worktrees.CreateRoomAsync(workspace, level, cleanModel, title, cleanEffort, codex)
                    : (store.Create(workspace, level, cleanModel, title, effort: cleanEffort, shape: codex ? r => r with { Engine = RoomEngines.Codex } : null), null);
                if (room is not null)
                {
                    hub.Touch(room.Id); // 다른 탭의 목록에도 보이게
                    return Redirect($"/Room/{room.Id}");
                }
                Error = worktreeError;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                Error = ex.Message;
            }
        }
        OnGet();
        return Page();
    }
}
