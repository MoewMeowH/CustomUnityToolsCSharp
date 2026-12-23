namespace HB.Orchestration.Agents;

/// <summary>호출 실패의 종류. 호출 기록(CallRecord.ErrorKind)에는 이름 문자열로 남는다.</summary>
public enum ErrorKind
{
    /// <summary>시간 초과 (사용자 취소가 아닌 취소).</summary>
    Timeout,
    /// <summary>429 요청 과다.</summary>
    RateLimit,
    /// <summary>5xx.</summary>
    Server,
    /// <summary>그 외 4xx (400, 401, 402 결제 필요, 404 …). 다시 보내도 결과가 같다.</summary>
    Client,
    /// <summary>연결 · 파이프가 끊김.</summary>
    Network,
    /// <summary>크레딧 · 구독 한도 소진. 풀리기 전까지 다시 보내도 같으므로 재시도하지 않는다.</summary>
    Quota,
}

/// <param name="Kind">분류할 수 없는 예외면 null (재시도 안 함).</param>
/// <param name="Status">HTTP 상태 코드. 알 수 없으면 null.</param>
/// <param name="RetryAfter">제공사가 정한 대기 시간. 없으면 null.</param>
public sealed record FailureInfo(ErrorKind? Kind, bool Retryable, int? Status, TimeSpan? RetryAfter);

/// <summary>
/// 어떤 실패를 다시 보낼지 정한다.
/// 사용자 취소는 실패가 아니므로 분류하지 않는다 (<see cref="IsUserCancellation"/>로 먼저 걸러 그대로 던진다).
/// </summary>
public static class RetryClassifier
{
    /// <summary>Retry-After가 이보다 길면 기다리지 않고 실패로 돌려준다 (run_mode가 몇 분씩 멈추지 않도록).</summary>
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(30);

    /// <summary>예외가 사용자 취소(run_mode 호출 취소)인지. 이때는 재시도·기록 없이 그대로 던진다.</summary>
    public static bool IsUserCancellation(Exception ex, CancellationToken ct) =>
        ct.IsCancellationRequested && Unwrap(ex) is OperationCanceledException;

    public static FailureInfo Classify(Exception ex, CancellationToken ct)
    {
        var e = Unwrap(ex);

        switch (e)
        {
            // 호출자 토큰이 취소되지 않은 취소는 시간 초과다.
            case OperationCanceledException when !ct.IsCancellationRequested:
            case TimeoutException:
                return new FailureInfo(ErrorKind.Timeout, true, null, null);

            case IOException:
                return new FailureInfo(ErrorKind.Network, true, null, null);

            // CLI 제공사: 출력에서 이미 종류를 정했다.
            case Providers.ClaudeCliException cli:
                return new FailureInfo(cli.Kind, cli.Retryable, cli.Status, cli.RetryAfter);

            default:
                return new FailureInfo(null, false, null, null);
        }
    }

    /// <summary>
    /// 다음 시도 전 대기 시간. 제공사가 정한 값이 있으면 그것, 없으면 2초 → 5초.
    /// 그 값이 상한을 넘으면 null (기다리지 않고 실패 처리).
    /// </summary>
    public static TimeSpan? DelayBeforeNext(FailureInfo failure, int failedAttempt)
    {
        if (failure.RetryAfter is { } requested)
            return requested <= MaxRetryAfter ? (requested < TimeSpan.Zero ? TimeSpan.Zero : requested) : null;
        return failedAttempt <= 1 ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(5);
    }

    /// <summary>AggregateException(재시도 정책·Task가 감싼 것)과 TargetInvocation 등 한 겹 래퍼를 벗긴다.</summary>
    private static Exception Unwrap(Exception ex)
    {
        var e = ex;
        for (var depth = 0; depth < 5; depth++)
        {
            if (e is AggregateException { InnerExceptions.Count: > 0 } agg) e = agg.InnerExceptions[^1];
            else break;
        }
        return e;
    }
}
