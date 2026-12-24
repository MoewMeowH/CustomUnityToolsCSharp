using HB.Orchestration.Shared;

namespace HB.Chat;

/// <summary>승인 · 질문 카드 · 도구 판정으로 가는 길, 미리 허용된 명령 규칙, 작업 모드 환경.</summary>
public sealed partial class RoomHub
{
    /// <summary>웹 페이지 가져오기의 이름 풀기 검사 (시험이 바꾼다 — 기본은 실제 DNS).</summary>
    public Func<Uri, CancellationToken, Task<string?>> WebFetchResolveCheck { get; init; } = WebFetchSites.WhyNotResolved;

    private ToolGate GateOf(GateRun run, Live live) => new(run, new GateHost(this, live, run));

    /// <inheritdoc cref="ToolGate.DecideAsync"/>
    private Task<string> DecideToolAsync(Room room, Live live, int generation, ToolPermission ask, CancellationToken aborted, string? workspace = null) =>
        GateOf(new GateRun(room, generation, workspace), live).DecideAsync(ask, aborted);

    /// <inheritdoc cref="ToolGate.DecideRoomServer"/>
    private string DecideRoomServer(Room room, Live live, int generation, ToolPermission ask, string server, string? unity) =>
        GateOf(new GateRun(room, generation, Unity: unity), live).DecideRoomServer(ask, server);

    /// <inheritdoc cref="ToolGate.RoomServers"/>
    private IReadOnlyList<string> RoomServers(Room room) => ToolGate.RoomServers(options.Value, room);

    private sealed class GateHost(RoomHub hub, Live live, GateRun run) : IGateHost
    {
        public ChatOptions Options => hub.options.Value;
        public RoomStore Store => hub.store;
        public Terminals? Terminals => hub._terminals;
        public AgentBrowser? Browser => hub._browser;
        public ApprovalLog? Log => hub.Log;
        public RoomCards Cards => live.Cards;
        public Func<Uri, CancellationToken, Task<string?>> WebFetchResolveCheck => hub.WebFetchResolveCheck;
        public void Denied(string tool, string summary, string why, string line) => hub.HostDenied(run.Room, live, run.Generation, tool, summary, why, line);
        public void Notice(string text) => hub.Notice(live, text);
        public void Touch() => hub.Touch(live.Id);

        public void ApprovePlan()
        {
            lock (live.Gate)
            {
                live.PlanApprovedGeneration = run.Generation;
                // 쉬는 실행도 이제 계획 모드가 아니다 — "계획 먼저"를 다시 켜면 새로 띄운다
                if (live.Session is { } resting) resting.Plan = false;
            }
        }

        public bool PlanApproved { get { lock (live.Gate) return live.PlanApprovedGeneration == run.Generation; } }
        public ModePick? Pick { get { lock (live.Gate) return live.Generation == run.Generation && !live.PickUsed ? live.CurrentPick : null; } }
        public void UsePick() { lock (live.Gate) live.PickUsed = true; }
        public void ApproveRoomOpen(RoomOpenSpec pick) => hub.ApproveRoomOpen(live.Id, pick);
    }

    /// <summary>턴 시작에 hb-orchestration env에 넣을 작업 환경. 작업 모드를 쓸 수 없는 방이면 null.</summary>
    private Dictionary<string, string>? WorkEnv(Room room, string workspace) => ToolGate.WorkRoom(options.Value, room)
        ? new Dictionary<string, string>
        {
            [ChatContract.WorkRoot] = Path.GetFullPath(workspace), [ChatContract.WorkRoomId] = room.Id, [ChatContract.WorkApprovals] = ToolGate.WorkApprovalsDir(options.Value),
        }
        : null;

    /// <summary>그 방의 쓰이지 않은 승인 파일을 지운다 (턴 시작 · 끝 — 다음 턴으로 넘어가지 않게, env 값이 든 파일이 남지 않게).</summary>
    private void DeleteWorkApproval(string roomId)
    {
        if (RoomStore.IsRoomId(roomId)) McpConfigFile.DeleteWorkApproval(McpConfigFile.WorkApprovalPath(ToolGate.WorkApprovalsDir(options.Value), roomId));
    }

    /// <summary>
    /// 카드 없이 거절: 승인 기록에도 남기고(방 기록 줄 — 기록 화면 제자리 · 새로고침 뒤에도) 진행 칸에 "거절됨" 줄을 알린다.
    /// Logged면 화면이 턴 끝에 그 줄을 지운다. 기록이 먼저 — 턴 끝에 다시 받을 때 이미 있게.
    /// </summary>
    private void HostDenied(Room room, Live live, int generation, string tool, string summary, string why, string line)
    {
        Log?.Write(room.Id, new ApprovalRequest(tool, summary, null), $"거절 ({why})");
        lock (live.Gate)
        {
            if (live.Generation == generation) Broadcast(live, new LiveEvent("denied") { Text = line, Logged = true });
        }
    }

    /// <summary>테스트용: 그 방의 지금 실행에 승인 카드를 하나 더 띄운다 (실행 중이 아니면 null).</summary>
    internal Task<ApprovalAnswer?> RequestApprovalAsync(string roomId, ApprovalRequest request, CancellationToken aborted)
    {
        if (!_rooms.TryGetValue(roomId, out var live)) return Task.FromResult<ApprovalAnswer?>(null);
        int generation;
        lock (live.Gate) generation = live.Generation;
        return RequestApprovalAsync(roomId, live, generation, request, aborted);
    }

    private Task<ApprovalAnswer?> RequestApprovalAsync(string roomId, Live live, int generation, ApprovalRequest request, CancellationToken aborted) =>
        live.Cards.RequestApprovalAsync(generation, request, aborted);

    /// <inheritdoc cref="RoomCards.Decide"/>
    public string? Decide(string roomId, string approvalId, ApprovalChoice choice, string? reason, IReadOnlyDictionary<string, ModeRowPick>? picks = null,
        RoomOpenSpec? roomPick = null, ModeCall? call = null) =>
        _rooms.TryGetValue(roomId, out var live) ? live.Cards.Decide(approvalId, choice, reason, picks, roomPick, call) : "없는 방입니다.";

    /// <inheritdoc cref="RoomCards.Answer"/>
    public string? Answer(string roomId, string questionId, IReadOnlyDictionary<string, string>? answers) =>
        _rooms.TryGetValue(roomId, out var live) ? live.Cards.Answer(questionId, answers) : "없는 방입니다.";

    /// <summary>CLI가 이유 없이 거절했을 때 보이는 문구 (이유가 비어 오는 일이 있다 — 사용자 보고 2026-10-30).</summary>
    public const string CliDeniedReason = "CLI 규칙으로 거절";

    /// <summary>
    /// CLI가 앱에 묻지 않고 거절한 호출 (system/permission_denied — 호스트 거절에는 이 줄이 없어 겹치지 않는다).
    /// 승인 기록에도 남겨 턴 끝에 사라지지 않고 제자리 방 기록 줄(주황)로 보인다.
    /// </summary>
    private void CliDenied(Room room, Live live, int generation, DeniedEvent d, IReadOnlyDictionary<string, string?> targets)
    {
        var tool = d.Tool is { Length: > 0 } name ? name : "도구";
        var why = string.IsNullOrWhiteSpace(d.Reason) ? CliDeniedReason : d.Reason.Trim();
        var target = d.ToolUseId is { } id && targets.GetValueOrDefault(id) is { Length: > 0 } detail ? detail : "";
        HostDenied(room, live, generation, tool, target, why, target.Length > 0 ? $"{tool} {target}: {why}" : $"{tool}: {why}");
    }

    /// <summary>앱 단계 도구 호출의 승인 기록 라벨. 채팅 줄에는 보이지 않는다 — 도구 칩이 이미 있다.</summary>
    public const string AppCallLabel = "앱 단계 호출";

    /// <summary>"이 턴 동안 묻지 않기"를 끈다 (화면의 끄기 · 명령 아래로 내릴 때).</summary>
    public void EndTurnTrust(string roomId)
    {
        if (!_rooms.TryGetValue(roomId, out var live)) return;
        lock (live.Gate) live.Cards.SetTrust(false);
    }

    /// <summary>지금 "이 턴 동안 묻지 않기"가 켜져 있는지.</summary>
    public bool TurnTrusted(string roomId)
    {
        if (!_rooms.TryGetValue(roomId, out var live)) return false;
        lock (live.Gate) return live.Cards.Trusted;
    }

    /// <summary>
    /// 작업 폴더 · 사용자 설정이 이미 미리 허용한 명령 규칙 (Bash · PowerShell). 명령 방에서는 이 규칙과 맞는 명령이 카드 없이 실행되므로
    /// 방 화면에 보인다 (/self-review ab79e61df5 C3 — 프로젝트 훅이 필요해 설정 출처를 줄이지는 않는다). 읽지 못한 파일은 건너뛴다.
    /// </summary>
    public IReadOnlyList<(string Source, string Rule)> InheritedCommandRules(Room room)
    {
        var files = new List<(string Source, string Path)>
        {
            ("사용자", System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "settings.json")),
        };
        // 워크트리 방은 CLI가 읽는 워크트리 사본 쪽 (실행 폴더)
        if (RoomPaths.WorkDir(options.Value, room) is { } ws)
        {
            files.Add(("작업 폴더", System.IO.Path.Combine(ws, ".claude", "settings.json")));
            files.Add(("작업 폴더 local", System.IO.Path.Combine(ws, ".claude", "settings.local.json")));
        }
        var rules = new List<(string, string)>();
        foreach (var (source, path) in files)
        {
            try
            {
                if (!File.Exists(path)) continue;
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
                if (!doc.RootElement.TryGetProperty("permissions", out var p) || !p.TryGetProperty("allow", out var allow) ||
                    allow.ValueKind != System.Text.Json.JsonValueKind.Array) continue;
                foreach (var a in allow.EnumerateArray())
                    if (a.GetString() is { } rule && (rule.StartsWith("Bash", StringComparison.Ordinal) || rule.StartsWith("PowerShell", StringComparison.Ordinal)))
                        rules.Add((source, rule));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException) { }
        }
        return rules;
    }
}
