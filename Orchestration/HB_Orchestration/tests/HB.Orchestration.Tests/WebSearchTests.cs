using HB.Orchestration.Agents;
using HB.Orchestration.Shared;

namespace HB.Orchestration.Tests;

/// <summary>옛 웹검색 기록 (웹검색 단계는 없앴다): 기록 읽기 · 비용 계산.</summary>
public sealed class WebSearchTests
{
    [Fact]
    public void Record_SearchActionsNull_NotWrittenAndOldRecordsRead()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new WebSearchRecord { Calls = 3 });
        Assert.DoesNotContain("searchActions", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("billedCalls", json, StringComparison.OrdinalIgnoreCase);

        var old = System.Text.Json.JsonSerializer.Deserialize<WebSearchRecord>("""{"calls":3}""",
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Null(old.SearchActions);
        Assert.Equal(3, old.BilledCalls);
    }

    [Fact]
    public void Cost_IncludesSearchCalls()
    {
        var price = new ModelPrice { InputPerMillion = 1, OutputPerMillion = 1, WebSearchPerThousand = 10 };
        var record = new CallRecord
        {
            Id = "a", Timestamp = DateTimeOffset.Now, Tool = "t", Model = "m", Prompt = "p",
            InputTokens = 1_000_000, OutputTokens = 0, WebSearch = new WebSearchRecord { Calls = 3 },
        };

        Assert.Equal(1m + 0.03m, price.CostOf(record));
        Assert.Equal(1m, new ModelPrice { InputPerMillion = 1 }.CostOf(record)); // 검색 단가가 없으면 0
        // search 동작 수가 있으면 그것으로 (open_page·find_in_page 제외), 없으면(예전 기록) 모든 동작 수
        Assert.Equal(1m + 0.01m, price.CostOf(record with { WebSearch = new WebSearchRecord { Calls = 3, SearchActions = 1 } }));
    }
}
