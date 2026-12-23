using HB.Orchestration.Agents;
using HB.Orchestration.Agents.Providers;
using HB.Orchestration.Shared;
using HB.Orchestration.Tests.Fakes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace HB.Orchestration.Tests;

/// <summary>usage 원문 기록: CLI 제공사가 실어 둔 원문과 추론 토큰이 기록된다. 원문이 없으면 null.</summary>
public sealed class UsageRecordingTests : IDisposable
{
    // 기록 옆에 호출 중 표시(inflight/)·blobs/가 생기므로 테스트마다 폴더를 따로 둔다.
    private readonly string _log = Path.Combine(Directory.CreateTempSubdirectory("hb-orch-test-").FullName, "calls.jsonl");

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(_log)!, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private const string CliJson = """{"usage":{"input_tokens":2000,"cache_write_input_tokens":1920},"thread_id":"t"}""";

    [Fact]
    public void RawUsageJson_ReturnsCliText() =>
        Assert.Equal(CliJson, UsageExtractor.RawUsageJson(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")) { RawRepresentation = new ClaudeCliRawResponse(CliJson) }));

    [Fact]
    public void RawUsageJson_UnknownOrMissingRaw_IsNull()
    {
        Assert.Null(UsageExtractor.RawUsageJson(null));
        Assert.Null(UsageExtractor.RawUsageJson("문자열"));
        Assert.Null(UsageExtractor.RawUsageJson(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))));
    }

    [Fact]
    public async Task Runner_RecordsReasoningAndRaw()
    {
        var client = new ScriptedChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
        {
            Usage = new UsageDetails { InputTokenCount = 2000, OutputTokenCount = 300, CachedInputTokenCount = 0, ReasoningTokenCount = 250 },
            FinishReason = ChatFinishReason.Stop,
            RawRepresentation = new ClaudeCliRawResponse(CliJson),
        });

        var result = await Runner().RunStepAsync(Call(client), CancellationToken.None);

        Assert.True(result.Success);
        var record = Assert.Single(CallLog.ReadAll(_log));
        Assert.Equal(250, record.ReasoningTokens);
        Assert.Equal(0, record.CachedInputTokens);
        Assert.Equal(CliJson, record.UsageRaw);
    }

    [Fact]
    public async Task Runner_NoRaw_LeavesNewFieldsNullAndOmitsThem()
    {
        var client = new ScriptedChatClient(ScriptedChatClient.Reply("ok"));

        await Runner().RunStepAsync(Call(client), CancellationToken.None);

        var record = Assert.Single(CallLog.ReadAll(_log));
        Assert.Null(record.UsageRaw);
        Assert.Null(record.CacheWriteTokens);
        Assert.Null(record.ReasoningTokens);
        var line = File.ReadAllText(_log);
        Assert.DoesNotContain("usageRaw", line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cacheWriteTokens", line, StringComparison.OrdinalIgnoreCase);
    }

    private AgentRunner Runner() => new(NullLogger<AgentRunner>.Instance, (_, _) => Task.CompletedTask, _log);

    private static StepCall Call(ScriptedChatClient client) => new(
        RunId: "run0000001", Mode: "review", Step: 1, Role: "Reviewer",
        Agent: new AgentEntry(new AgentOptions { Name = "fake", Provider = "openai", Model = "m" }, client),
        Instructions: "x", Prompt: "p", Meta: new CallMeta(null, []));
}
