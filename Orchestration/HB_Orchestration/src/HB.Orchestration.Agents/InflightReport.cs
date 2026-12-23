using HB.Orchestration.Shared;

namespace HB.Orchestration.Agents;

/// <summary>
/// 배포(HB_Orchestration.bat)가 서버를 끄기 전에 부르는 확인 (MCP dll의 --inflight). 서버를 띄우지 않고 출력 후 끝낸다.
/// 종료 코드: 0 도는 것 없음 / 1 읽지 못한 표시가 있어 모름 / 2 사용법 오류 / 3 도는 실행이나 호출 있음.
/// </summary>
public static class InflightReport
{
    public const string Flag = "--inflight";

    public static int Run(string[] args, TextWriter output, TextWriter error, Func<int, DateTimeOffset, bool>? isAlive = null)
    {
        if (args.Length is not (1 or 2) || args[0] != Flag || args.Skip(1).Any(string.IsNullOrWhiteSpace))
        {
            error.WriteLine($"사용법: HB.Orchestration.Mcp.dll {Flag} [calls.jsonl 경로]");
            return 2;
        }

        var logPath = args.Length == 2 ? args[1] : CallLog.DefaultPath;
        var (runs, calls, unreadable) = InflightLog.List(logPath, isAlive);
        // 다른 로그 폴더를 쓰는 서버의 실행은 보이지 않는다 — 어디를 봤는지 알린다.
        output.WriteLine($"[확인한 폴더] {InflightLog.FolderFor(logPath)}");
        foreach (var marker in runs.OrderBy(m => m.Record.Timestamp))
            output.WriteLine($"[도는 실행] {marker.Record.Mode} · {marker.Record.Timestamp.ToLocalTime():MM-dd HH:mm:ss} 시작 · PID {marker.Pid}");
        foreach (var marker in calls.OrderBy(m => m.Record.Timestamp))
            output.WriteLine($"[도는 호출] {marker.Record.Mode ?? marker.Record.Tool} · {marker.Record.Agent} · {marker.Record.Timestamp.ToLocalTime():MM-dd HH:mm:ss} 시작 · PID {marker.Pid}");
        foreach (var path in unreadable)
            output.WriteLine($"[확인 못 함] 호출 중 표시를 읽지 못했습니다: {path}");
        return runs.Count + calls.Count > 0 ? 3 : unreadable.Count > 0 ? 1 : 0;
    }
}
