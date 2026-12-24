using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using HB.Chat.Desktop;

namespace HB.Chat.Desktop.Tests;

/// <summary>서버 지켜보기: 진짜 프로세스(cmd)를 서버 자리에 넣고 HTTP 답만 가짜로 준다.</summary>
public sealed class ServerKeeperTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hb-keeper").FullName;
    private readonly DesktopJob _job = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly List<TimeSpan> _delays = [];
    private readonly List<string> _log = [];
    private HttpClient? _http;
    private LocalServer? _server;

    public void Dispose()
    {
        _cts.Cancel();
        _job.Dispose(); // 남은 cmd를 끝낸다
        _http?.Dispose();
        _server?.Exited?.Wait(TimeSpan.FromSeconds(10));
        _server?.Release(); // 로그 파일을 놓는다
        for (var i = 0; ; i++)
        {
            try
            {
                Directory.Delete(_dir, recursive: true);
                return;
            }
            catch (IOException) when (i < 20)
            {
                Thread.Sleep(100); // 끝나는 중인 cmd가 작업 폴더를 잡고 있다
            }
        }
    }

    private sealed class Handler(Func<string> body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body()) });
    }

    /// <summary>cmd는 모르는 앞 인자를 건너뛰고 /c 뒤를 돌린다.</summary>
    private LocalServer Server(string command, Func<LocalServer, bool> listening)
    {
        _server = new LocalServer(ServerKind.Chat, new Uri("http://localhost:1"), Path.Combine(Environment.SystemDirectory, "cmd.exe"), _dir, ["/c", command],
            Path.Combine(_dir, "server.log"), _ => listening(_server!));
        return _server;
    }

    private const string Stay = "ping -n 60 127.0.0.1";

    private ServerKeeper Keeper(LocalServer server, Func<string>? body = null)
    {
        _http = new HttpClient(new Handler(body ?? (() => "[]")));
        return new ServerKeeper(server, _job, _http, null, _log.Add, _cts.Token)
        {
            Delay = (d, _) =>
            {
                _delays.Add(d);
                return Task.CompletedTask;
            },
        };
    }

    private static bool Alive(LocalServer s) => s.ProcessId is not null;

    private static void Kill(LocalServer s)
    {
        using var p = Process.GetProcessById(s.ProcessId!.Value);
        p.Kill();
        p.WaitForExit();
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 1000 && !done(); i++) await Task.Delay(10);
        Assert.True(done());
    }

    [Fact]
    public void Budget_TwoTenThirty_ThreeInTenMinutes()
    {
        var budget = new RestartBudget();
        var t = new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(TimeSpan.FromSeconds(2), budget.Next(t));
        Assert.Equal(TimeSpan.FromSeconds(10), budget.Next(t.AddMinutes(1)));
        Assert.Equal(TimeSpan.FromSeconds(30), budget.Next(t.AddMinutes(2)));
        Assert.Null(budget.Next(t.AddMinutes(9.9)));
        Assert.Equal(TimeSpan.FromSeconds(30), budget.Next(t.AddMinutes(10))); // 첫 번이 10분 밖으로 나감
        Assert.Null(budget.Next(t.AddMinutes(10)));
        budget.Reset();
        Assert.Equal(TimeSpan.FromSeconds(2), budget.Next(t.AddMinutes(10)));
    }

    [Fact]
    public async Task OwnedServerDies_RestartsThreeTimes_ThenButtonStartsOver()
    {
        var server = Server(Stay, Alive);
        var keeper = Keeper(server);
        var ready = new List<bool>();
        var errors = new List<string?>();
        keeper.Ready += ready.Add;
        keeper.Changed += () => errors.Add(keeper.Error);
        await keeper.StartAsync();
        Assert.True(server.OwnedAlive);
        Assert.Equal([false], ready);

        for (var i = 2; i <= 4; i++)
        {
            Kill(server);
            await Until(() => ready.Count == i && keeper.State == KeeperState.Up);
            Assert.True(ready[^1]); // 자동으로 다시 켠 것
        }
        Assert.Equal(RestartBudget.Delays, _delays);
        Assert.Contains(errors, e => e is not null && e.StartsWith("서버가 꺼졌습니다 (종료 코드 ") && e.EndsWith(") — 다시 켜는 중…"));

        Kill(server);
        await Until(() => keeper.State == KeeperState.Down);
        Assert.Contains(server.LogPath, keeper.Error);

        await keeper.RestartAsync();
        Assert.Equal((KeeperState.Up, null), (keeper.State, keeper.Error));
        Assert.False(ready[^1]); // 단추로 켠 것은 알리지 않는다
        Kill(server);
        await Until(() => ready.Count == 6 && keeper.State == KeeperState.Up);
        Assert.Equal(TimeSpan.FromSeconds(2), _delays[^1]); // 횟수를 처음부터
    }

    [Fact]
    public async Task ServerDiesRightAfterAnswering_IsNoticed()
    {
        LocalServer? server = null;
        var first = true;
        server = Server(Stay, Alive);
        var keeper = Keeper(server, () =>
        {
            if (first)
            {
                first = false;
                Kill(server);
                return "[]";
            }
            return _delays.Count == 0 ? "oops" : "[]"; // 끝난 뒤에는 답이 없다 (다시 켠 뒤로는 답함)
        });
        await keeper.StartAsync();
        await Until(() => _delays.Count == 1 && keeper.State == KeeperState.Up && server.OwnedAlive);
    }

    [Fact]
    public async Task ServerExitsWhileStarting_StopsWithReason()
    {
        var server = Server("exit 7", _ => false);
        var keeper = Keeper(server);
        await keeper.StartAsync();
        Assert.Equal(KeeperState.Down, keeper.State);
        Assert.Contains("종료 코드 7", keeper.Error);
        Assert.Contains(server.LogPath, keeper.Error);
        Assert.Empty(_delays);
    }

    [Fact]
    public async Task RestartFails_UsesRemainingTries_ThenStops()
    {
        var broken = false;
        var server = Server(Stay, s => broken ? throw new Win32Exception(5) : Alive(s));
        var keeper = Keeper(server);
        await keeper.StartAsync();
        broken = true;
        Kill(server);
        await Until(() => keeper.State == KeeperState.Down);
        Assert.Equal(RestartBudget.Delays, _delays);
        Assert.StartsWith("서버를 확인하지 못했습니다: ", keeper.Error);

        broken = false;
        await keeper.RestartAsync();
        Assert.Equal((KeeperState.Up, null), (keeper.State, keeper.Error));
    }

    [Fact]
    public async Task RestartFailsOnce_NextTryBringsItBack()
    {
        var broken = false;
        var ready = new List<bool>();
        var server = Server(Stay, s => broken && _delays.Count < 2 ? throw new Win32Exception(5) : Alive(s));
        var keeper = Keeper(server);
        keeper.Ready += ready.Add;
        await keeper.StartAsync();
        broken = true;
        Kill(server);
        await Until(() => ready.Count == 2);
        Assert.Equal(KeeperState.Up, keeper.State);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10)], _delays);
        Assert.True(ready[^1]);
    }

    [Fact]
    public async Task Closing_DoesNotRestart()
    {
        var server = Server(Stay, Alive);
        var keeper = Keeper(server);
        await keeper.StartAsync();
        _cts.Cancel();
        var changed = false;
        keeper.Changed += () => changed = true;
        Kill(server);
        await server.Exited!;
        await Task.Delay(200);
        Assert.False(changed);
        Assert.Empty(_delays);
        Assert.False(server.OwnedAlive);
    }

    [Fact]
    public async Task AttachedServerGone_ShowsButton_ReconnectClears()
    {
        var up = true;
        var server = Server("exit 7", _ => up);
        var keeper = Keeper(server);
        await keeper.StartAsync();
        Assert.Equal((KeeperState.Up, false), (keeper.State, server.Owned));

        await keeper.DisconnectedAsync(); // 끊겼지만 포트는 살아 있다
        Assert.Equal(KeeperState.Up, keeper.State);

        up = false;
        await keeper.DisconnectedAsync();
        Assert.Equal(KeeperState.Down, keeper.State);
        Assert.All(_delays, d => Assert.Equal(TimeSpan.FromSeconds(5), d));

        up = true;
        keeper.Connected();
        Assert.Equal((KeeperState.Up, null), (keeper.State, keeper.Error));
    }
}
