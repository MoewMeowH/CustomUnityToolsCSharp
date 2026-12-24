using HB.Orchestration.Agents.Providers;
using HB.Orchestration.Shared;

namespace HB.Orchestration.Agents;

/// <summary>CLI 제공사의 한도가 바닥난 뒤 얼마 동안 부르지 않는 규칙.</summary>
public static class CliQuota
{
    /// <summary>
    /// CLI 제공사 Quota 뒤 호출을 쉬는 시간. 계속 막으면 성공 기록이 생길 수 없어 한도가 초기화돼도 풀리지 않는다 —
    /// 이 시간이 지나면 한 번 시도한다 (한도가 아직 없으면 바로 실패하고 쓰는 것은 없다). 초기화된 뒤 풀릴 때까지의 최대 대기라 짧게 둔다
    /// (12시간 → 1시간, 2차 리뷰 9ea51e562a 뒤 결정).
    /// </summary>
    public static readonly TimeSpan Hold = TimeSpan.FromHours(1);

    /// <summary>
    /// providers 중 하나라도, hold 안에서 가장 최근의 판정 가능한 기록(성공 또는 Quota)이 Quota면 그 시각. 아니면 null.
    /// Timeout · Network 같은 실패는 한도 상태를 알려 주지 않아 건너뛴다. 기록을 못 읽으면 막지 않는다.
    /// </summary>
    public static DateTimeOffset? Recent(IEnumerable<string> providers, string logPath, TimeSpan hold, DateTimeOffset now)
    {
        var wanted = providers.ToHashSet(StringComparer.Ordinal);
        var decided = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            // ReadSince는 최신 기록이 앞에 온다.
            foreach (var r in CallLog.ReadSince(now - hold, logPath))
            {
                if (r.Provider is not { } provider || !wanted.Contains(provider) || decided.Contains(provider)) continue;
                var isQuota = r.ErrorKind == nameof(ErrorKind.Quota);
                if (!r.Success && !isQuota) continue;
                decided.Add(provider);
                if (isQuota && r.Timestamp >= now - hold) return r.Timestamp;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>쉬는 동안의 호출에 돌려줄 글.</summary>
    public static string Refusal(DateTimeOffset quotaAt) =>
        $"{AgentRunner.QuotaFailurePrefix} (최근) — {CodexCliProvider.TypeName} 구독 한도 소진 기록 {quotaAt.ToLocalTime():MM-dd HH:mm}. " +
        $"{Hold.TotalHours:0}시간 동안은 호출하지 않는다 — 다른 에이전트로 대신하라 (그 뒤 한 번 다시 시도).";
}
