using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using HB.Chat;

namespace HB.Chat.Tests;

/// <summary>
/// Codex 지휘자 실행기(<see cref="CodexConductor"/>): 새 스레드 · 이어 가기 인자, 섞임 검사, 승인 동시성, 중지 순서, 기동 상한 · EOF · 깨진 줄.
/// 진짜 codex 대신 메모리 파이프의 <see cref="FakeAppServer"/>.
/// </summary>
[Collection(nameof(CodexConductorTests))] // 기동 상한(정적 값)을 바꾸는 시험이 있어 차례로
public sealed class CodexConductorTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    /// <summary>시험 호스트: 설정은 그대로 · 켜져야 할 서버는 Expected, 알림은 모으고, 서버 요청은 Answer로.</summary>
    private sealed class Host : ICodexTurnHost
    {
        public HashSet<string> Expected { get; init; } = [];
        public string? Refusal { get; init; }
        public ConcurrentQueue<(string Method, JsonObject P)> Notes { get; } = new();
        public Func<string, JsonObject, CancellationToken, Task<JsonNode>> Answer { get; set; } =
            (m, _, _) => Task.FromResult<JsonNode>(CodexConductor.DeclineFor(m)!);
        public JsonObject? Seen;

        public (JsonObject? Config, IReadOnlySet<string> Expected, string? Refusal) ShapeConfig(JsonObject effective)
        {
            Seen = effective;
            return (new JsonObject { ["web_search"] = "live" }, Expected, Refusal);
        }

        public ConcurrentQueue<string> Started { get; } = new();
        public void OnTurnStarted(string threadId) => Started.Enqueue(threadId);
        public void OnNotification(string method, JsonObject p) => Notes.Enqueue((method, p));
        public Task<JsonNode> OnServerRequestAsync(string method, JsonObject p, CancellationToken ct) => Answer(method, p, ct);
    }

    private static CodexTurnSpec Spec(string? thread = null, PermissionLevel level = PermissionLevel.Command)
    {
        var (policy, sandbox) = CodexPolicy.ThreadSettings(level);
        return new CodexTurnSpec(@"C:\ws", "gpt-test", "high", policy, sandbox, thread, "방 규칙", "안녕", CodexPolicy.Overrides, new Dictionary<string, string> { ["K"] = "v" });
    }

    private static (CodexProcessStarter Start, Func<FakeAppServer> Server) Fake(Action<FakeAppServer> setup)
    {
        FakeAppServer? made = null;
        return ((args, cwd, env) =>
        {
            made = new FakeAppServer(args, env);
            setup(made);
            return made;
        }, () => made!);
    }

    [Fact]
    public async Task NewThread_SendsLevelParamsAndRules_DeliversAndReturnsThread()
    {
        var (start, server) = Fake(s => s.OnTurn = async f =>
        {
            await f.NotifyAsync("item/agentMessage/delta", new JsonObject { ["delta"] = "안", ["itemId"] = "m1" });
            await f.AgentMessageAsync("m1", "안녕하세요");
            await f.CompleteTurnAsync();
        });
        var host = new Host();
        var outcome = await CodexConductor.RunAsync(Spec(), host, start, CancellationToken.None).WaitAsync(Wait);

        Assert.True(outcome.Result.Ok, outcome.Result.Error);
        Assert.Equal("안녕하세요", outcome.Result.Text);
        Assert.Equal("th-new", outcome.ThreadId);
        Assert.True(outcome.Delivered);
        var s = server();
        // 기동 인자: 기능 끄기 8개 + 덮는 값 -c
        Assert.Equal("app-server", s.Args[0]);
        foreach (var feature in CodexConductor.DisabledFeatures)
            Assert.Contains(s.Args.Select((a, i) => (a, i)), p => p.a == feature && s.Args[p.i - 1] == "--disable");
        foreach (var o in CodexPolicy.Overrides)
            Assert.Contains(s.Args.Select((a, i) => (a, i)), p => p.a == o && s.Args[p.i - 1] == "-c");
        Assert.Equal("v", s.Env["K"]);
        var methods = s.Received.Select(m => (string?)m["method"]).OfType<string>().ToList();
        Assert.Equal(new[] { "initialize", "initialized", "config/read", "thread/start", "mcpServerStatus/list", "hooks/list", "turn/start" }, methods.Take(7));
        Assert.True((bool?)s.Requests("config/read").Single()["params"]!["includeLayers"]);
        // 섞임 검사는 이 스레드의 상태로 (threadId 없으면 사용자 설정 그대로의 상태가 온다)
        Assert.Equal("th-new", (string?)s.Requests("mcpServerStatus/list").Single()["params"]!["threadId"]);
        Assert.Equal("th-new", (string?)s.Requests("hooks/list").Single()["params"]!["threadId"]);
        var started = s.Requests("thread/start").Single()["params"]!;
        Assert.Equal("untrusted", (string?)started["approvalPolicy"]);
        Assert.Equal("workspace-write", (string?)started["sandbox"]);
        Assert.Equal("user", (string?)started["approvalsReviewer"]);
        Assert.Equal("방 규칙", (string?)started["developerInstructions"]);
        Assert.Equal("live", (string?)started["config"]!["web_search"]);
        var turn = s.Requests("turn/start").Single()["params"]!;
        Assert.Equal("안녕", (string?)turn["input"]![0]!["text"]);
        Assert.Equal("high", (string?)turn["effort"]);
        Assert.Contains(host.Notes, n => n.Method == "item/agentMessage/delta");
        Assert.True(s.InputClosed); // 끝나면 stdin을 닫는다
    }

    [Fact]
    public async Task Resume_ExcludesTurns_NoInstructions_AppLevelHasNoSandbox()
    {
        var (start, server) = Fake(s => s.OnTurn = f => f.CompleteTurnAsync());
        var outcome = await CodexConductor.RunAsync(Spec("th-old", PermissionLevel.App), new Host(), start, CancellationToken.None).WaitAsync(Wait);
        Assert.True(outcome.Result.Ok, outcome.Result.Error);
        Assert.Equal("th-old", outcome.ThreadId);
        var resumed = server().Requests("thread/resume").Single()["params"]!;
        Assert.Equal("th-old", (string?)resumed["threadId"]);
        Assert.True((bool?)resumed["excludeTurns"]);
        Assert.Null(resumed["developerInstructions"]);
        Assert.Null(resumed["sandbox"]);
        Assert.Equal("on-request", (string?)resumed["approvalPolicy"]);
        Assert.Empty(server().Requests("thread/start"));
    }

    [Fact]
    public async Task ResumeError_ReturnsResumeErrorWithoutTurn()
    {
        var (start, server) = Fake(s => s.Errors["thread/resume"] = "no rollout found for thread id th-old");
        var outcome = await CodexConductor.RunAsync(Spec("th-old"), new Host(), start, CancellationToken.None).WaitAsync(Wait);
        Assert.False(outcome.Result.Ok);
        Assert.True(outcome.Result.NotStarted);
        Assert.Contains("no rollout", outcome.ResumeError);
        Assert.False(outcome.Delivered);
        Assert.Empty(server().Requests("turn/start"));
    }

    [Theory]
    [InlineData("server")]
    [InlineData("hook")]
    [InlineData("refusal")]
    public async Task MixingCheck_StopsBeforeTurn_DoesNotKeepNewThread(string kind)
    {
        var (start, server) = Fake(s =>
        {
            // 둘째 페이지에만 있는 켜진 서버 (C-02) · 끈 서버는 disabled로 나온다
            s.StatusPages = kind == "server"
                ? [new JsonArray(new JsonObject { ["name"] = "hb-chat", ["runtimeStatus"] = "connected" }, new JsonObject { ["name"] = "aimem", ["runtimeStatus"] = "disabled" }),
                   new JsonArray(new JsonObject { ["name"] = "blender", ["runtimeStatus"] = "connected" })]
                : [];
            if (kind == "hook") s.Hooks = [new JsonObject { ["cwd"] = "C:/ws", ["hooks"] = new JsonArray(new JsonObject { ["event"] = "PreToolUse" }) }];
        });
        var host = new Host { Expected = ["hb-chat"], Refusal = kind == "refusal" ? "profile 섞임" : null };
        var outcome = await CodexConductor.RunAsync(Spec(), host, start, CancellationToken.None).WaitAsync(Wait);
        Assert.False(outcome.Result.Ok);
        Assert.True(outcome.Result.NotStarted);
        Assert.Null(outcome.ThreadId);
        Assert.False(outcome.Delivered);
        Assert.Empty(server().Requests("turn/start"));
        Assert.Contains(kind switch { "server" => "blender", "hook" => "PreToolUse", _ => "profile 섞임" }, outcome.Result.Error);
        if (kind == "server") Assert.DoesNotContain("aimem", outcome.Result.Error);
    }

    [Fact]
    public async Task OverlappingApprovals_ReadingContinues_AnswersMatchIds()
    {
        var release = new TaskCompletionSource();
        JsonObject? first = null, second = null;
        var (start, server) = Fake(s => s.OnTurn = async f =>
        {
            var a = f.RequestAsync("a", "item/commandExecution/requestApproval", new JsonObject { ["command"] = "first" });
            var b = f.RequestAsync("b", "item/commandExecution/requestApproval", new JsonObject { ["command"] = "second" });
            // 첫 카드가 답을 기다리는 동안에도 알림은 처리된다
            await f.NotifyAsync("item/agentMessage/delta", new JsonObject { ["delta"] = "중간", ["itemId"] = "m" });
            second = await b;
            release.SetResult();
            first = await a;
            await f.CompleteTurnAsync();
        });
        var host = new Host();
        host.Answer = async (m, p, ct) =>
        {
            if ((string?)p["command"] == "first")
            {
                await release.Task.WaitAsync(ct);
                return new JsonObject { ["decision"] = "decline" };
            }
            return new JsonObject { ["decision"] = "accept" };
        };
        var outcome = await CodexConductor.RunAsync(Spec(), host, start, CancellationToken.None).WaitAsync(Wait);
        Assert.True(outcome.Result.Ok, outcome.Result.Error);
        Assert.Equal("accept", (string?)second!["result"]!["decision"]);
        Assert.Equal("decline", (string?)first!["result"]!["decision"]);
        Assert.Contains(host.Notes, n => n.Method == "item/agentMessage/delta");
    }

    [Fact]
    public async Task UnknownServerRequest_GetsMethodNotFound_WithoutAskingHost()
    {
        JsonObject? answer = null;
        var asked = false;
        var (start, _) = Fake(s => s.OnTurn = async f =>
        {
            answer = await f.RequestAsync("x", "account/chatgptAuthTokens/refresh", []);
            await f.CompleteTurnAsync();
        });
        var host = new Host { Answer = (m, _, _) => { asked = true; return Task.FromResult<JsonNode>(new JsonObject()); } };
        await CodexConductor.RunAsync(Spec(), host, start, CancellationToken.None).WaitAsync(Wait);
        Assert.Equal(-32601, (int?)answer!["error"]!["code"]);
        Assert.False(asked);
    }

    [Fact]
    public async Task Stop_WhileCardWaits_DeclinesPending_InterruptsAndCleansUp()
    {
        var waiting = new TaskCompletionSource();
        var answered = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (start, server) = Fake(s => s.OnTurn = async f =>
        {
            await f.NotifyAsync("item/agentMessage/delta", new JsonObject { ["delta"] = "쓰다 만", ["itemId"] = "m" });
            answered.TrySetResult(await f.RequestAsync("e1", "mcpServer/elicitation/request", new JsonObject { ["serverName"] = "hb-chat" }));
        });
        var host = new Host();
        host.Answer = async (m, p, ct) =>
        {
            waiting.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct); // 카드 대기 — 중지되면 취소된다
            return new JsonObject { ["action"] = "accept" };
        };
        using var stop = new CancellationTokenSource();
        var run = CodexConductor.RunAsync(Spec(), host, start, stop.Token);
        await waiting.Task.WaitAsync(Wait);
        stop.Cancel();
        var outcome = await run.WaitAsync(Wait);

        Assert.True(outcome.Result.Cancelled);
        Assert.True(outcome.Delivered);
        var answer = await answered.Task.WaitAsync(Wait); // 답을 받는 쪽은 따로 돈다 — 기다려서 본다
        Assert.Equal("decline", (string?)answer["result"]!["action"]); // 답 없이 두지 않는다
        var s = server();
        var interrupt = s.Requests("turn/interrupt").Single()["params"]!;
        Assert.Equal("tu-1", (string?)interrupt["turnId"]);
        // 거절 답이 interrupt보다 먼저 (순서 고정)
        var order = s.Received.Select(m => (string?)m["method"] ?? ((string?)m["id"]?.ToString() == "e1" ? "answer" : "?")).ToList();
        Assert.True(order.IndexOf("answer") < order.IndexOf("turn/interrupt"));
    }

    [Fact]
    public async Task Stop_BeforeTurnStart_NoInterrupt_NotStarted()
    {
        var (start, server) = Fake(s => s.Hold.Add("hooks/list")); // 스레드 준비 중에 멈춤
        using var stop = new CancellationTokenSource();
        var run = CodexConductor.RunAsync(Spec(), new Host(), start, stop.Token); // 띄우기는 첫 await 전에 돈다
        await server().HeldSeen.Task.WaitAsync(Wait);
        stop.Cancel();
        var outcome = await run.WaitAsync(Wait);
        Assert.True(outcome.Result.Cancelled);
        Assert.True(outcome.Result.NotStarted);
        Assert.False(outcome.Delivered);
        Assert.Null(outcome.ThreadId);
        Assert.Empty(server().Requests("turn/start"));
        Assert.Empty(server().Requests("turn/interrupt"));
    }

    /// <summary>turn/start를 보낸 뒤 응답 전에 멈춤: 응답을 기다려 그 턴을 멈추고, 전달된 것으로 친다 (Codex는 이미 턴을 시작했다).</summary>
    [Fact]
    public async Task Stop_AfterTurnStartSent_WaitsForAnswer_ThenInterrupts()
    {
        var (start, server) = Fake(s => s.Hold.Add("turn/start"));
        using var stop = new CancellationTokenSource();
        var host = new Host();
        var run = CodexConductor.RunAsync(Spec(), host, start, stop.Token);
        await server().HeldSeen.Task.WaitAsync(Wait);
        Assert.Empty(host.Started);
        stop.Cancel();
        await server().ReleaseAsync("turn/start");
        var outcome = await run.WaitAsync(Wait);
        Assert.True(outcome.Result.Cancelled);
        Assert.False(outcome.Result.NotStarted);
        Assert.True(outcome.Delivered);
        Assert.Equal("th-new", outcome.ThreadId);
        Assert.Equal("tu-1", (string?)server().Requests("turn/interrupt").Single()["params"]!["turnId"]);
        Assert.Equal(["th-new"], host.Started);
    }

    /// <summary>끝내 응답이 없으면 전달됐을 수 있는 것으로 보고 스레드를 남긴다. 턴 번호를 몰라 멈춤 요청은 보내지 못한다.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // 기다리는 사이 프로세스가 끝남
    public async Task Stop_AfterTurnStartSent_NoAnswer_KeepsThread(bool dies)
    {
        var (start, server) = Fake(s => s.Hold.Add("turn/start"));
        using var stop = new CancellationTokenSource();
        var host = new Host();
        var run = CodexConductor.RunAsync(Spec(), host, start, stop.Token);
        await server().HeldSeen.Task.WaitAsync(Wait);
        stop.Cancel();
        if (dies) server().Die();
        var outcome = await run.WaitAsync(Wait);
        Assert.True(outcome.Result.Cancelled);
        Assert.False(outcome.Result.NotStarted);
        Assert.True(outcome.Delivered);
        Assert.Equal("th-new", outcome.ThreadId);
        Assert.Empty(server().Requests("turn/interrupt"));
        Assert.Empty(host.Started); // 받았는지 모른다
    }

    [Fact]
    public async Task StartupLimit_NoAnswer_Fails()
    {
        var before = CodexConductor.StartupLimit;
        CodexConductor.StartupLimit = TimeSpan.FromMilliseconds(500);
        try
        {
            var (start, server) = Fake(s => s.Silent = true);
            var outcome = await CodexConductor.RunAsync(Spec(), new Host(), start, CancellationToken.None).WaitAsync(Wait);
            Assert.False(outcome.Result.Ok);
            Assert.False(outcome.Result.Cancelled);
            Assert.True(outcome.Result.NotStarted);
            Assert.Contains("응답하지 않았습니다", outcome.Result.Error);
        }
        finally { CodexConductor.StartupLimit = before; }
    }

    [Theory]
    [InlineData("eof")]
    [InlineData("broken")]
    [InlineData("long")]
    public async Task ProcessEndsOrBadLine_FailsWithoutHanging(string kind)
    {
        var (start, _) = Fake(s => s.OnTurn = async f =>
        {
            switch (kind)
            {
                case "eof": f.Die(); break;
                case "broken": await f.SendRawAsync("{not json"); break;
                default: await f.SendRawAsync(new string('x', ClaudeRunner.MaxLineChars + 1)); break;
            }
        });
        var outcome = await CodexConductor.RunAsync(Spec(), new Host(), start, CancellationToken.None).WaitAsync(Wait);
        Assert.False(outcome.Result.Ok);
        Assert.False(outcome.Result.Cancelled);
        Assert.True(outcome.Delivered);
        Assert.Contains(kind switch { "eof" => "끝났습니다", "broken" => "읽을 수 없는", _ => "너무 긴" }, outcome.Result.Error);
    }

    [Fact]
    public async Task FailedTurn_CarriesTurnError()
    {
        var (start, _) = Fake(s => s.OnTurn = f => f.CompleteTurnAsync("failed", error: "usage limit"));
        var outcome = await CodexConductor.RunAsync(Spec(), new Host(), start, CancellationToken.None).WaitAsync(Wait);
        Assert.False(outcome.Result.Ok);
        Assert.Equal("usage limit", outcome.Result.Error);
        Assert.True(outcome.Delivered);
    }

    [Theory]
    [InlineData("config/read")]
    [InlineData("mcpServerStatus/list")]
    [InlineData("hooks/list")]
    public async Task OddResponseShape_RefusesBeforeTurn(string method)
    {
        var (start, server) = Fake(s => s.Respond = (m, _) => m == method ? new JsonObject { ["other"] = 1 } : null);
        var outcome = await CodexConductor.RunAsync(Spec(), new Host(), start, CancellationToken.None).WaitAsync(Wait);
        Assert.False(outcome.Result.Ok);
        Assert.True(outcome.Result.NotStarted);
        Assert.Contains("모양", outcome.Result.Error);
        Assert.Empty(server().Requests("turn/start"));
    }

    [Fact]
    public async Task WrongValueType_FailsInsteadOfThrowing()
    {
        var (start, server) = Fake(s => s.StatusPages = [new JsonArray(new JsonObject { ["name"] = 5, ["runtimeStatus"] = "running" })]);
        var outcome = await CodexConductor.RunAsync(Spec(), new Host(), start, CancellationToken.None).WaitAsync(Wait);
        Assert.False(outcome.Result.Ok);
        Assert.True(outcome.Result.NotStarted);
        Assert.Contains("모양을 읽지 못했습니다", outcome.Result.Error);
        Assert.Empty(server().Requests("turn/start"));
    }

    /// <summary>stdin을 읽지 않는 app-server — 쓰기가 끝나지 않는다 (끝내기 전까지).</summary>
    private sealed class JammedProcess : ICodexProcess
    {
        private readonly CancellationTokenSource _killed = new();
        private readonly System.IO.Pipelines.Pipe _out = new();

        public JammedProcess()
        {
            Input = new JamWriter(_killed.Token);
            Output = new StreamReader(_out.Reader.AsStream());
        }

        public bool Killed => _killed.IsCancellationRequested;
        public TextWriter Input { get; }
        public TextReader Output { get; }
        public Task<string> ErrorTail => Task.FromResult("");
        public void CloseInput() { }
        public Task<bool> WaitExitAsync(TimeSpan timeout) => Task.FromResult(Killed);

        public void Kill()
        {
            _killed.Cancel();
            _out.Writer.Complete();
        }

        public void Dispose() => Kill();

        private sealed class JamWriter(CancellationToken killed) : TextWriter
        {
            public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
            public override Task WriteAsync(string? value) => Task.Delay(Timeout.Infinite, killed);
            public override Task FlushAsync() => Task.CompletedTask;
        }
    }

    [Fact]
    public async Task JammedInput_KillsAndFails()
    {
        var before = CodexConductor.WriteLimit;
        CodexConductor.WriteLimit = TimeSpan.FromMilliseconds(300);
        try
        {
            var proc = new JammedProcess();
            var outcome = await CodexConductor.RunAsync(Spec(), new Host(), (_, _, _) => proc, CancellationToken.None).WaitAsync(Wait);
            Assert.False(outcome.Result.Ok);
            Assert.True(outcome.Result.NotStarted);
            Assert.True(proc.Killed);
        }
        finally { CodexConductor.WriteLimit = before; }
    }
}
