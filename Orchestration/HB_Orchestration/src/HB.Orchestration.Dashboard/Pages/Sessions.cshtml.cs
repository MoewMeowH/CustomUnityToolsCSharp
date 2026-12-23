using System.Diagnostics;
using HB.Orchestration.Shared;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace HB.Orchestration.Dashboard.Pages;

/// <summary>세션 목록 (폴더로 거르고 쪽을 나눈다)과 지금 떠 있는 MCP 서버.</summary>
public sealed class SessionsModel(IOptions<DashboardOptions> options, ModesConfigService modes, ChatRoomService rooms, ChatAppRooms appRooms) : PageModel
{
    public sealed record ModeUsage(string Mode, int Used);

    public sealed record ServerView(SessionState State, bool OldBuild, List<ModeUsage> Usage);

    /// <summary>이 폴더에서 연 세션만 (전체 경로). 비우면 모두.</summary>
    [BindProperty(SupportsGet = true)] public string? Folder { get; set; }

    /// <summary>쪽 (1부터).</summary>
    [BindProperty(SupportsGet = true)] public int P { get; set; } = 1;

    public ChatRoomService.SessionPage List { get; private set; } = null!;
    public List<ServerView> Servers { get; private set; } = [];

    /// <summary>그 세션이 채팅 앱(HB_Chat)의 방이면 그 방.</summary>
    public ChatAppRoom? AppRoom(ChatRoomService.SessionRow r) => appRooms.For(r.Session.FileSessionId);

    /// <summary>거르기를 유지한 채 쪽만 바꾼 주소.</summary>
    public string PageUrl(int page) =>
        string.IsNullOrEmpty(Folder) ? $"?P={page}" : $"?Folder={Uri.EscapeDataString(Folder)}&P={page}";

    public void OnGet()
    {
        List = rooms.List(Folder, P);
        ReadServers();
    }

    private void ReadServers()
    {
        var folder = SessionFiles.FolderFor(options.Value.ResolvedLogPath);
        var current = modes.CurrentServerBuild;

        foreach (var state in SessionFiles.ReadAll(folder).OrderByDescending(s => s.StartedAt))
        {
            // 강제 종료된 서버가 남긴 파일은 정리한다.
            if (!IsAlive(state))
            {
                SessionFiles.Delete(folder, state.Pid);
                continue;
            }

            // 이름을 바꾸기 전 서버(재연결 전)가 남긴 예전 모드 이름도 새 이름으로 묶는다.
            var usage = state.Runs
                .GroupBy(kv => ModeNames.Normalize(kv.Key)!, StringComparer.OrdinalIgnoreCase)
                .Select(g => new ModeUsage(g.Key, g.Sum(kv => kv.Value)))
                .Where(u => u.Used > 0)
                .OrderBy(u => u.Mode, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var oldBuild = current is { } newest && state.ServerBuild is { } build
                           && (newest - build).Duration() > TimeSpan.FromSeconds(2);

            Servers.Add(new ServerView(state, oldBuild, usage));
        }
    }

    /// <summary>PID가 살아 있고, 같은 PID를 다른 프로세스가 재사용한 경우가 아닌지 확인.</summary>
    private static bool IsAlive(SessionState state)
    {
        try
        {
            using var process = Process.GetProcessById(state.Pid);
            if (process.HasExited) return false;
            return (process.StartTime - state.StartedAt.LocalDateTime).Duration() < TimeSpan.FromMinutes(1);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
