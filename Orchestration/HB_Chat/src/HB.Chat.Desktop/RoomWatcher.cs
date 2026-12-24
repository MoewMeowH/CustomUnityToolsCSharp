namespace HB.Chat.Desktop;

/// <summary>
/// 방 상태 듣기: 앱이 채팅 서버의 앱 전체 SSE `/events`를 직접 듣고, 신호마다(잠깐 모아서) `/api/rooms`를 받아
/// UI 스레드로 넘긴다. 페이지 → 앱 메시지를 쓰지 않는다 (페이지 · 위젯이 앱에 닿는 다리가 없게).
/// 받기는 일꾼 하나가 차례로 한다 — 겹친 받기의 옛 응답이 새 응답 뒤에 적용되지 않게.
/// 방 목록 받기가 실패하면 <see cref="DefaultRetries"/>만큼 다시 해 본다 — 그 신호의 알림을 놓치지 않게. 그래도 안 되면 다음 신호 · hello에 맡긴다.
/// 끊기면(서버를 다시 켬 등) 알리고 잠시 뒤 다시 붙는다. 붙을 때마다 서버가 hello를 보내 목록을 다시 받는다.
/// onAlerts가 있으면 같은 신호마다 `/api/limits/alerts`(한도 문턱 알림)도 받는다 — 서버가 새 알림 때 목록 신호를 보낸다.
/// </summary>
public sealed class RoomWatcher(Uri chatUrl, Action<IReadOnlyList<RoomState>> onRooms, Action<bool> onConnection, SynchronizationContext ui,
    Action<IReadOnlyList<LimitAlertRow>>? onAlerts = null, HttpMessageHandler? handler = null)
    : IDisposable
{
    public static readonly IReadOnlyList<TimeSpan> DefaultRetries = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)];

    /// <summary>방 목록 받기 실패 뒤 다시 할 때까지의 시간들 (시험에서 줄인다).</summary>
    internal IReadOnlyList<TimeSpan> Retries { get; init; } = DefaultRetries;

    public static readonly TimeSpan Gather = TimeSpan.FromMilliseconds(300), Reconnect = TimeSpan.FromSeconds(3);

    private readonly HttpClient _stream = Client(handler, Timeout.InfiniteTimeSpan);
    private readonly HttpClient _http = Client(handler, TimeSpan.FromSeconds(5));
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0);
    private volatile bool _dirty;

    public void Start()
    {
        var ct = _cts.Token;
        _ = Task.Run(() => ListenAsync(ct));
        _ = Task.Run(() => FetchLoopAsync(ct));
    }

    private static HttpClient Client(HttpMessageHandler? handler, TimeSpan timeout) =>
        handler is null ? new() { Timeout = timeout } : new(handler, disposeHandler: false) { Timeout = timeout };

    /// <summary>SSE 줄 중 신호(data:)인지. 빈 줄 · 주석(:) · 다른 필드는 아니다.</summary>
    public static bool IsSignal(string line) => line.StartsWith("data:", StringComparison.Ordinal);

    private async Task ListenAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var res = await _stream.GetAsync(new Uri(chatUrl, "/events"), HttpCompletionOption.ResponseHeadersRead, ct);
                res.EnsureSuccessStatusCode();
                ui.Post(_ => onConnection(true), null);
                using var reader = new StreamReader(await res.Content.ReadAsStreamAsync(ct));
                while (await reader.ReadLineAsync(ct) is { } line)
                {
                    if (IsSignal(line)) Signal();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                // 서버가 끝났거나 다시 켜는 중 — 알리고 잠시 뒤 다시 붙는다
            }
            if (!ct.IsCancellationRequested) ui.Post(_ => onConnection(false), null);
            try
            {
                await Task.Delay(Reconnect, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void Signal()
    {
        _dirty = true;
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    /// <summary>받기 일꾼: 신호가 오면 잠깐 모은 뒤, 그 사이 또 온 신호가 없어질 때까지 차례로 받는다.</summary>
    private async Task FetchLoopAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await _wake.WaitAsync(ct);
                await Task.Delay(Gather, ct);
                while (_dirty)
                {
                    _dirty = false;
                    var got = await FetchRoomsAsync(ct);
                    await FetchAlertsAsync(ct); // 방 목록을 다시 받기 전에 — 목록만 실패하는 동안에도 알림이 오게
                    for (var i = 0; !got && i < Retries.Count; i++)
                    {
                        // 기다리는 동안 새 신호 · hello가 오면 그 신호로 처음부터
                        if (await _wake.WaitAsync(Retries[i], ct))
                        {
                            await Task.Delay(Gather, ct);
                            _dirty = true;
                            break;
                        }
                        got = await FetchRoomsAsync(ct);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 끝
        }
    }

    /// <summary>방 목록을 한 번 받아 넘긴다. 못 받았으면 false.</summary>
    private async Task<bool> FetchRoomsAsync(CancellationToken ct)
    {
        try
        {
            var json = await _http.GetStringAsync(new Uri(chatUrl, "/api/rooms"), ct);
            if (RoomStates.Parse(json) is not { } rooms) return false;
            if (!ct.IsCancellationRequested) ui.Post(_ => onRooms(rooms), null);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>한도 알림을 한 번 받아 넘긴다.</summary>
    private async Task FetchAlertsAsync(CancellationToken ct)
    {
        if (onAlerts is null) return;
        try
        {
            var json = await _http.GetStringAsync(new Uri(chatUrl, "/api/limits/alerts"), ct);
            if (LimitNotices.Parse(json) is { } alerts && !ct.IsCancellationRequested) ui.Post(_ => onAlerts(alerts), null);
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            // 옛 서버(404) · 끊김 — 다음 신호 때 다시
        }
    }

    /// <summary>멈춘다. 토큰 소스는 해제하지 않는다 — 아직 도는 작업이 취소된 토큰을 볼 수 있게.</summary>
    public void Dispose()
    {
        _cts.Cancel();
        _stream.Dispose();
        _http.Dispose();
    }
}
