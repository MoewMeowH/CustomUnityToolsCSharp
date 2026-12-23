using HB.Orchestration.Shared;

namespace HB.Orchestration.Agents;

/// <summary>모드 실행이 답을 다 받지 못한 까닭.</summary>
public enum ModeFailure
{
    None,
    /// <summary>실행 전에 거절 (설정 · 입력 오류). 외부 호출 없음.</summary>
    Refused,
    /// <summary>크레딧 · 한도 소진. 최근 소진 기록 때문에 부르지 않은 것도 포함.</summary>
    Quota,
    /// <summary>골든: 지침이 실행 전 확인과 달라 부르지 않음.</summary>
    GuidelinesChanged,
    /// <summary>어느 단계가 그 밖의 이유로 실패.</summary>
    StepFailed,
}

/// <summary>모드 실행 한 번의 결과. Text는 지휘자에게 보일 글이고, 성공 · 실패는 글이 아니라 Failure로 가린다.</summary>
/// <param name="RunId">호출을 시작했으면 실행 번호, 시작 전에 끝났으면 null.</param>
public sealed record ModeRunResult(string Text, ModeFailure Failure, string? RunId)
{
    public static ModeRunResult Refused(string text) => new(text, ModeFailure.Refused, null);

    /// <summary>단계 결과로 실패 종류를 정한다 (한도 소진이 하나라도 있으면 Quota).</summary>
    public static ModeFailure FailureOf(IEnumerable<StepResult> results)
    {
        var failed = results.Where(r => !r.Success).ToList();
        return failed.Count == 0 ? ModeFailure.None : failed.Any(r => r.IsQuota) ? ModeFailure.Quota : ModeFailure.StepFailed;
    }
}
