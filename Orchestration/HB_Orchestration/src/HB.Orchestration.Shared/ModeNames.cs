namespace HB.Orchestration.Shared;

/// <summary>
/// 2026-10-20 모드 이름 통일.
/// 고를 수 있는 모드는 {종류}_{등급}(lite · main · high), 단계 모드는 {종류}_{단계}.
/// 기록 파일(calls.jsonl · 세션 기록 · 골든 사례)은 다시 쓰지 않고, 읽을 때만 새 이름으로 바꿔 읽는다.
/// run_mode에 예전 이름이 오면 실행하지 않고 새 이름을 알려 준다 (<see cref="RenamedHint"/>).
/// </summary>
public static class ModeNames
{
    /// <summary>예전 이름 → 새 이름. perf_astra는 모드가 없어져 바꾸지 않는다 (기록에는 예전 이름 그대로).</summary>
    public static readonly IReadOnlyDictionary<string, string> Renamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["review"] = "review_main",
        ["panel"] = "review_high",
        ["perf_sol"] = "perf_main",
        ["perf_argon"] = "perf_high",
        ["critique"] = "design_lite",
        ["debate"] = "design_main",
        ["deliberate"] = "design_high",
        ["research"] = "research_main",
        ["parallel"] = "parallel_main",
        ["work_order"] = "work_order_main",
        ["crash"] = "crash_main",
        ["crash_review"] = "crash_check",
    };

    /// <summary>
    /// 한 모드로 합친 모드의 옛 이름 → 지금 부르는 법. modes.json에 옛 이름이 없으면 서버가 이대로 바꿔 실행한다.
    /// 기록은 옛 이름 그대로 읽는다 (<see cref="Normalize(string?)"/>에 넣지 않는다 — 옛 이름이 종류와 둘째 검토자 유무를 담고 있다).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, MergedMode> Merged = new Dictionary<string, MergedMode>(StringComparer.OrdinalIgnoreCase)
    {
        ["review_high"] = new("review_main", null, Second: true),
        ["perf_main"] = new("review_main", "perf", Second: false),
        ["perf_high"] = new("review_main", "perf", Second: true),
        ["sub_self"] = new("sub_main", null, Second: false),
        ["sub_perf"] = new("sub_main", "perf", Second: false),
        ["sub_security"] = new("sub_main", "security", Second: false),
        ["sub_direction"] = new("sub_main", "direction", Second: false),
    };

    /// <summary>예전 이름이면 새 이름, 아니면 그대로 (null은 null).</summary>
    public static string? Normalize(string? mode) =>
        mode is not null && Renamed.TryGetValue(mode, out var renamed) ? renamed : mode;

    /// <summary>기록 한 줄의 Mode · Tool을 새 이름으로. 바꿀 것이 없으면 같은 인스턴스.</summary>
    public static CallRecord Normalize(CallRecord r)
    {
        var mode = Normalize(r.Mode);
        var tool = Normalize(r.Tool)!;
        return ReferenceEquals(mode, r.Mode) && ReferenceEquals(tool, r.Tool) ? r : r with { Mode = mode, Tool = tool };
    }

    /// <summary>예전 이름이면 run_mode 거절 문구에 붙일 안내, 아니면 null.</summary>
    public static string? RenamedHint(string mode) =>
        Renamed.TryGetValue(mode, out var renamed) ? $"'{mode}'은(는) '{renamed}'(으)로 이름이 바뀌었습니다." : null;
}

/// <summary>합친 모드를 부르는 법: 모드 이름 · kind · second.</summary>
public sealed record MergedMode(string Mode, string? Kind, bool Second)
{
    /// <summary>사람이 읽는 부르는 법. 예: review_main (kind=perf, second=true)</summary>
    public string HowToCall
    {
        get
        {
            var args = string.Join(", ", new[] { Kind is null ? null : $"kind={Kind}", Second ? "second=true" : null }.OfType<string>());
            return args.Length == 0 ? Mode : $"{Mode} ({args})";
        }
    }
}
