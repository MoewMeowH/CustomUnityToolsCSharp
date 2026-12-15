namespace HB.Chat;

/// <summary>
/// 워크트리 정리 백그라운드: 켤 때 끝나지 않은 만들기를 되돌리고, 정리 대기를 하나씩 처리한 뒤 다음 깨움(<see cref="WorktreeService.Signal"/>)을 기다린다.
/// 서버 시작 · 휴지통 요청은 이것을 기다리지 않는다.
/// </summary>
public sealed class WorktreeCleanupWorker(WorktreeService worktrees, ILogger<WorktreeCleanupWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await Task.Yield();
        try { await worktrees.RecoverCreatesAsync(stop); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { log.LogWarning("끝나지 않은 워크트리 만들기를 되돌리지 못했습니다: {Error}", ex.Message); }
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var (done, errors) = await worktrees.ProcessDeletesAsync(stop);
                if (done > 0) log.LogInformation("워크트리 정리 대기 {Count}개를 처리했습니다.", done);
                foreach (var error in errors) log.LogWarning("워크트리를 정리하지 못했습니다 (대기에 남김): {Error}", error);
                await worktrees.WaitSignalAsync(stop);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                // 상태 파일을 못 쓰는 등 — 대기는 남아 다음 깨움 · 켤 때 다시
                log.LogWarning("워크트리를 정리하지 못했습니다: {Error}", ex.Message);
                try { await worktrees.WaitSignalAsync(stop); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}
