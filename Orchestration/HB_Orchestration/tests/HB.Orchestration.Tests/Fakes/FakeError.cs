using HB.Orchestration.Agents;
using HB.Orchestration.Agents.Providers;

namespace HB.Orchestration.Tests.Fakes;

/// <summary>CLI 제공사가 던지는 실패. 재시도 여부는 제공사 문구 분류와 같은 뜻으로 정한다 (429 · 5xx만 다시 보냄).</summary>
public static class FakeError
{
    public static ClaudeCliException Status(int status, TimeSpan? retryAfter = null) =>
        new($"HTTP {status}", status switch { 429 => ErrorKind.RateLimit, >= 500 => ErrorKind.Server, _ => ErrorKind.Client }, status is 429 or >= 500, status)
        {
            RetryAfter = retryAfter,
        };

    public static ClaudeCliException Quota() => new("구독 한도 소진. usage limit reached", ErrorKind.Quota, false);
}
