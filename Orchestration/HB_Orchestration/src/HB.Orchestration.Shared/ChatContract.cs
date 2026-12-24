namespace HB.Orchestration.Shared;

/// <summary>
/// HB_Chat 앱과 MCP 서버(hb-orchestration) 사이의 약속: 앱이 서버 환경에 넣는 변수 이름, 승인 파일 자리, 도구 이름.
/// 서로 다른 프로세스라 값이 어긋나도 빌드로 드러나지 않는다 — 두 쪽 모두 여기 이름을 쓴다.
/// </summary>
public static class ChatContract
{
    /// <summary>agy를 켜고 카나리를 통과한 방에만 넣는 값: agy --settings 파일 · 작업 폴더 · 카나리로 확인한 실행 파일 · 판.</summary>
    public const string AgyPrefix = "HB_AGY_", AgySettings = AgyPrefix + "SETTINGS", AgyWorkDir = AgyPrefix + "WORKDIR",
        AgyExe = AgyPrefix + "EXE", AgyVersion = AgyPrefix + "VERSION";

    /// <summary>작업 모드를 쓸 수 있는 방에만 넣는 값: 방 작업 폴더 · 방 id · 승인 파일 폴더.</summary>
    public const string WorkPrefix = "HB_WORK_", WorkRoot = WorkPrefix + "ROOT", WorkRoomId = WorkPrefix + "ROOM_ID",
        WorkApprovals = WorkPrefix + "APPROVALS";

    /// <summary>MCP 도구 이름.</summary>
    public const string ListModes = "list_modes", RunMode = "run_mode", SaveResult = "save_result", RecordVerdicts = "record_verdicts",
        WorkRevert = "work_revert", ServerInfo = "server_info";

    /// <summary>작업 모드 승인 파일. 앱이 카드 허가 뒤 쓰고 서버가 읽자마자 지운다.</summary>
    public static string WorkApprovalPath(string approvalsDir, string roomId) => Path.Combine(approvalsDir, roomId + ".json");
}
