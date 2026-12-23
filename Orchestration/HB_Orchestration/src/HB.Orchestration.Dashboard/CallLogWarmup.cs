namespace HB.Orchestration.Dashboard;

/// <summary>
/// 호출 기록이 바뀌면 화면이 묻기 전에 읽어 둔다 — 바뀐 파일을 처음 여는 데 0.5초 넘게 걸려, 호출이 끝난 직후의 화면이 그만큼 멈춘다.
/// 실패해도 화면은 그때 읽으므로 로그만 남긴다.
/// </summary>
public sealed class CallLogWarmup(CallLogCache log, ILogger<CallLogWarmup> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        var failed = false; // 계속 실패하는 동안 2초마다 같은 경고를 남기지 않게
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    if (log.IsStale) _ = log.All;
                    failed = false;
                }
                catch (Exception ex)
                {
                    if (!failed) logger.LogWarning(ex, "호출 기록 미리 읽기 실패 — 화면을 열 때 읽는다");
                    failed = true;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
