namespace HB.Chat;

/// <summary>구독 한도 창을 화면에 보일 값으로 (옛 화면 · React 화면 공통).</summary>
public static class LimitText
{
    /// <summary>보일 사용률: 반올림한 정수(표시 · 색이 같은 값을 쓰게). 그 창의 초기화 시각이 지났으면 null(예전 값을 보이지 않음).</summary>
    public static double? Shown(LimitWindow w, DateTimeOffset now) =>
        w.ResetsAt is { } r && r <= now ? null : w.Percent is { } p ? Math.Round(p, MidpointRounding.AwayFromZero) : null;

    /// <summary>색: 80% 이상 warn · 95% 이상 err.</summary>
    public static string? Level(double? shown) => shown >= 95 ? "err" : shown >= 80 ? "warn" : null;

    /// <summary>사용률 글. AGY는 사용률이 없으면 창 상태 글(꺼짐 · 남음 N) — Claude 상태는 영어 원문이라 "?" 그대로.</summary>
    public static string Percent(double? shown, LimitWindow w, DateTimeOffset now, bool agy = false) =>
        shown is { } p ? $"{p:0}%" : w.ResetsAt is { } r && r <= now ? "초기화됨" : agy && w.Percent is null && w.Status is { } note ? note : "?";

    /// <summary>"초기화 14:30 (2시간 5분 뒤)" — 지났으면 "초기화됨".</summary>
    public static string Reset(DateTimeOffset? at, DateTimeOffset now)
    {
        if (at is not { } r) return "";
        if (r <= now) return "초기화됨";
        var left = r - now;
        var span = left.TotalDays >= 1 ? $"{(int)left.TotalDays}일 {left.Hours}시간" : left.TotalHours >= 1 ? $"{(int)left.TotalHours}시간 {left.Minutes}분" : $"{Math.Max(1, left.Minutes)}분";
        return $"초기화 {r.ToLocalTime():MM-dd HH:mm} ({span} 뒤)";
    }

    /// <summary>받은 값이 없을 때의 안내.</summary>
    public static string Missing(string source) => source switch
    {
        "Claude" => "아직 받은 값이 없습니다 — HB_Chat에서 Claude를 한 번 돌리면 보입니다.",
        "Codex" => "Codex 계정 조회 · 세션 기록에서 한도 값을 받지 못했습니다.",
        _ => "agy에서 받은 값이 없습니다 — 설정 'agy' 칸의 넣을 JSON(statusLine)을 agy 설정에 넣고 agy를 띄우면 보입니다.",
    };

    /// <summary>요약 줄에 보일 창 — AGY는 창이 4개라 쓴 창만.</summary>
    public static IEnumerable<LimitWindow> InSummary(string source, LimitSnapshot s, DateTimeOffset now) =>
        source == "AGY" ? s.Windows.Where(w => Shown(w, now) is > 0 || w.Status is not null) : s.Windows;
}
