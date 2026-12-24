using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using HB.Chat.Desktop;

namespace HB.Chat.Desktop.Tests;

/// <summary>방 상태 듣기: 가짜 서버(신호 줄 + 정한 응답)로 받기 실패 · 다시 받기를 본다.</summary>
public sealed class RoomWatcherTests
{
    private const string Ok = "[{\"id\":\"a\",\"title\":\"가\",\"activity\":\"Idle\"}]";

    private sealed class FakeServer(Func<int, HttpResponseMessage> rooms) : HttpMessageHandler
    {
        private readonly Pipe _events = new();
        public int RoomCalls, AlertCalls;

        public ValueTask<FlushResult> Signal() => _events.Writer.WriteAsync("data: x\n\n"u8.ToArray());

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/events" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(_events.Reader.AsStream()) },
            "/api/rooms" => rooms(Interlocked.Increment(ref RoomCalls)),
            _ => Alerts(),
        });

        private HttpResponseMessage Alerts()
        {
            Interlocked.Increment(ref AlertCalls);
            return new(HttpStatusCode.InternalServerError);
        }
    }

    private static HttpResponseMessage Rooms() => new(HttpStatusCode.OK) { Content = new StringContent(Ok) };

    private static RoomWatcher Watch(FakeServer server, ConcurrentQueue<IReadOnlyList<RoomState>> got, int retryMs = 20) =>
        new(new Uri("http://localhost:1"), got.Enqueue, _ => { }, new SynchronizationContext(), _ => { }, server)
        {
            Retries = [.. Enumerable.Repeat(TimeSpan.FromMilliseconds(retryMs), 3)],
        };

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++) await Task.Delay(10);
        Assert.True(done());
    }

    [Fact]
    public void DefaultRetries_AreOneTwoFourSeconds() => Assert.Equal([1.0, 2.0, 4.0], RoomWatcher.DefaultRetries.Select(t => t.TotalSeconds));

    [Fact]
    public async Task RoomsFailTwiceThenSucceed_StillDelivered_AlertsNotRetried()
    {
        var server = new FakeServer(n => n <= 2 ? new(HttpStatusCode.InternalServerError) : Rooms());
        var got = new ConcurrentQueue<IReadOnlyList<RoomState>>();
        using var watcher = Watch(server, got);
        watcher.Start();
        await server.Signal();
        await Until(() => !got.IsEmpty && server.AlertCalls > 0);
        await Task.Delay(150);
        Assert.Equal(3, server.RoomCalls);
        Assert.Equal(1, server.AlertCalls); // 한도 알림은 실패해도 다시 받지 않는다
        Assert.Equal("a", Assert.Single(Assert.Single(got)).Id);
    }

    [Fact]
    public async Task RoomsKeepFailing_GivesUp_NextSignalTriesAgain()
    {
        var server = new FakeServer(n => n <= 4 ? throw new HttpRequestException("끊김") : Rooms());
        var got = new ConcurrentQueue<IReadOnlyList<RoomState>>();
        using var watcher = Watch(server, got);
        watcher.Start();
        await server.Signal();
        await Until(() => server.RoomCalls == 4);
        await Task.Delay(150);
        Assert.Equal(1, server.AlertCalls);
        Assert.Equal(4, server.RoomCalls); // 처음 + 세 번
        Assert.Empty(got);

        await server.Signal();
        await Until(() => !got.IsEmpty);
        Assert.Equal(5, server.RoomCalls);
    }

    [Fact]
    public async Task RoomsKeepFailing_AlertsComeWithEachSignal()
    {
        var server = new FakeServer(_ => new(HttpStatusCode.InternalServerError));
        using var watcher = Watch(server, new(), retryMs: 60_000);
        watcher.Start();
        for (var i = 1; i <= 3; i++)
        {
            await server.Signal();
            await Until(() => server.AlertCalls == i); // 방 목록을 다시 받을 때까지 기다리지 않는다
        }
    }
}
