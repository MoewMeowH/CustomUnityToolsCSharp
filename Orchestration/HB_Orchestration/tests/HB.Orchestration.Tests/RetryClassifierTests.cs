using HB.Orchestration.Agents;
using HB.Orchestration.Tests.Fakes;

namespace HB.Orchestration.Tests;

/// <summary>시간 초과 · 연결 끊김은 다시 보내고, 제공사가 정한 분류는 그대로 따르며, 사용자 취소는 실패로 보지 않는다.</summary>
public class RetryClassifierTests
{
    [Fact]
    public void Timeout_IsRetried()
    {
        var f = RetryClassifier.Classify(new TaskCanceledException("timeout"), CancellationToken.None);
        Assert.Equal(ErrorKind.Timeout, f.Kind);
        Assert.True(f.Retryable);
    }

    [Fact]
    public void Timeout_WrappedInAggregate_IsRetried()
    {
        var f = RetryClassifier.Classify(new AggregateException(new TaskCanceledException()), CancellationToken.None);
        Assert.Equal(ErrorKind.Timeout, f.Kind);
        Assert.True(f.Retryable);
    }

    [Fact]
    public void ProviderError_KeepsItsOwnClassification()
    {
        var f = RetryClassifier.Classify(FakeError.Status(429, TimeSpan.FromSeconds(3)), CancellationToken.None);
        Assert.Equal(new FailureInfo(ErrorKind.RateLimit, true, 429, TimeSpan.FromSeconds(3)), f);

        var quota = RetryClassifier.Classify(FakeError.Quota(), CancellationToken.None);
        Assert.Equal(new FailureInfo(ErrorKind.Quota, false, null, null), quota);
    }

    [Fact]
    public void UserCancellation_IsDetected()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.True(RetryClassifier.IsUserCancellation(new OperationCanceledException(cts.Token), cts.Token));
        Assert.True(RetryClassifier.IsUserCancellation(new AggregateException(new TaskCanceledException()), cts.Token));
        Assert.False(RetryClassifier.IsUserCancellation(new TaskCanceledException(), CancellationToken.None));
    }

    [Fact]
    public void BrokenPipe_IsNetwork() =>
        Assert.Equal(ErrorKind.Network, RetryClassifier.Classify(new IOException("reset"), CancellationToken.None).Kind);

    [Fact]
    public void UnknownException_IsNotRetried()
    {
        var f = RetryClassifier.Classify(new InvalidOperationException(), CancellationToken.None);
        Assert.Null(f.Kind);
        Assert.False(f.Retryable);
    }

    [Fact]
    public void RetryAfter_IsFollowed_AndCapped()
    {
        static TimeSpan? Wait(double seconds) => RetryClassifier.DelayBeforeNext(new FailureInfo(ErrorKind.Server, true, null, TimeSpan.FromSeconds(seconds)), 1);

        Assert.Equal(TimeSpan.FromSeconds(3), Wait(3));
        Assert.Equal(TimeSpan.Zero, Wait(-5));
        Assert.Null(Wait(120)); // 상한(30초)을 넘으면 기다리지 않는다
    }

    [Fact]
    public void DefaultDelay_Is2Then5()
    {
        var f = RetryClassifier.Classify(FakeError.Status(500), CancellationToken.None);
        Assert.Equal(TimeSpan.FromSeconds(2), RetryClassifier.DelayBeforeNext(f, 1));
        Assert.Equal(TimeSpan.FromSeconds(5), RetryClassifier.DelayBeforeNext(f, 2));
    }
}
