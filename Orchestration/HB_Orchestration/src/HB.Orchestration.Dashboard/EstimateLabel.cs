using HB.Orchestration.Shared;

namespace HB.Orchestration.Dashboard;

/// <summary>끊긴 호출(<see cref="UsageEstimator"/>)의 토큰 수 앞에 붙는 ≈의 뜻.</summary>
public static class EstimateLabel
{
    /// <summary>합계에 추정이 섞였으면 그 설명, 아니면 null.</summary>
    public static string? OfSum(IEnumerable<CallRecord> calls)
    {
        var estimates = calls.Select(c => c.Estimate).OfType<UsageEstimate>().ToList();
        if (estimates.Count == 0) return null;
        var unknown = estimates.Count(e => e.OutputUnknown);
        return $"끊긴 호출 {estimates.Count}건은 추정" + (unknown > 0 ? $" (출력 미상 {unknown}건은 0으로 셈)" : "");
    }

    /// <summary>호출 한 건의 추정 근거 설명. 추정이 아니면 null.</summary>
    public static string? Of(CallRecord r)
    {
        if (r.Estimate is not { } e) return null;
        var label = e switch
        {
            { Basis: EstimateBasis.Sibling } => r.ErrorKind is "Timeout" or "Network"
                ? "추정: 같은 단계 성공 시도의 입력 · 출력 (서버가 끝까지 생성해 청구했다고 봄)"
                : "추정: 같은 단계 성공 시도의 입력 (연결을 닫아 생성은 멈췄다고 봄, 출력 0)",
            { OutputUnknown: true } => $"추정: 보낸 바이트 × {UsageEstimator.TokensPerByte} 입력만 — 출력 미상 (실제 청구는 더 클 수 있음)",
            _ => $"추정: 보낸 바이트 × {UsageEstimator.TokensPerByte} 입력만 (연결을 닫아 생성은 멈췄다고 봄)",
        };
        // 바이트 어림은 프롬프트 · 지침만 센다: followUp의 앞 대화와 이미지는 빠진다.
        if (e.Basis == EstimateBasis.Bytes && (r.FollowUpOf is not null || r.Images is { Count: > 0 }))
            label += " · 하한 (앞 대화 · 이미지 입력 빠짐)";
        // 응답 없이 끊긴 오류에는 요청을 보내기 전 실패(연결 거부 · DNS)도 섞이는데 기록으로는 구분할 수 없다.
        if (r.ErrorKind is "Timeout" or "Network")
            label += " · 요청 전 실패(연결 거부 등)였다면 청구되지 않았을 수 있음";
        return label;
    }
}
