using System.Text.Json.Nodes;

namespace HB.Chat.Tests;

/// <summary>방마다 쓴 한도 어림: 가중 합 · 되풀이 줄 · 갈래 방 · 서브에이전트 · 이어 읽기 · Codex 기록.</summary>
public sealed class UsageSharesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hbchat-shares-").FullName;
    private readonly DateTimeOffset _now = DateTimeOffset.Now;
    private readonly UsageShares _shares;

    public UsageSharesTests() => _shares = new(() => Path.Combine(_dir, "projects"), () => Path.Combine(_dir, "codex"));
    public void Dispose() => Directory.Delete(_dir, true);

    internal static string Said(string id, DateTimeOffset at, int input = 0, int output = 0, int read = 0, int fiveMinutes = 0, int hour = 0) => new JsonObject
    {
        ["type"] = "assistant", ["timestamp"] = at.UtcDateTime.ToString("O"),
        ["message"] = new JsonObject
        {
            ["id"] = id, ["role"] = "assistant", ["content"] = new JsonArray(),
            ["usage"] = new JsonObject
            {
                ["input_tokens"] = input, ["output_tokens"] = output, ["cache_read_input_tokens"] = read, ["cache_creation_input_tokens"] = fiveMinutes + hour,
                ["cache_creation"] = new JsonObject { ["ephemeral_5m_input_tokens"] = fiveMinutes, ["ephemeral_1h_input_tokens"] = hour },
            },
        },
    }.ToJsonString() + "\n";

    private static string Codex(DateTimeOffset at, int total, int input, int cached, int output) => new JsonObject
    {
        ["timestamp"] = at.UtcDateTime.ToString("O"), ["type"] = "event_msg",
        ["payload"] = new JsonObject
        {
            ["type"] = "token_count",
            ["info"] = new JsonObject
            {
                ["total_token_usage"] = new JsonObject { ["total_tokens"] = total },
                ["last_token_usage"] = new JsonObject { ["input_tokens"] = input, ["cached_input_tokens"] = cached, ["output_tokens"] = output },
            },
        },
    }.ToJsonString() + "\n";

    private void Write(string path, params string[] lines)
    {
        var file = Path.Combine(_dir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.AppendAllText(file, string.Concat(lines));
    }

    private async Task<(string, double, double)[]> UsedAsync(bool codex, int hours, int later = 0)
    {
        var now = _now.AddSeconds(later);
        await _shares.CountAsync(now);
        return [.. _shares.Used(codex, hours, now).Select(u => (u.Session, Math.Round(u.Total, 3), Math.Round(u.Sub, 3)))];
    }

    [Fact]
    public async Task Claude_Weighs_CountsEachAnswerOnce_SubagentsAndForks()
    {
        Write("projects/F--ws/one.jsonl", "{\"type\":\"user\"}\n", "깨진 줄 \"usage\" \"assistant\"\n",
            Said("a", _now, input: 10, output: 2, read: 100, fiveMinutes: 8, hour: 5), Said("a", _now, input: 10, output: 2, read: 100, fiveMinutes: 8, hour: 5), // 같은 답의 둘째 줄
            Said("b", _now.AddDays(-1), output: 10), Said("c", _now.AddDays(-8), output: 1000));
        Write("projects/F--ws/one/subagents/agent-x.jsonl", Said("d", _now, output: 1));
        await Task.Delay(30); // 갈래 방의 기록은 나중에 만들어진다
        Write("projects/F--ws/fork.jsonl", Said("a", _now, input: 10, output: 2, read: 100, fiveMinutes: 8, hour: 5), Said("e", _now, input: 1));
        Assert.Equal([("one", 55, 5), ("fork", 1, 0)], await UsedAsync(false, 5)); // 10 + 2×5 + 100×0.1 + 8×1.25 + 5×2 + 서브 5
        Assert.Equal([("one", 105, 5), ("fork", 1, 0)], await UsedAsync(false, 168));
        Assert.Empty(await UsedAsync(true, 168));
    }

    [Fact]
    public async Task ReadsOnlyWhatWasAdded_HalfLineWaits()
    {
        var half = Said("b", _now, input: 7);
        Write("projects/p/s.jsonl", Said("a", _now, input: 1), half[..40]);
        Assert.Equal([("s", 1, 0)], await UsedAsync(false, 5));
        Write("projects/p/s.jsonl", half[40..], Said("c", _now, input: 100));
        Assert.Equal([("s", 1, 0)], await UsedAsync(false, 5, later: 5)); // 방금 셌다
        Assert.Equal([("s", 108, 0)], await UsedAsync(false, 5, later: 20));
        Assert.Equal([("s", 108, 0)], await UsedAsync(false, 5, later: 40));
    }

    /// <summary>한 줄이 처음 버퍼(1MB)보다 길어도 센다.</summary>
    [Fact]
    public async Task LongLine_IsRead()
    {
        Write("projects/p/s.jsonl", Said(new string('x', 3 << 20), _now, input: 3), Said("b", _now, input: 4));
        Assert.Equal([("s", 7, 0)], await UsedAsync(false, 5));
    }

    [Fact]
    public async Task Codex_SkipsRepeatedTotals()
    {
        const string Thread = "01a2a375-94a1-7bd2-8527-476957174c5c";
        Write($"codex/sessions/2026/12/23/rollout-2026-12-23T15-12-01-{Thread}.jsonl",
            Codex(_now, 110, 100, 60, 10), Codex(_now, 110, 100, 60, 10), Codex(_now, 130, 20, 0, 0), "{\"payload\":{\"type\":\"token_count\",\"info\":null}}\n");
        Assert.Equal([(Thread, 116, 0)], await UsedAsync(true, 5)); // (40 + 6 + 50) + 20
    }
}
