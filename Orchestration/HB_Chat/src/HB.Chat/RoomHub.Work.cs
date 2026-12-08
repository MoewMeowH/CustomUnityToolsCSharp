using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using HB.Orchestration.Shared;

namespace HB.Chat;

/// <summary>
/// 작업 모드 (work_main — 외부 에이전트가 방의 실제 작업 폴더에 쓴다): 방 환경 변수 · 승인 카드 · 승인 파일.
/// 승인 파일은 카드를 건너뛰는 실수 · 경로를 막는 장치다 — 명령 이상 방의 지휘자는 셸로 같은 파일을 쓸 수 있어 보안 경계는 아니다.
/// </summary>
public sealed partial class RoomHub
{
    /// <summary>hb-orchestration에 넘기는 작업 환경 (방 단계가 명령 이상 · 기본 서버 켬일 때만). 서버 WorkHost와 같은 이름.</summary>
    public const string WorkRootVariable = "HB_WORK_ROOT", WorkRoomVariable = "HB_WORK_ROOM_ID", WorkApprovalsVariable = "HB_WORK_APPROVALS",
        WorkVariablePrefix = "HB_WORK_";

    /// <summary>작업 카드 · 되돌리기 카드의 도구 이름 (방 기록 줄: "승인 허용 — 작업 모드: …").</summary>
    public const string WorkCardTool = "작업 모드", WorkRevertCardTool = "작업 되돌리기";

    /// <summary>작업 카드에 보일 input 앞부분 (글자).</summary>
    private const int WorkInputHeadChars = 2000;

    private string WorkApprovalsDir => Path.Combine(options.Value.DataFolder, "work-approvals");

    /// <summary>이 방 실행에 붙는 서버 (방에서 켠 것 + 모든 방 기본 켬 앱 서버 — <see cref="AppMcpStore.RoomServers"/>).</summary>
    private IReadOnlyList<string> RoomServers(Room room) =>
        AppMcpStore.RoomServers(room, options.Value.AppMcp, options.Value.WorkspacePath(room.Workspace) is { } ws ? McpConfigFile.ServerNames(ws) : [],
            GroupChat.IsPlaygroundMember(store, room));

    /// <summary>작업 모드를 쓸 수 있는 방: 명령 이상 · 기본 서버 켬.</summary>
    private bool WorkRoom(Room? room) => room is not null && ClaudeArgs.RunsCommands(room.Level) && !room.McpOff.Contains(options.Value.McpServer);

    /// <summary>턴 시작에 hb-orchestration env에 넣을 작업 환경. 작업 모드를 쓸 수 없는 방이면 null.</summary>
    private Dictionary<string, string>? WorkEnv(Room room, string workspace) => WorkRoom(room)
        ? new Dictionary<string, string>
        {
            [WorkRootVariable] = Path.GetFullPath(workspace), [WorkRoomVariable] = room.Id, [WorkApprovalsVariable] = WorkApprovalsDir,
        }
        : null;

    /// <summary>그 방의 쓰이지 않은 승인 파일을 지운다 (턴 시작 · 끝 — 다음 턴으로 넘어가지 않게, env 값이 든 파일이 남지 않게).</summary>
    private void DeleteWorkApproval(string roomId)
    {
        if (RoomStore.IsRoomId(roomId)) McpConfigFile.DeleteWorkApproval(McpConfigFile.WorkApprovalPath(WorkApprovalsDir, roomId));
    }

    /// <summary>run_mode 입력의 mode. 없으면 null.</summary>
    private static string? ModeNameOf(string inputJson) => TerminalMcp.ParseString(inputJson, "mode");

    /// <summary>workdir 비교용 정규형 (서버 WorkPaths.NormalizeWorkdir와 같은 규칙): null · "" · "." · "./"는 "", 구분자 '/', 끝 구분자 없음.</summary>
    internal static string NormalizeWorkdir(string? relative)
    {
        var s = (relative ?? "").Trim().Replace('\\', '/');
        while (s.StartsWith("./", StringComparison.Ordinal)) s = s[2..];
        s = s.TrimEnd('/');
        return s == "." ? "" : s;
    }

    /// <summary>
    /// 작업 모드 run_mode: 조건 검사(방 · followUp · 쓰이지 않은 승인 · 서버 이름 · workdir · 서버 정의) → 작업 카드(늘) →
    /// 허가 뒤 방을 다시 보고(단계 · 서버 · 정의 해시) → 승인 파일을 쓰고 입력 그대로 허용 (교체 · 강도 없음).
    /// </summary>
    private async Task<string> DecideWorkModeAsync(Room room, Live live, int generation, ToolPermission ask, CancellationToken aborted, string workspace, ModeInfo mode)
    {
        string Refuse(string why)
        {
            HostDenied(room, live, generation, WorkCardTool, mode.Name, why, $"작업 모드 {mode.Name}: {why} — 거절");
            return PermissionDecision.Deny($"{why} — 작업 모드를 부르지 않습니다.");
        }

        if (store.Get(room.Id) is not { } before || !WorkRoom(before))
            return Refuse("작업 모드는 명령 이상 · 기본 서버를 켠 방에서만 됩니다");
        JsonObject input;
        try
        {
            if (JsonNode.Parse(ask.InputJson) is not JsonObject o) return Refuse("run_mode 입력을 읽지 못했습니다");
            input = o;
        }
        catch (System.Text.Json.JsonException) { return Refuse("run_mode 입력을 읽지 못했습니다"); }
        if (input["followUp"] is not null) return Refuse("work_main에는 followUp을 쓸 수 없습니다 (더 시킬 일은 새 work_main으로)");
        if (input["agents"] is JsonArray { Count: > 0 } || input["reasoning"] is JsonArray { Count: > 0 })
            return Refuse("work_main은 에이전트 · 추론 강도를 바꾸지 않습니다 (agents · reasoning 없이 다시)");
        var approvalPath = McpConfigFile.WorkApprovalPath(WorkApprovalsDir, room.Id);
        if (File.Exists(approvalPath)) return Refuse("앞 작업 승인이 아직 쓰이지 않았습니다 — 한 번에 하나씩");

        // work 인자 (없으면 빈 서버 목록 · 방 루트)
        var names = new List<string>();
        string? workdir = null;
        if (input["work"] is { } workNode)
        {
            if (workNode is not JsonObject work) return Refuse("work는 { mcpServers, workdir } 객체여야 합니다");
            if (work["mcpServers"] is { } serversNode)
            {
                if (serversNode is not JsonArray array) return Refuse("work.mcpServers는 서버 이름 배열이어야 합니다");
                foreach (var item in array)
                {
                    if (item is not JsonValue v || !v.TryGetValue<string>(out var name)) return Refuse("work.mcpServers는 서버 이름 배열이어야 합니다");
                    name = name.Trim();
                    if (name.Length == 0) continue;
                    if (!WorkServerRules.IsValidName(name)) return Refuse($"서버 이름 '{name}' 형식이 올바르지 않습니다");
                    if (WorkServerRules.IsExcluded(name) || string.Equals(name, options.Value.McpServer, StringComparison.OrdinalIgnoreCase))
                        return Refuse($"'{name}'는 작업 모드에 붙이지 않는 서버입니다");
                    if (!RoomServers(before).Contains(name)) return Refuse($"'{name}'는 이 방에서 켠 서버가 아닙니다");
                    if (!names.Contains(name, StringComparer.OrdinalIgnoreCase)) names.Add(name);
                }
            }
            if (work["workdir"] is { } dirNode)
            {
                if (dirNode is not JsonValue dv || !dv.TryGetValue<string>(out var dir)) return Refuse("work.workdir는 문자열이어야 합니다");
                workdir = dir;
            }
        }
        if ((workdir ?? "").Trim() is ['/' or '\\', ..]) return Refuse($"workdir '{workdir}'는 방 작업 폴더 기준 상대 경로여야 합니다");
        var rel = NormalizeWorkdir(workdir);
        if (rel.Length > 0)
        {
            if (Path.IsPathRooted(rel) || rel.Contains(':')) return Refuse($"workdir '{workdir}'는 방 작업 폴더 기준 상대 경로여야 합니다");
            if (rel.Split('/').Any(p => p == "..")) return Refuse($"workdir '{workdir}'에 '..'을 쓸 수 없습니다");
            if (!Directory.Exists(Path.Combine(workspace, rel))) return Refuse($"workdir '{workdir}' 폴더가 없습니다");
        }

        // 서버 정의 검사는 카드 전에 (hb-orchestration과 같은 규칙) — 걸리면 카드 없이 거절
        var (picked, defineError) = ResolveWorkServers(workspace, names);
        if (defineError is not null) return Refuse(defineError);
        var planHash = WorkPlanHash(picked!, rel, before.Level);

        var agents = string.Join(", ", mode.Steps.Select(s => s.Agent).Distinct(StringComparer.OrdinalIgnoreCase));
        var text = TerminalMcp.ParseString(ask.InputJson, "input") ?? "";
        static int Count(JsonNode? node) => node is JsonArray a ? a.Count : 0;
        var summary = new StringBuilder()
            .Append(mode.Name).Append('\n')
            .Append("작업 폴더: ").Append(rel.Length == 0 ? workspace : Path.Combine(workspace, rel.Replace('/', Path.DirectorySeparatorChar))).Append('\n')
            .Append("붙일 MCP 서버: ").Append(names.Count == 0 ? "없음" : string.Join(", ", names.Select(n => $"{n} ({ServerCommand(picked!, n)})"))).Append('\n')
            .Append("에이전트: ").Append(agents).Append(" (작업 모드는 교체하지 않음)").Append('\n')
            .Append($"함께 보내는 자료: context {Count(input["context"])} · files {Count(input["files"])} · images {Count(input["images"])}").Append('\n')
            .Append(TerminalMcp.ParseString(ask.InputJson, "reason") is { Length: > 0 } reason ? $"이유: {reason}\n" : "")
            .Append('\n').Append(text.Length > WorkInputHeadChars ? text[..WorkInputHeadChars] + $"… ({text.Length:N0}자 중 앞 {WorkInputHeadChars:N0}자)" : text)
            .ToString();
        var card = new ApprovalRequest(WorkCardTool, summary,
            "외부 에이전트(Codex)가 이 방의 실제 작업 폴더에 씁니다. 셸 허용 (Codex 샌드박스: 쓰기는 작업 폴더 안만 · 네트워크 막힘, 단 %TEMP% 쓰기는 허용 — 스냅샷 · 되돌리기 밖. " +
            "스냅샷 · diff는 방 루트 전체). MCP 서버는 샌드박스 밖, 서버 도구는 묻지 않고 허용. git 밖 폴더면 diff · 되돌리기 없음. 실행 중 그 폴더를 고치지 마세요.");
        var answer = await RequestApprovalAsync(room.Id, live, generation, card, aborted);
        if (answer is not { Allow: true }) return (answer ?? new ApprovalAnswer(false, "실행이 이미 끝나 거절했습니다.")).ToDecisionJson(ask.InputJson);

        // 허가 뒤 다시: 방 · 단계 · 기본 서버 · 작업 폴더 · 서버 켬 · 다시 푼 정의가 카드 때와 같아야 한다
        const string Changed = "승인 대기 중 방 설정이 바뀌어 거절 — 다시 요청하세요";
        if (store.Get(room.Id) is not { } now || !WorkRoom(now) || now.Workspace != before.Workspace || now.Level != before.Level
            || names.Except(RoomServers(now)).Any())
            return Refuse(Changed);
        var (again, againError) = ResolveWorkServers(workspace, names);
        if (againError is not null || WorkPlanHash(again!, rel, now.Level) != planHash) return Refuse(Changed);
        if (File.Exists(approvalPath)) return Refuse("앞 작업 승인이 아직 쓰이지 않았습니다 — 한 번에 하나씩");
        try
        {
            McpConfigFile.WriteWorkApproval(approvalPath,
                new WorkApprovalFile(WorkApprovalFile.RunKind, room.Id, mode.Name, names, rel, null, again, DateTimeOffset.UtcNow));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Refuse($"승인 파일을 쓰지 못했습니다 ({ex.Message})");
        }
        return PermissionDecision.Allow(ask.InputJson);
    }

    /// <summary>work_revert: 조건 검사 → 되돌리기 카드(늘) → 허가 뒤 방을 다시 보고 → 승인 파일 → 허용.</summary>
    private async Task<string> DecideWorkRevertAsync(Room room, Live live, int generation, ToolPermission ask, CancellationToken aborted)
    {
        var runId = TerminalMcp.ParseString(ask.InputJson, "runId") ?? "";
        string Refuse(string why)
        {
            HostDenied(room, live, generation, WorkRevertCardTool, runId, why, $"작업 되돌리기 {runId}: {why} — 거절");
            return PermissionDecision.Deny($"{why} — 되돌리지 않습니다.");
        }

        if (store.Get(room.Id) is not { } before || !WorkRoom(before)) return Refuse("작업 되돌리기는 명령 이상 · 기본 서버를 켠 방에서만 됩니다");
        if (!IsWorkRunId(runId)) return Refuse("runId는 work_main 결과 첫 줄의 10자 16진수입니다");
        var approvalPath = McpConfigFile.WorkApprovalPath(WorkApprovalsDir, room.Id);
        if (File.Exists(approvalPath)) return Refuse("앞 작업 승인이 아직 쓰이지 않았습니다 — 한 번에 하나씩");
        var card = new ApprovalRequest(WorkRevertCardTool, $"runId {runId}",
            "그 work_main 실행이 바꾼 파일을 실행 전으로 되돌립니다. 그 뒤 고친 파일 · 확인할 수 없는 파일은 덮거나 지우지 않고 건너뜁니다. 사용자 인덱스(staged)는 그대로.");
        var answer = await RequestApprovalAsync(room.Id, live, generation, card, aborted);
        if (answer is not { Allow: true }) return (answer ?? new ApprovalAnswer(false, "실행이 이미 끝나 거절했습니다.")).ToDecisionJson(ask.InputJson);
        if (store.Get(room.Id) is not { } now || !WorkRoom(now) || now.Workspace != before.Workspace)
            return Refuse("승인 대기 중 방 설정이 바뀌어 거절 — 다시 요청하세요");
        if (File.Exists(approvalPath)) return Refuse("앞 작업 승인이 아직 쓰이지 않았습니다 — 한 번에 하나씩");
        try
        {
            McpConfigFile.WriteWorkApproval(approvalPath,
                new WorkApprovalFile(WorkApprovalFile.RevertKind, room.Id, null, null, null, runId, null, DateTimeOffset.UtcNow));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Refuse($"승인 파일을 쓰지 못했습니다 ({ex.Message})");
        }
        return PermissionDecision.Allow(ask.InputJson);
    }

    /// <summary>붙일 서버 정의 (작업 폴더 .mcp.json 먼저, 없으면 앱 서버) + 서버 정의 검사. 오류면 문구.</summary>
    private (JsonObject? Picked, string? Error) ResolveWorkServers(string workspace, IReadOnlyList<string> names)
    {
        JsonObject picked;
        IReadOnlyList<string> missing;
        try { (picked, missing) = McpConfigFile.ResolveServers(workspace, names, options.Value.AppMcp is { } app ? app.Get : null); }
        catch (InvalidOperationException ex) { return (null, ex.Message); }
        if (missing.Count > 0) return (null, $"서버 정의를 찾지 못했습니다: {string.Join(", ", missing)}");
        var (_, error) = WorkServerRules.Validate(picked);
        return error is null ? (picked, null) : (null, error);
    }

    /// <summary>work_main runId 형식 (서버 WorkReverter와 같은 규칙): 소문자 16진수 10자.</summary>
    internal static bool IsWorkRunId(string runId) => runId.Length == 10 && runId.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>카드에 보일 서버 실행 명령 (command + args, 200자까지).</summary>
    private static string ServerCommand(JsonObject picked, string name)
    {
        var server = picked[name] as JsonObject;
        var parts = new List<string> { server?["command"]?.ToString() ?? "?" };
        if (server?["args"] is JsonArray args) parts.AddRange(args.Select(a => a?.ToString() ?? ""));
        var line = string.Join(' ', parts);
        return line.Length > 200 ? line[..200] + "…" : line;
    }

    /// <summary>카드 때와 허가 뒤가 같은 실행인지: SHA-256(서버 정의 JSON + workdir + 방 단계).</summary>
    private static string WorkPlanHash(JsonObject picked, string workdir, PermissionLevel level) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{picked.ToJsonString()}\n{workdir}\n{level}")));
}
