using System.ComponentModel;

namespace HB.Chat.Desktop;

/// <summary>자동으로 다시 켜기의 횟수 · 간격: 2초 · 10초 · 30초 뒤, 10분 안에 3번까지. 켤 때마다 죽는 서버를 끝없이 켜지 않게.</summary>
public sealed class RestartBudget
{
    public static readonly IReadOnlyList<TimeSpan> Delays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    private readonly List<DateTimeOffset> _used = [];

    /// <summary>한 번 쓰고 기다릴 시간을 준다. 횟수를 다 썼으면 null.</summary>
    public TimeSpan? Next(DateTimeOffset now)
    {
        _used.RemoveAll(t => now - t >= Window);
        if (_used.Count >= Delays.Count) return null;
        var delay = Delays[_used.Count];
        _used.Add(now);
        return delay;
    }

    /// <summary>사용자가 단추로 켰다 — 처음부터 센다.</summary>
    public void Reset() => _used.Clear();
}

public enum KeeperState
{
    /// <summary>켜는 중 (앱을 켤 때 · "다시 켜기" 단추).</summary>
    Starting,
    Up,
    /// <summary>뜻밖에 끝나 자동으로 다시 켜는 중.</summary>
    Restarting,
    /// <summary>켜지 못했거나 횟수를 다 씀 — "다시 켜기" 단추를 보인다.</summary>
    Down,
}

/// <summary>
/// 서버 하나를 켜고 지켜본다: 앱이 띄운 서버가 뜻밖에 끝나면 <see cref="RestartBudget"/>만큼 다시 켜고(켜지 못한 것도 한 번으로 센다), 안 되면 이유와 함께 멈춘다.
/// 붙기만 한 서버(배치로 띄운 것)는 자동으로 켜지 않고 꺼진 것만 알린다. ct가 취소되면(앱을 끄는 중) 아무것도 하지 않는다.
/// 한 스레드(UI)에서만 부른다 — 이벤트도 그 스레드로 온다.
/// </summary>
public sealed class ServerKeeper(LocalServer server, DesktopJob job, HttpClient http, IProgress<string>? progress, Action<string> log, CancellationToken ct)
{
    /// <summary>붙은 서버와 끊긴 뒤 정말 꺼졌는지 보기까지.</summary>
    public static readonly TimeSpan LostAfter = TimeSpan.FromSeconds(5);

    /// <summary>기다리기 (시험에서 바꾼다).</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    private readonly RestartBudget _budget = new();
    private bool _checking;

    public LocalServer Server => server;
    public KeeperState State { get; private set; } = KeeperState.Starting;

    /// <summary>쓸 수 없는 까닭 (그 탭에 보일 글). 쓸 수 있으면 null.</summary>
    public string? Error { get; private set; } = "서버 준비 중…";

    /// <summary>State · Error가 바뀜.</summary>
    public event Action? Changed;

    /// <summary>쓸 수 있게 됨. 값은 앱이 띄운 서버가 꺼져서 자동으로 다시 켠 것인지.</summary>
    public event Action<bool>? Ready;

    private string Name => server.Kind == ServerKind.Chat ? "채팅" : "대시보드";

    /// <summary>처음 켜기 (떠 있으면 붙기만).</summary>
    public Task StartAsync() => BringUpAsync(restarted: false);

    /// <summary>"다시 켜기" 단추. 멈춰 있을 때만.</summary>
    public Task RestartAsync()
    {
        if (State != KeeperState.Down) return Task.CompletedTask;
        _budget.Reset();
        log($"{Name} 서버 다시 켜기 (단추)");
        Set(KeeperState.Starting, "서버를 켜는 중…");
        return BringUpAsync(restarted: false);
    }

    /// <summary>
    /// 채팅 서버와 연결이 끊겼다. 붙기만 한 서버면 잠시 뒤에도 그 포트가 비었는지 본다. 끊긴 동안 되풀이해 불러도 된다.
    /// </summary>
    public async Task DisconnectedAsync()
    {
        if (_checking || !Attached) return;
        _checking = true;
        try
        {
            await Delay(LostAfter, ct);
            CheckAttached();
        }
        catch (OperationCanceledException)
        {
            // 앱을 끄는 중
        }
        finally
        {
            _checking = false;
        }
    }

    /// <summary>멈춰 있는데 그 주소의 서버와 다시 이어졌다 (사용자가 배치로 켬) — 붙은 것으로 하고 안내를 거둔다.</summary>
    public void Connected()
    {
        if (ct.IsCancellationRequested || State != KeeperState.Down) return;
        server.Release();
        log($"{Name} 서버에 다시 붙음");
        BecomeReady(restarted: false);
    }

    /// <summary>붙기만 한 서버가 꺼졌는지 지금 본다. 꺼졌으면 안내와 단추.</summary>
    public void CheckAttached()
    {
        if (ct.IsCancellationRequested || !Attached || server.Listening) return;
        log($"붙어 있던 {Name} 서버가 꺼짐");
        Set(KeeperState.Down, "서버가 꺼졌습니다 — 이 앱이 띄운 서버가 아니라서 자동으로 켜지 않습니다.");
    }

    private bool Attached => State == KeeperState.Up && !server.Owned;

    private async Task BringUpAsync(bool restarted)
    {
        string? error;
        try
        {
            error = await server.EnsureAsync(job, http, progress, ct);
        }
        catch (OperationCanceledException)
        {
            return; // 앱을 끄는 중
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException
            or Win32Exception or AggregateException) // 포트 목록 읽기 · 프로세스 끝내기 실패
        {
            error = "서버를 확인하지 못했습니다: " + ex.Message;
        }
        if (ct.IsCancellationRequested) return;
        if (error is not null)
        {
            log($"{Name} 서버를 켜지 못함: {error}");
            if (restarted) await RetryAsync(error, $"{error}\n{Tries} 다시 켜 봤지만 켜지지 않았습니다.");
            else Set(KeeperState.Down, error);
            return;
        }
        if (restarted) log($"{Name} 서버를 다시 켬");
        BecomeReady(restarted && server.Owned);
        if (server.Exited is { } exited) _ = WatchAsync(exited); // 켜자마자 끝났으면 여기서 바로 이어진다 — Up 뒤에 불러야 한다
    }

    private async Task WatchAsync(Task<int> exited)
    {
        var code = await exited;
        if (ct.IsCancellationRequested) return;
        var text = $"서버가 꺼졌습니다 (종료 코드 {code})";
        log($"{Name} {text}");
        await RetryAsync(text, $"{text} — {Tries} 다시 켰는데 또 꺼졌습니다.\n로그: {server.LogPath}");
    }

    private static string Tries => $"{RestartBudget.Window.TotalMinutes:0}분 안에 {RestartBudget.Delays.Count}번";

    /// <summary>횟수가 남았으면 기다렸다 다시 켜고, 다 썼으면 gaveUp을 보이며 멈춘다.</summary>
    private async Task RetryAsync(string reason, string gaveUp)
    {
        if (_budget.Next(DateTimeOffset.Now) is not { } delay)
        {
            log($"{Name} 서버 — 횟수를 넘겨 다시 켜지 않음");
            Set(KeeperState.Down, gaveUp);
            return;
        }
        log($"{Name} 서버 — {delay.TotalSeconds:0}초 뒤 다시 켬");
        Set(KeeperState.Restarting, reason + " — 다시 켜는 중…");
        try
        {
            await Delay(delay, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        await BringUpAsync(restarted: true);
    }

    private void BecomeReady(bool restarted)
    {
        Set(KeeperState.Up, null);
        Ready?.Invoke(restarted);
    }

    private void Set(KeeperState state, string? error)
    {
        (State, Error) = (state, error);
        Changed?.Invoke();
    }
}
