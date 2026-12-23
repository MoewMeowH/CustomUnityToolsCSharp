using System.ClientModel;
using HB.Orchestration.Agents;
using HB.Orchestration.Agents.Providers;
using HB.Orchestration.Shared;
using HB.Orchestration.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;

namespace HB.Orchestration.Tests;

/// <summary>크레딧·한도 소진(Quota) 재시도·연속 실행 방지.</summary>
public sealed class QuotaTests
{
    /// <summary>2026-10-19 실제 오류 문구 그대로.</summary>
    private static ClientResultException QuotaError() =>
        new("HTTP 429 (insufficient_quota: credit_balance_exhausted)", new FakeResponse(429));

    // ── 분류 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Insufficient_quota_429_is_quota_and_not_retried()
    {
        var f = RetryClassifier.Classify(QuotaError(), CancellationToken.None);
        Assert.Equal((ErrorKind.Quota, false, 429), (f.Kind!.Value, f.Retryable, f.Status));
    }

    [Fact]
    public void Quota_code_only_in_response_body_is_also_quota()
    {
        var body = """{"error":{"message":"You exceeded your current quota","type":"insufficient_quota","code":"insufficient_quota"}}""";
        var f = RetryClassifier.Classify(new ClientResultException("HTTP 429", new FakeResponse(429, body: body)), CancellationToken.None);
        Assert.Equal(ErrorKind.Quota, f.Kind);
    }

    [Fact]
    public void Plain_429_stays_rate_limit_and_retried()
    {
        var body = """{"error":{"message":"Rate limit reached","code":"rate_limit_exceeded"}}""";
        var f = RetryClassifier.Classify(new ClientResultException("HTTP 429", new FakeResponse(429, body: body)), CancellationToken.None);
        Assert.Equal((ErrorKind.RateLimit, true), (f.Kind!.Value, f.Retryable));
    }

    [Fact]
    public async Task Quota_failure_calls_once_and_says_do_not_rerun()
    {
        using var h = new ModeRunnerHarness();
        var client = new ScriptedChatClient(ScriptedChatClient.Throw(QuotaError()));
        var agent = new AgentEntry(new AgentOptions { Name = "a", Provider = "openai", Model = "m", MaxAttempts = 3 }, client);
        var runner = new AgentRunner(NullLogger<AgentRunner>.Instance, (_, _) => Task.CompletedTask, h.LogPath);

        var result = await runner.RunStepAsync(new StepCall("r000000001", "m", 1, "R", agent, "i", "질문", new CallMeta(null, [])), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(1, client.Calls);                                     // MaxAttempts 3이어도 다시 보내지 않음
        Assert.StartsWith($"{AgentRunner.QuotaFailurePrefix} — 크레딧/한도 소진, 충전 전까지 재실행 금지 (openai)", result.Text);
        Assert.Equal("Quota", h.Records().Single().ErrorKind);
    }

    [Fact]
    public async Task Rate_limit_then_quota_stops_retrying_with_quota_text()
    {
        using var h = new ModeRunnerHarness();
        var client = new ScriptedChatClient(ScriptedChatClient.Throw(FakeResponse.Error(429)), ScriptedChatClient.Throw(QuotaError()));
        var agent = new AgentEntry(new AgentOptions { Name = "a", Provider = "openai", Model = "m", MaxAttempts = 5 }, client);
        var runner = new AgentRunner(NullLogger<AgentRunner>.Instance, (_, _) => Task.CompletedTask, h.LogPath);

        var result = await runner.RunStepAsync(new StepCall("r000000001", "m", 1, "R", agent, "i", "질문", new CallMeta(null, [])), CancellationToken.None);

        Assert.Equal(2, client.Calls);
        Assert.StartsWith(AgentRunner.QuotaFailurePrefix, result.Text);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(result.Text, System.Text.RegularExpressions.Regex.Escape(AgentRunner.QuotaFailurePrefix))); // 머리는 한 번
    }

    [Fact]
    public async Task Plain_429_is_retried_up_to_max_attempts()
    {
        using var h = new ModeRunnerHarness();
        var client = new ScriptedChatClient(ScriptedChatClient.Throw(FakeResponse.Error(429)));
        var agent = new AgentEntry(new AgentOptions { Name = "a", Provider = "openai", Model = "m", MaxAttempts = 3 }, client);
        var runner = new AgentRunner(NullLogger<AgentRunner>.Instance, (_, _) => Task.CompletedTask, h.LogPath);

        await runner.RunStepAsync(new StepCall("r000000001", "m", 1, "R", agent, "i", "질문", new CallMeta(null, [])), CancellationToken.None);

        Assert.Equal(3, client.Calls);
    }

    // ── 모드 실행 결과의 실패 종류 ──────────────────────────────────────

    private static Task<ModeRunResult> RunMode(ModeRunnerHarness h, string mode, string? reason = ModeRunnerHarness.DefaultReason) =>
        h.Runner.RunAsync(mode, "요청", null, null, null, null, reason, null, CancellationToken.None);

    [Fact]
    public async Task Refused_run_has_no_run_id_and_no_call()
    {
        using var h = new ModeRunnerHarness(Modes);

        var unknown = await RunMode(h, "없는모드");
        var noReason = await RunMode(h, "r", reason: null);

        Assert.Equal((ModeFailure.Refused, null), (unknown.Failure, unknown.RunId));
        Assert.Equal((ModeFailure.Refused, null), (noReason.Failure, noReason.RunId));
        Assert.Equal(0, h.Client.Calls);
    }

    [Fact]
    public async Task Finished_run_carries_its_run_id_and_failure_kind()
    {
        using var h = new ModeRunnerHarness(Modes);
        h.Client.Script = [
            ScriptedChatClient.Reply("""{"findings":[],"needsInfo":[]}"""),
            ScriptedChatClient.Throw(QuotaError()),
            ScriptedChatClient.Throw(new InvalidOperationException("다른 오류")),
        ];

        var ok = await RunMode(h, "r");
        var quota = await RunMode(h, "r");
        var other = await RunMode(h, "r");

        Assert.Equal([ModeFailure.None, ModeFailure.Quota, ModeFailure.StepFailed], new[] { ok, quota, other }.Select(r => r.Failure));
        Assert.All([ok, quota, other], r => Assert.StartsWith($"runId: {r.RunId}\n", r.Text.Replace("\r\n", "\n")));
        Assert.Equal(3, new[] { ok, quota, other }.Select(r => r.RunId).Distinct().Count());
    }

    // ── 골든 일괄 실행 ──────────────────────────────────────────────────

    private const string Modes = """
        {
          "Roles": { "Rev": { "Prompt": "역할", "Output": "findings" } },
          "Modes": {
            "r": { "Steps": [ { "Role": "Rev", "Agent": "a1" } ] }
          }
        }
        """;

    private sealed class Dir : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("hb-golden-quota-").FullName;

        public void Add(string id)
        {
            var dir = Directory.CreateDirectory(Path.Combine(Root, id)).FullName;
            File.WriteAllText(Path.Combine(dir, "case.json"), $$"""{ "id": "{{id}}", "kind": "seeded", "mode": "r" }""");
            File.WriteAllText(Path.Combine(dir, "input.md"), "## 요청\n봐 줘");
            File.WriteAllText(Path.Combine(dir, "expected.json"), """[ { "id": "E1", "keywords": ["k"] } ]""");
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<(int Code, string Out, string Err)> Cli(ModeRunnerHarness h, params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = await GoldenCli.RunAsync(["--golden", .. args], h.Options, () => h.Runner, h.LogPath, o, e, CancellationToken.None);
        return (code, o.ToString(), e.ToString());
    }

    [Fact]
    public async Task Quota_in_first_case_stops_remaining_cases()
    {
        using var h = new ModeRunnerHarness(Modes);
        using var d = new Dir();
        d.Add("a"); d.Add("b"); d.Add("c");
        h.Client.Script = [ScriptedChatClient.Throw(QuotaError()), ScriptedChatClient.Reply("""{"findings":[],"needsInfo":[]}""")];

        var (code, _, err) = await Cli(h, "run", "all", "--dir", d.Root, "--yes");

        Assert.Equal(3, code);
        Assert.Equal(1, h.Client.Calls);  // b · c는 호출 0
        Assert.Contains("[Quota] 제공사 fake", err); // 푸는 방법을 제공사와 함께
    }

    [Fact]
    public async Task Quota_words_inside_another_error_do_not_stop_remaining_cases()
    {
        using var h = new ModeRunnerHarness(Modes);
        using var d = new Dir();
        d.Add("a"); d.Add("b");
        h.Client.Script = [
            ScriptedChatClient.Throw(new InvalidOperationException($"검토한 글에 '{AgentRunner.QuotaFailurePrefix}'가 있음")),
            ScriptedChatClient.Reply("""{"findings":[],"needsInfo":[]}"""),
        ];

        var (code, output, err) = await Cli(h, "run", "all", "--dir", d.Root, "--yes");

        Assert.Equal(1, code);
        Assert.Equal(2, h.Client.Calls);
        Assert.Contains("[a] 실행 실패", err);
        Assert.DoesNotContain("[Quota]", err);
        Assert.Contains("m: 호출 2번", output); // 실행 계획은 달러가 아니라 호출 수
    }
}
