using HB.Orchestration.Dashboard;
using HB.Orchestration.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HB.Orchestration.Tests;

/// <summary>화면을 열지 않아도 새 호출 기록이 캐시에 들어온다.</summary>
public sealed class CallLogWarmupTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hb-call-warmup-").FullName;
    private string Log => Path.Combine(_dir, "calls.jsonl");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static async Task<bool> Until(Func<bool> done)
    {
        for (var i = 0; i < 150 && !done(); i++) await Task.Delay(100);
        return done();
    }

    [Fact]
    public async Task New_calls_are_read_before_a_page_asks()
    {
        var cache = new CallLogCache(Options.Create(new DashboardOptions { LogPath = Log }), NullLogger<CallLogCache>.Instance);
        using var warmup = new CallLogWarmup(cache, NullLogger<CallLogWarmup>.Instance);
        File.WriteAllText(Log, "");
        Assert.True(cache.IsStale);

        await warmup.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await Until(() => !cache.IsStale));
            await CallLog.AppendAsync(new CallRecord
            {
                Id = "a", Timestamp = DateTimeOffset.Now, Tool = "review", Model = "m", Prompt = "p", Success = true, RunId = "aaaaaaaaaa",
            }, Log);
            Assert.True(cache.IsStale);
            Assert.True(await Until(() => !cache.IsStale));
            Assert.Equal("aaaaaaaaaa", Assert.Single(cache.All).RunId);
        }
        finally
        {
            await warmup.StopAsync(CancellationToken.None);
        }
    }
}
