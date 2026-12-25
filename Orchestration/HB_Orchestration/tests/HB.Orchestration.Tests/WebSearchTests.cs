using HB.Orchestration.Shared;

namespace HB.Orchestration.Tests;

/// <summary>옛 웹검색 기록 (웹검색 단계는 없앴다): 기록 읽기.</summary>
public sealed class WebSearchTests
{
    [Fact]
    public void Record_SearchActionsNull_NotWrittenAndOldRecordsRead()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new WebSearchRecord { Calls = 3 });
        Assert.DoesNotContain("searchActions", json, StringComparison.OrdinalIgnoreCase);

        var old = System.Text.Json.JsonSerializer.Deserialize<WebSearchRecord>("""{"calls":3}""",
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Null(old.SearchActions);
        Assert.Equal(3, old.Calls);
    }
}
