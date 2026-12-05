using System.Text.Json;
using HB.Orchestration.Shared;

namespace HB.Orchestration.Agents.Work;

/// <summary>HB_Chat 방이 hb-orchestration에 넘기는 작업 환경 (방 단계가 명령 이상 · 기본 서버 켬일 때만 있다).</summary>
public sealed record WorkHost(string Root, string RoomId, string Approvals)
{
    public const string RootVariable = "HB_WORK_ROOT", RoomVariable = "HB_WORK_ROOM_ID", ApprovalsVariable = "HB_WORK_APPROVALS";

    /// <summary>환경 변수 셋 중 하나라도 없으면 null.</summary>
    public static WorkHost? Read(Func<string, string?>? get = null)
    {
        get ??= Environment.GetEnvironmentVariable;
        return get(RootVariable) is { Length: > 0 } root && get(RoomVariable) is { Length: > 0 } room && get(ApprovalsVariable) is { Length: > 0 } approvals
            ? new WorkHost(root, room, approvals) : null;
    }
}

/// <summary>
/// HB_Chat 승인 파일 <c>&lt;HB_WORK_APPROVALS&gt;\&lt;roomId&gt;.json</c> 읽기 · 검증 · 소비. 읽자마자 지운다 (한 번만 쓰인다).
/// 승인 파일은 카드를 건너뛰는 실수 · 경로를 막는 장치다 — 명령 이상 방의 지휘자는 셸로 같은 파일을 쓸 수 있어 보안 경계는 아니다.
/// </summary>
public static class WorkApproval
{
    /// <summary>카드 허가 뒤 이 시간 안에 써야 한다.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(2);

    private const string Mismatch = "승인 카드를 거친 요청과 다릅니다";

    public static string PathFor(string approvalsDir, string roomId) => Path.Combine(approvalsDir, roomId + ".json");

    /// <summary>run 승인: 방 · 모드 · 서버 집합(대소문자 무시) · workdir(빈 값 · "." · null 같음) · 2분 안.</summary>
    public static (WorkApprovalFile? Approval, string? Error) ConsumeRun(string approvalsDir, string roomId, string mode,
        IReadOnlyList<string> mcpServers, string? workdir, DateTimeOffset now)
    {
        var (approval, error) = Consume(approvalsDir, roomId, WorkApprovalFile.RunKind, now);
        if (error is not null) return (null, error);
        if (!string.Equals(approval!.Mode, mode, StringComparison.OrdinalIgnoreCase)) return (null, $"{Mismatch} (모드).");
        var approved = new HashSet<string>(approval.McpServers ?? [], StringComparer.OrdinalIgnoreCase);
        if (!approved.SetEquals(mcpServers)) return (null, $"{Mismatch} (붙일 서버).");
        if (!string.Equals(WorkPaths.NormalizeWorkdir(approval.Workdir), WorkPaths.NormalizeWorkdir(workdir), StringComparison.OrdinalIgnoreCase))
            return (null, $"{Mismatch} (workdir).");
        if (approval.Servers is null) return (null, "승인 파일에 서버 정의가 없습니다.");
        return (approval, null);
    }

    /// <summary>revert 승인: 방 · runId · 2분 안.</summary>
    public static (WorkApprovalFile? Approval, string? Error) ConsumeRevert(string approvalsDir, string roomId, string runId, DateTimeOffset now)
    {
        var (approval, error) = Consume(approvalsDir, roomId, WorkApprovalFile.RevertKind, now);
        if (error is not null) return (null, error);
        return approval!.RunId == runId ? (approval, null) : (null, $"{Mismatch} (runId).");
    }

    private static (WorkApprovalFile? Approval, string? Error) Consume(string approvalsDir, string roomId, string kind, DateTimeOffset now)
    {
        var path = PathFor(approvalsDir, roomId);
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return (null, "승인 파일이 없습니다 — HB_Chat 승인 카드를 거쳐야 합니다.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, $"승인 파일을 읽지 못했습니다 ({ex.Message}).");
        }
        finally
        {
            try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        WorkApprovalFile? approval;
        try { approval = JsonSerializer.Deserialize<WorkApprovalFile>(bytes, WorkApprovalFile.Json); }
        catch (JsonException) { return (null, "승인 파일 형식이 잘못됐습니다."); }
        if (approval is null || approval.Kind != kind) return (null, $"{Mismatch} (종류).");
        if (approval.RoomId != roomId) return (null, $"{Mismatch} (방).");
        var age = now - approval.ApprovedAtUtc;
        if (age > MaxAge || age < -TimeSpan.FromSeconds(30)) return (null, $"승인이 {MaxAge.TotalMinutes:0}분 안에 쓰이지 않았습니다 — 다시 요청하세요.");
        return (approval, null);
    }
}
