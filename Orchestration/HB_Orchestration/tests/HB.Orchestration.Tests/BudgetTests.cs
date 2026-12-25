using HB.Orchestration.Agents;
using HB.Orchestration.Shared;
using HB.Orchestration.Tests.Fakes;

namespace HB.Orchestration.Tests;

/// <summary>오늘 사용량으로 세는 토큰. 하루 상한은 없다.</summary>
public sealed class BudgetTests : IDisposable
{
    private readonly ModeRunnerHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CallRecord Call(string? provider, long? input, long? output) => new()
    {
        Id = Guid.NewGuid().ToString("N")[..12],
        Timestamp = DateTimeOffset.Now,
        Tool = "review", Agent = "a", Model = "m", Prompt = "p",
        Provider = provider, InputTokens = input, OutputTokens = output,
    };

    [Fact]
    public void CountedTokens_SumsInputAndOutput_ExcludingFreeProviders()
    {
        var budget = new BudgetOptions { FreeProviders = ["local"] };
        var calls = new[]
        {
            Call("openai", 100, 10),
            Call("LOCAL", 1_000, 1_000), // 대소문자 무시
            Call(null, 5, null),          // 예전 기록(제공사 없음)은 센다
            Call("gemini", null, null),   // 실패 기록
        };

        Assert.Equal(115, budget.CountedTokens(calls));
    }

    // 하루 토큰 상한은 없앴다: 오늘 많이 썼어도 실행한다.

    [Fact]
    public async Task HeavyUsageToday_StillRuns()
    {
        await CallLog.AppendAsync(Call("fake", 100_000_000, 10_000_000), _h.LogPath); // 1.1억 토큰

        await _h.Run("seq");

        Assert.Equal(1, _h.Client.Calls);
    }
}
