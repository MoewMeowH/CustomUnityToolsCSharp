using System.Text.Json.Nodes;
using System.Threading.Channels;
using HB.Chat;
using HB.Orchestration.Shared;
using Microsoft.Extensions.Options;

namespace HB.Chat.Tests;

/// <summary>
/// Codex 지휘자 방 끝까지: 방 → RoomHub → CodexConductor → 가짜 app-server(<see cref="FakeAppServer"/>).
/// 대화 기록 · 스레드 · 토큰 · 명령 카드 · 단계 내림 · 편집 판정 · MCP 도구 판정 · 중지 · 섞임 거절.
/// </summary>
[Collection(nameof(CodexConductorTests))] // 실행기의 기동 상한(정적 값)을 바꾸는 시험과 겹치지 않게
public sealed class CodexRoomTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-codexroom-" + Guid.NewGuid().ToString("N"));
    private readonly string _ws;
    private readonly ChatOptions _options;
    private readonly RoomStore _store;
    private readonly RoomHub _hub;
    private readonly ChatTranscripts _transcripts;
    private readonly List<FakeAppServer> _servers = [];

    /// <summary>다음에 띄울 가짜 서버를 꾸민다.</summary>
    private Action<FakeAppServer> _setup = _ => { };

    public CodexRoomTests()
    {
        _ws = Path.Combine(_dir, "ws");
        Directory.CreateDirectory(_ws);
        Directory.CreateDirectory(Path.Combine(_dir, "projects"));
        File.WriteAllText(Path.Combine(_ws, ".mcp.json"), """{"mcpServers":{"hb-orchestration":{"command":"dotnet","args":["x.dll"]}}}""");
        _options = new ChatOptions
        {
            DataDir = Path.Combine(_dir, "data"),
            ClaudeProjectsDir = Path.Combine(_dir, "projects"),
            Workspaces = new(StringComparer.OrdinalIgnoreCase) { ["ws"] = _ws },
            CodexHome = Path.Combine(_dir, "codexhome"),
            ApprovalTimeoutSeconds = 20,
        };
        _store = new RoomStore(Path.Combine(_dir, "data", "rooms.json"));
        _transcripts = new ChatTranscripts(() => Path.Combine(_dir, "projects"), () => _options.DataFolder);
        _hub = NewHub();
        new CodexSettings(() => _options.DataFolder, _options.WorkspacePath).Save(["ws"]);
    }

    private RoomHub NewHub(Terminals? terminals = null) =>
        new(_store, _transcripts, Options.Create(_options))
        {
            Terminals = terminals,
            SelfUrl = () => terminals is null ? null : "http://127.0.0.1:1",
            Log = new ApprovalLog(() => _options.DataFolder),
            Queues = new RoomQueues(() => _options.DataFolder),
            CodexAppServerFactory = (args, cwd, env) =>
            {
                var s = new FakeAppServer(args, env);
                _setup(s);
                lock (_servers) _servers.Add(s);
                return s;
            },
        };

    public void Dispose()
    {
        _hub.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private Room CodexRoom(PermissionLevel level = PermissionLevel.Command) =>
        _store.Create("ws", level, "gpt-test", null, effort: "medium", shape: r => r with { Engine = RoomEngines.Codex });

    private FakeAppServer Last()
    {
        lock (_servers) return _servers[^1];
    }

    private static async Task<List<LiveEvent>> Until(Channel<LiveEvent> ch, Func<LiveEvent, bool> last)
    {
        var seen = new List<LiveEvent>();
        using var cts = new CancellationTokenSource(Wait);
        try
        {
            await foreach (var ev in ch.Reader.ReadAllAsync(cts.Token))
            {
                if (ev.Kind is "rooms" or "face") continue;
                seen.Add(ev);
                if (last(ev)) break;
            }
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("기다리던 알림이 오지 않음. 본 알림: " + string.Join(", ", seen.Select(e => e.Kind + (e.Text is { } t ? "(" + t[..Math.Min(60, t.Length)] + ")" : ""))));
        }
        return seen;
    }

    private async Task<LiveEvent> RunToEnd(Room room, string text, Channel<LiveEvent>? ch = null)
    {
        ch ??= _hub.Subscribe(room.Id);
        Assert.Null(_hub.Send(room.Id, text));
        return (await Until(ch, e => e.Kind == "idle")).Single(e => e.Kind == "end");
    }

    private List<ChatEntry> Chat(Room room) => _transcripts.Read(room.SessionId)?.Entries.ToList() ?? [];

    private static JsonObject Elicit(string server, string tool, JsonObject? args = null) => new()
    {
        ["serverName"] = server,
        ["threadId"] = "th",
        ["turnId"] = "tu-1",
        ["message"] = "도구 승인",
        ["mode"] = "form",
        ["_meta"] = new JsonObject { ["codex_approval_kind"] = "mcp_tool_call", ["tool_name"] = tool, ["tool_params"] = args ?? [] },
    };

    /// <summary>대화 기록에 적은 말은 답이 끝나기 전에 앱이 꺼져도 "보내지 못한 말"이 되지 않는다.</summary>
    [Fact]
    public async Task Turn_LoggedPrompt_LeavesQueueFileBeforeAnswer()
    {
        var room = CodexRoom();
        bool? left = null;
        _setup = s => s.OnTurn = async f =>
        {
            left = File.Exists(Path.Combine(_options.DataFolder, "room-queue", room.Id + ".json"));
            await f.CompleteTurnAsync();
        };
        await RunToEnd(room, "안녕");
        Assert.False(left);
    }

    [Fact]
    public async Task Turn_LogsChat_SavesThreadAndTokens_NextTurnResumes()
    {
        var room = CodexRoom();
        _setup = s => s.OnTurn = async f =>
        {
            await f.NotifyAsync("item/agentMessage/delta", new JsonObject { ["delta"] = "끝", ["itemId"] = "m1" });
            var cmd = new JsonObject { ["type"] = "commandExecution", ["id"] = "c1", ["command"] = "git status", ["cwd"] = "C:/ws" };
            await f.NotifyAsync("item/started", new JsonObject { ["item"] = cmd });
            await f.NotifyAsync("item/completed", new JsonObject { ["item"] = cmd.DeepClone() });
            await f.NotifyAsync("thread/tokenUsage/updated", new JsonObject { ["tokenUsage"] = new JsonObject { ["last"] = new JsonObject { ["inputTokens"] = 10, ["outputTokens"] = 2 }, ["total"] = new JsonObject { ["inputTokens"] = 10 } } });
            await f.NotifyAsync("thread/tokenUsage/updated", new JsonObject { ["tokenUsage"] = new JsonObject { ["last"] = new JsonObject { ["inputTokens"] = 5, ["outputTokens"] = 1 }, ["total"] = new JsonObject { ["inputTokens"] = 15 } } });
            await f.AgentMessageAsync("m1", "끝");
            await f.CompleteTurnAsync();
        };
        var end = await RunToEnd(room, "안녕");
        Assert.True(end.Ok, end.Text);

        var saved = _store.Get(room.Id)!;
        Assert.Equal("th-new", saved.CodexThread);
        Assert.NotNull(saved.RulesHash);
        Assert.Equal(15, saved.CodexInputTokens); // last만 더한다 (total은 스레드 누적)
        Assert.Equal(3, saved.CodexOutputTokens);
        Assert.Null(saved.LastError);
        var chat = Chat(room);
        Assert.Equal(ChatSpeaker.User, chat[0].Speaker);
        Assert.Equal("안녕", chat[0].Text);
        Assert.Equal(ChatSpeaker.Conductor, chat[1].Speaker);
        Assert.Equal("끝", chat[1].Text);
        Assert.Equal([RoomHub.CodexCommandTool], chat[1].Tools);
        // 스레드 인자: 명령 단계 · 모델 · 규칙 · MCP 서버(기본 서버 = 승인 요청 · work_revert 숨김)
        var started = Last().Requests("thread/start").Single()["params"]!;
        Assert.Equal("untrusted", (string?)started["approvalPolicy"]);
        Assert.Equal("gpt-test", (string?)started["model"]);
        Assert.False(string.IsNullOrWhiteSpace((string?)started["developerInstructions"]));
        var orch = started["config"]!["mcp_servers"]!["hb-orchestration"]!;
        Assert.Equal("prompt", (string?)orch["default_tools_approval_mode"]);
        Assert.Equal("work_revert", (string?)orch["disabled_tools"]![0]);
        Assert.Equal("dotnet", (string?)orch["command"]);

        _setup = s => s.OnTurn = async f =>
        {
            await f.AgentMessageAsync("m2", "둘째");
            await f.CompleteTurnAsync();
        };
        end = await RunToEnd(room, "다음");
        Assert.True(end.Ok, end.Text);
        var resumed = Last().Requests("thread/resume").Single()["params"]!;
        Assert.Equal("th-new", (string?)resumed["threadId"]);
        Assert.Null(resumed["developerInstructions"]);
        Assert.Equal(4, Chat(room).Count);
    }

    [Fact]
    public async Task CommandCard_Allow_Accepts()
    {
        var room = CodexRoom();
        var answer = new TaskCompletionSource<JsonObject>();
        _setup = s => s.OnTurn = async f =>
        {
            answer.SetResult(await f.RequestAsync("a1", "item/commandExecution/requestApproval", new JsonObject { ["itemId"] = "c1", ["command"] = "dotnet build", ["cwd"] = _ws }));
            await f.CompleteTurnAsync();
        };
        var ch = _hub.Subscribe(room.Id);
        Assert.Null(_hub.Send(room.Id, "빌드"));
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Equal(RoomHub.CodexCommandTool, card.Tool);
        Assert.Equal("dotnet build", card.Summary);
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        Assert.Equal("accept", (string?)(await answer.Task.WaitAsync(Wait))["result"]!["decision"]);
        await Until(ch, e => e.Kind == "idle");
    }

    [Fact]
    public async Task CommandCard_Deny_Declines()
    {
        var room = CodexRoom();
        var answer = new TaskCompletionSource<JsonObject>();
        _setup = s => s.OnTurn = async f =>
        {
            answer.SetResult(await f.RequestAsync("a1", "item/commandExecution/requestApproval", new JsonObject { ["command"] = "rm x" }));
            await f.CompleteTurnAsync();
        };
        var ch = _hub.Subscribe(room.Id);
        Assert.Null(_hub.Send(room.Id, "지워"));
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Deny, null));
        Assert.Equal("decline", (string?)(await answer.Task.WaitAsync(Wait))["result"]!["decision"]);
        await Until(ch, e => e.Kind == "idle");
    }

    [Fact]
    public async Task LoweredLevel_DeclinesWithoutCard()
    {
        var room = CodexRoom();
        var answer = new TaskCompletionSource<JsonObject>();
        _setup = s => s.OnTurn = async f =>
        {
            _store.Update(room.Id, r => r with { Level = PermissionLevel.Read }); // 턴 도중 내림
            answer.SetResult(await f.RequestAsync("a1", "item/commandExecution/requestApproval", new JsonObject { ["command"] = "dir" }));
            await f.CompleteTurnAsync();
        };
        var ch = _hub.Subscribe(room.Id);
        Assert.Null(_hub.Send(room.Id, "목록"));
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.Equal("decline", (string?)(await answer.Task.WaitAsync(Wait))["result"]!["decision"]);
        Assert.DoesNotContain(seen, e => e.Kind == "approval");
    }

    [Fact]
    public async Task FileChange_InsideWorkspaceAccepted_ProtectedDeclined_NoCards()
    {
        var room = CodexRoom();
        JsonObject? inside = null, guarded = null;
        _setup = s => s.OnTurn = async f =>
        {
            async Task<JsonObject> Edit(string id, string path)
            {
                await f.NotifyAsync("item/started", new JsonObject { ["item"] = new JsonObject { ["type"] = "fileChange", ["id"] = id, ["changes"] = new JsonArray(new JsonObject { ["path"] = path, ["kind"] = new JsonObject { ["type"] = "add" } }) } });
                return await f.RequestAsync("r-" + id, "item/fileChange/requestApproval", new JsonObject { ["itemId"] = id });
            }
            inside = await Edit("f1", Path.Combine(_ws, "notes.txt"));
            guarded = await Edit("f2", Path.Combine(_ws, ".claude", "settings.json"));
            await f.CompleteTurnAsync();
        };
        var ch = _hub.Subscribe(room.Id);
        var end = await RunToEnd(room, "고쳐", ch);
        Assert.True(end.Ok, end.Text);
        Assert.Equal("accept", (string?)inside!["result"]!["decision"]);
        Assert.Equal("decline", (string?)guarded!["result"]!["decision"]);
    }

    [Fact]
    public async Task FileChange_ReadLevel_Declined()
    {
        var room = CodexRoom(PermissionLevel.Read);
        JsonObject? answer = null;
        _setup = s => s.OnTurn = async f =>
        {
            await f.NotifyAsync("item/started", new JsonObject { ["item"] = new JsonObject { ["type"] = "fileChange", ["id"] = "f1", ["changes"] = new JsonArray(new JsonObject { ["path"] = Path.Combine(_ws, "a.txt") }) } });
            answer = await f.RequestAsync("r1", "item/fileChange/requestApproval", new JsonObject { ["itemId"] = "f1" });
            await f.CompleteTurnAsync();
        };
        await RunToEnd(room, "고쳐");
        Assert.Equal("decline", (string?)answer!["result"]!["decision"]);
        var started = Last().Requests("thread/start").Single()["params"]!;
        Assert.Equal("read-only", (string?)started["sandbox"]);
        Assert.Equal("on-request", (string?)started["approvalPolicy"]);
    }

    [Fact]
    public async Task McpTools_OrchestrationAccepted_WorkRevertUnknownServerAndUnknownModeDeclined()
    {
        var room = CodexRoom();
        var answers = new Dictionary<string, JsonObject>();
        _setup = s => s.OnTurn = async f =>
        {
            answers["list"] = await f.RequestAsync("e1", "mcpServer/elicitation/request", Elicit("hb-orchestration", "list_modes"));
            answers["revert"] = await f.RequestAsync("e2", "mcpServer/elicitation/request", Elicit("hb-orchestration", "work_revert"));
            answers["mode"] = await f.RequestAsync("e3", "mcpServer/elicitation/request", Elicit("hb-orchestration", "run_mode", new JsonObject { ["mode"] = "no_such_mode", ["input"] = "x" }));
            answers["other"] = await f.RequestAsync("e4", "mcpServer/elicitation/request", Elicit("someone", "do"));
            answers["input"] = await f.RequestAsync("e5", "item/tool/requestUserInput", new JsonObject { ["questions"] = new JsonArray() });
            await f.CompleteTurnAsync();
        };
        var end = await RunToEnd(room, "도구");
        Assert.True(end.Ok, end.Text);
        Assert.Equal("accept", (string?)answers["list"]["result"]!["action"]);
        Assert.Equal("decline", (string?)answers["revert"]["result"]!["action"]);
        Assert.Equal("decline", (string?)answers["mode"]["result"]!["action"]);
        Assert.Equal("decline", (string?)answers["other"]["result"]!["action"]);
        Assert.Empty(answers["input"]["result"]!["answers"]!.AsObject());
    }

    /// <summary>file_show: 읽기 방에서도 — 작업 폴더 파일은 묻지 않고, 밖 파일은 카드에서 허용한 것만. 비밀 파일은 카드 없이 거절.</summary>
    [Fact]
    public async Task McpTools_FileShow_CardOnlyForOutside()
    {
        string Put(string rel)
        {
            var path = Path.Combine(_dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
            return path;
        }
        using var terminals = new Terminals();
        using var hub = NewHub(terminals);
        var room = CodexRoom(PermissionLevel.Read);
        var (inside, outside, secret) = (Put(@"ws\a.txt"), Put(@"other\b.txt"), Put(@"other\.env"));
        var actions = new List<string?>();
        _setup = s => s.OnTurn = async f =>
        {
            foreach (var (path, i) in new[] { inside, secret, outside, outside }.Select((p, i) => (p, i)))
            {
                var answer = await f.RequestAsync("e" + i, "mcpServer/elicitation/request", Elicit("hb-chat", "file_show", new JsonObject { ["paths"] = new JsonArray(path), ["note"] = "설명" }));
                actions.Add((string?)answer["result"]!["action"]);
            }
            await f.CompleteTurnAsync();
        };
        var ch = hub.Subscribe(room.Id);
        Assert.Null(hub.Send(room.Id, "보여 줘"));
        foreach (var choice in new[] { ApprovalChoice.Allow, ApprovalChoice.Deny })
        {
            var card = (await Until(ch, e => e.Kind is "approval" or "idle")).Last().Approval!;
            Assert.Equal(("파일 보여주기", $"{outside} (1B)"), (card.Tool, card.Summary));
            Assert.Null(hub.Decide(room.Id, card.Id, choice, null));
        }
        var end = (await Until(ch, e => e.Kind == "idle")).Single(e => e.Kind == "end");
        Assert.True(end.Ok, end.Text);
        Assert.Equal(["accept", "decline", "accept", "decline"], actions);
    }

    /// <summary>카드를 허용했어도 그 사이 권한을 내렸으면 거절하고, 허용한 표도 거둔다 — 남으면 같은 파일을 카드 없이 보일 수 있다.</summary>
    [Fact]
    public async Task McpTools_FileShow_LoweredWhileAsking_DropsApproval()
    {
        var outside = Path.Combine(_dir, "b.txt");
        File.WriteAllText(outside, "x");
        using var terminals = new Terminals();
        using var hub = NewHub(terminals);
        var room = CodexRoom();
        string? action = null;
        bool? left = null;
        _setup = s => s.OnTurn = async f =>
        {
            var answer = await f.RequestAsync("e1", "mcpServer/elicitation/request", Elicit("hb-chat", "file_show", new JsonObject { ["paths"] = new JsonArray(outside) }));
            action = (string?)answer["result"]!["action"];
            left = FileTools.TakeApproval(terminals.Tokens, room.Id, [new ShownFiles.Source(outside, 1, Ask: true)]);
            await f.CompleteTurnAsync();
        };
        var ch = hub.Subscribe(room.Id);
        Assert.Null(hub.Send(room.Id, "보여 줘"));
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        _store.Update(room.Id, r => r with { Level = PermissionLevel.Read });
        Assert.Null(hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        await Until(ch, e => e.Kind == "idle");
        Assert.Equal(("decline", (bool?)false), (action, left));
    }

    /// <summary>
    /// 같은 명령이 같은 오류로 3번 → 알림 한 번 (방 기록 줄 + 진행 칸). 사이에 앱이 거절한 MCP 호출(실패로 끝남)은 세지도 끊지도 않고,
    /// 파일 고침 성공은 연속을 끊는다.
    /// </summary>
    [Fact]
    public async Task RepeatFailures_CommandAlertsOnce_DeclinedMcpSkipped_FileChangeResets()
    {
        var room = CodexRoom();
        _setup = s => s.OnTurn = async f =>
        {
            async Task Fail(string id) => await f.NotifyAsync("item/completed", new JsonObject
            {
                ["item"] = new JsonObject { ["type"] = "commandExecution", ["id"] = id, ["command"] = "dotnet test", ["cwd"] = "C:/ws", ["status"] = "failed", ["exitCode"] = 1, ["aggregatedOutput"] = "build failed (12ms)" },
            });
            async Task DeclinedMcp(string id)
            {
                await f.RequestAsync("e" + id, "mcpServer/elicitation/request", Elicit("hb-orchestration", "work_revert", new JsonObject { ["runId"] = "r1" }));
                await f.NotifyAsync("item/completed", new JsonObject
                {
                    ["item"] = new JsonObject { ["type"] = "mcpToolCall", ["id"] = id, ["server"] = "hb-orchestration", ["tool"] = "work_revert", ["status"] = "failed", ["arguments"] = new JsonObject { ["runId"] = "r1" }, ["error"] = new JsonObject { ["message"] = "user rejected" } },
                });
            }
            await Fail("a1");
            await f.NotifyAsync("item/completed", new JsonObject { ["item"] = new JsonObject { ["type"] = "fileChange", ["id"] = "fc", ["status"] = "completed", ["changes"] = new JsonArray() } });
            await Fail("a2");
            await DeclinedMcp("m1");
            await Fail("a3");
            await DeclinedMcp("m2");
            await DeclinedMcp("m3");
            await Fail("a4"); // a2 · a3 · a4 — 셋째
            await Fail("a5");
            await f.AgentMessageAsync("m", "끝");
            await f.CompleteTurnAsync();
        };
        var ch = _hub.Subscribe(room.Id);
        Assert.Null(_hub.Send(room.Id, "테스트"));
        var events = await Until(ch, e => e.Kind == "idle");
        var repeat = Assert.Single(events, e => e.Kind == "repeat");
        Assert.True(repeat.Logged);
        Assert.StartsWith($"{RoomHub.CodexCommandTool} dotnet test — 같은 호출이 같은 오류로 3번 연속 실패했어요", repeat.Text);
        Assert.Single(File.ReadAllLines(Path.Combine(_options.DataFolder, "approvals.jsonl")), l => l.Contains(RoomNotes.RepeatFailureTool, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stop_LogsPartialAsStopped_KeepsThread()
    {
        var room = CodexRoom();
        var writing = new TaskCompletionSource();
        _setup = s => s.OnTurn = async f =>
        {
            await f.NotifyAsync("item/agentMessage/delta", new JsonObject { ["delta"] = "쓰다 만 답", ["itemId"] = "m1" });
            writing.SetResult();
        };
        var ch = _hub.Subscribe(room.Id);
        Assert.Null(_hub.Send(room.Id, "길게"));
        await writing.Task.WaitAsync(Wait);
        await Until(ch, e => e.Kind == "partial" || e.Text?.Contains("쓰다 만") == true);
        _hub.Stop(room.Id);
        await Until(ch, e => e.Kind == "idle");
        Assert.Single(Last().Requests("turn/interrupt"));
        var chat = Chat(room);
        Assert.Equal("쓰다 만 답\n\n(중지됨)", chat[^1].Text);
        Assert.Equal("th-new", _store.Get(room.Id)!.CodexThread); // 입력은 스레드에 들어갔다
    }

    /// <summary>바뀐 규칙을 붙인 말에 Codex가 답하기 전에 멈춤: 받았는지 모르므로 스레드는 두고, 규칙은 다음 말에 다시 붙인다.</summary>
    [Fact]
    public async Task Stop_BeforeTurnStartAnswer_ResendsChangedRules()
    {
        var room = CodexRoom();
        _setup = s => s.OnTurn = f => f.CompleteTurnAsync();
        await RunToEnd(room, "하나");
        _store.Update(room.Id, r => r with { RulesHash = "old" });
        _setup = s => s.Hold.Add("turn/start");
        var ch = _hub.Subscribe(room.Id);
        Assert.Null(_hub.Send(room.Id, "둘"));
        await Until(ch, e => e.Kind == "start");
        for (var i = 0; i < 400 && _servers.Count < 2; i++) await Task.Delay(50);
        await Last().HeldSeen.Task.WaitAsync(Wait);
        _hub.Stop(room.Id);
        await Until(ch, e => e.Kind == "idle");
        Assert.Equal("th-new", _store.Get(room.Id)!.CodexThread);
        Assert.Equal("old", _store.Get(room.Id)!.RulesHash);

        _setup = s => s.OnTurn = f => f.CompleteTurnAsync();
        await RunToEnd(room, "셋", ch);
        Assert.NotEqual("old", _store.Get(room.Id)!.RulesHash);
    }

    /// <summary>이어 가는 스레드를 열면 Codex가 앞 턴의 사용량을 그 턴 번호로 한 번 더 알린다 — 이번 턴 몫에 더하지 않는다.</summary>
    [Fact]
    public async Task ResumeRepeatsLastTurnTokens_NotCountedAgain()
    {
        static JsonObject Usage(string turn, long input, long output) => new()
        {
            ["threadId"] = "th",
            ["turnId"] = turn,
            ["tokenUsage"] = new JsonObject { ["last"] = new JsonObject { ["inputTokens"] = input, ["outputTokens"] = output } },
        };
        var room = CodexRoom();
        _setup = s => s.OnTurn = async f =>
        {
            await f.NotifyAsync("thread/tokenUsage/updated", Usage("tu-1", 100, 10));
            await f.CompleteTurnAsync();
        };
        await RunToEnd(room, "하나");
        _setup = s =>
        {
            s.Respond = (method, p) =>
            {
                // thread/resume 응답 뒤, turn/start 전
                if (method == "mcpServerStatus/list") _ = s.NotifyAsync("thread/tokenUsage/updated", Usage("tu-0", 100, 10));
                return null;
            };
            s.OnTurn = async f =>
            {
                await f.NotifyAsync("thread/tokenUsage/updated", Usage("tu-1", 120, 5));
                await f.CompleteTurnAsync();
            };
        };
        await RunToEnd(room, "둘");
        Assert.Single(Last().Requests("thread/resume"));
        Assert.Equal(220, _store.Get(room.Id)!.CodexInputTokens);
        Assert.Equal(15, _store.Get(room.Id)!.CodexOutputTokens);
    }

    /// <summary>앱을 끄느라 끊긴 턴: "실행 중" 표시가 남고(스레드 · 토큰은 저장), 다시 켠 뒤 다음 말에 알린다. 사용자 중지에는 알리지 않는다.</summary>
    [Fact]
    public async Task AppClosedMidTurn_KeepsRunMark_NextMessageSaysSo()
    {
        var room = CodexRoom();
        var writing = new TaskCompletionSource();
        _setup = s => s.OnTurn = async f =>
        {
            await f.NotifyAsync("thread/tokenUsage/updated", new JsonObject { ["tokenUsage"] = new JsonObject { ["last"] = new JsonObject { ["inputTokens"] = 7, ["outputTokens"] = 1 } } });
            await f.NotifyAsync("item/agentMessage/delta", new JsonObject { ["delta"] = "쓰다 만 답", ["itemId"] = "m1" });
            writing.SetResult();
        };
        var ch = _hub.Subscribe(room.Id);
        Assert.Null(_hub.Send(room.Id, "길게"));
        await writing.Task.WaitAsync(Wait);
        await Until(ch, e => e.Text?.Contains("쓰다 만") == true);
        var during = _store.Get(room.Id)!; // 앱은 끝날 때 도는 턴을 기다리지 않는다 — 스레드는 턴이 시작됐을 때 이미 남아 있어야 한다
        Assert.Equal("th-new", during.CodexThread);
        Assert.NotNull(during.RulesHash);
        _hub.Dispose();
        for (var i = 0; i < 400 && _store.Get(room.Id)!.LastRunAt is null; i++) await Task.Delay(50);
        var saved = _store.Get(room.Id)!;
        Assert.NotNull(saved.RunStartedAt);
        Assert.Equal("th-new", saved.CodexThread);
        Assert.Equal(7, saved.CodexInputTokens);
        Assert.Null(saved.LastError);

        using var hub = NewHub();
        _setup = s => s.OnTurn = f => f.CompleteTurnAsync();
        ch = hub.Subscribe(room.Id);
        Assert.Null(hub.Send(room.Id, "다시"));
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.Contains("앱 종료로 끊겼습니다", seen.Single(e => e.Kind == "notice").Text);
        Assert.Null(_store.Get(room.Id)!.RunStartedAt);
        Assert.Null(hub.Send(room.Id, "또"));
        Assert.DoesNotContain(await Until(ch, e => e.Kind == "idle"), e => e.Kind == "notice");
    }

    /// <summary>이어 가던 스레드를 Codex가 거절: 홈은 읽히는데 세션 폴더가 없으면 잊고 알린다. 홈이 없으면 그대로 둔다.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResumeRefused_NoSessionFolders_ForgetsThreadOnlyWhenHomeReadable(bool home)
    {
        if (home) Directory.CreateDirectory(_options.CodexHomeDir());
        const string thread = "01a1872c-63ab-74e1-a6c9-d572c3ed738d";
        var room = CodexRoom();
        _store.Update(room.Id, r => r with { CodexThread = thread });
        _setup = s => s.Errors["thread/resume"] = "no rollout found for thread id " + thread;
        var end = await RunToEnd(room, "안녕");
        Assert.False(end.Ok);
        Assert.Equal(home, end.Text!.Contains("다음 말부터 새 대화로"));
        Assert.Equal(home ? null : thread, _store.Get(room.Id)!.CodexThread);
    }

    [Fact]
    public async Task MixedUserConfig_RefusesTurn_NotesError_NoThread()
    {
        var room = CodexRoom();
        _setup = s => s.Effective = new JsonObject { ["profile"] = "work" };
        var end = await RunToEnd(room, "안녕");
        Assert.False(end.Ok);
        Assert.Contains("profile", end.Text);
        Assert.Empty(Last().Requests("thread/start"));
        var saved = _store.Get(room.Id)!;
        Assert.Null(saved.CodexThread);
        Assert.Null(saved.RulesHash);
        var chat = Chat(room);
        Assert.Equal("안녕", chat[0].Text);
        Assert.Equal(ChatSpeaker.System, chat[^1].Speaker);
        Assert.Contains("실행 오류", chat[^1].Text);
    }

    [Fact]
    public async Task UserServers_AreDisabled_SameNameOverwritten()
    {
        var room = CodexRoom();
        _setup = s =>
        {
            s.OnTurn = f => f.CompleteTurnAsync();
            s.Effective = new JsonObject
            {
            ["mcp_servers"] = new JsonObject
            {
                ["blender"] = new JsonObject { ["command"] = "uvx", ["env"] = new JsonObject { ["SECRET"] = "s3cr3t" } },
                ["hb-orchestration"] = new JsonObject { ["command"] = "old", ["env_vars"] = new JsonArray("OLD") },
            },
            };
        };
        var end = await RunToEnd(room, "안녕");
        Assert.True(end.Ok, end.Text);
        var config = Last().Requests("thread/start").Single()["params"]!["config"]!;
        Assert.False((bool?)config["mcp_servers"]!["blender"]!["enabled"]);
        Assert.Equal("dotnet", (string?)config["mcp_servers"]!["hb-orchestration"]!["command"]);
        Assert.Empty(config["mcp_servers"]!["hb-orchestration"]!["env_vars"]!.AsArray());
        Assert.DoesNotContain("s3cr3t", config.ToJsonString()); // 실효 설정의 비밀 값을 옮기지 않는다
    }

    [Fact]
    public async Task AppRunMode_AsksWithPlainCard()
    {
        ModeCardTests.WriteServer(Path.Combine(_dir, "srv"), ws: _ws);
        var room = CodexRoom(PermissionLevel.App);
        var answers = new Dictionary<string, JsonObject>();
        var args = new JsonObject { ["mode"] = "design_main", ["input"] = "설계안", ["context"] = new JsonArray(new JsonObject { ["path"] = "src/a.cs", ["startLine"] = 1, ["endLine"] = 9 }) };
        _setup = s => s.OnTurn = async f =>
        {
            answers["allow"] = await f.RequestAsync("e1", "mcpServer/elicitation/request", Elicit("hb-orchestration", "run_mode", args.DeepClone().AsObject()));
            answers["deny"] = await f.RequestAsync("e2", "mcpServer/elicitation/request", Elicit("hb-orchestration", "run_mode", args.DeepClone().AsObject()));
            await f.CompleteTurnAsync();
        };
        var ch = _hub.Subscribe(room.Id);
        Assert.Null(_hub.Send(room.Id, "설계"));
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Equal("mcp__hb-orchestration__run_mode", card.Tool);
        Assert.StartsWith("design_main", card.Summary);
        Assert.Contains("src/a.cs:1-9", card.Summary);
        Assert.Contains("설계안", card.Summary);
        Assert.DoesNotContain("둘째 검토자", card.Summary); // 고를 것이 없는 모드
        Assert.Null(card.Mode); // 입력을 고치는 모델 선택 카드가 아니다
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        var second = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Null(_hub.Decide(room.Id, second.Id, ApprovalChoice.Deny, null));
        await Until(ch, e => e.Kind == "idle");
        Assert.Equal("accept", (string?)answers["allow"]["result"]!["action"]);
        Assert.Equal("decline", (string?)answers["deny"]["result"]!["action"]);
    }

    /// <summary>종류 · 둘째 검토자는 보내는 곳과 양이 달라지는 값이라 카드에 보인다 (고르지 않은 모드에는 안 보임).</summary>
    [Theory]
    [InlineData("perf", true, "종류: perf", "둘째 검토자: 함께 부름 (gemini_main_flash)")]
    [InlineData(null, false, "종류: 기본", "둘째 검토자: 안 부름")]
    public async Task AppRunMode_CardShowsKindAndSecond(string? kind, bool second, string kindLine, string secondLine)
    {
        ModeCardTests.WriteServer(Path.Combine(_dir, "srv"), ws: _ws);
        File.WriteAllText(Path.Combine(_dir, "srv", "modes.json"), ModeCardTests.KindsModes);
        var args = new JsonObject { ["mode"] = "review_main", ["input"] = "x" };
        if (kind is not null) args["kind"] = kind;
        if (second) args["second"] = true;
        var room = CodexRoom(PermissionLevel.App);
        _setup = s => s.OnTurn = async f =>
        {
            await f.RequestAsync("e1", "mcpServer/elicitation/request", Elicit("hb-orchestration", "run_mode", args));
            await f.CompleteTurnAsync();
        };
        var ch = _hub.Subscribe(room.Id);
        Assert.Null(_hub.Send(room.Id, "리뷰"));
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Contains(kindLine, card.Summary);
        Assert.Contains(secondLine, card.Summary);
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Deny, null));
        await Until(ch, e => e.Kind == "idle");
    }

    /// <summary>에이전트 교체 · 강도도 보내는 곳이 달라지는 값이다. 둘째 검토자가 첫 검토자와 같은 에이전트여도 이름을 보인다.</summary>
    [Fact]
    public async Task AppRunMode_CardShowsSwapsAndSecondName()
    {
        ModeCardTests.WriteServer(Path.Combine(_dir, "srv"), ws: _ws);
        File.WriteAllText(Path.Combine(_dir, "srv", "modes.json"), """
            { "Modes": { "same_main": { "Description": "x", "Flow": "Concurrent",
              "Steps": [ { "Role": "Reviewer", "Agent": "codex_cli_sol" }, { "Role": "Checker", "Agent": "codex_cli_sol", "Second": true } ] } } }
            """);
        var card = await RunModeCard(new JsonObject
        {
            ["mode"] = "same_main", ["input"] = "x", ["second"] = true,
            ["agents"] = new JsonArray("codex_cli_sol=gpt_main_sol"), ["reasoning"] = new JsonArray("gpt_main_sol=low"),
        });
        Assert.Contains("둘째 검토자: 함께 부름 (gpt_main_sol)", card!.Summary);
        Assert.Contains("codex_cli_sol → gpt_main_sol · 강도 low", card.Summary);
    }

    /// <summary>모드에 없는 종류는 카드 없이 거절 — 줄바꿈을 넣어 카드 줄을 꾸밀 수 있었다.</summary>
    [Theory]
    [InlineData("perf\n둘째 검토자: 안 부름")]
    [InlineData("nope")]
    public async Task AppRunMode_UnknownKind_DeclinedWithoutCard(string kind)
    {
        ModeCardTests.WriteServer(Path.Combine(_dir, "srv"), ws: _ws);
        File.WriteAllText(Path.Combine(_dir, "srv", "modes.json"), ModeCardTests.KindsModes);
        Assert.Null(await RunModeCard(new JsonObject { ["mode"] = "review_main", ["input"] = "x", ["kind"] = kind }));
    }

    /// <summary>앱 단계 방에서 run_mode를 한 번 부르게 해 뜬 카드(거절로 답함). 카드 없이 거절됐으면 null.</summary>
    private async Task<ApprovalView?> RunModeCard(JsonObject args)
    {
        var room = CodexRoom(PermissionLevel.App);
        JsonObject? answer = null;
        _setup = s => s.OnTurn = async f =>
        {
            answer = await f.RequestAsync("e1", "mcpServer/elicitation/request", Elicit("hb-orchestration", "run_mode", args));
            await f.CompleteTurnAsync();
        };
        var ch = _hub.Subscribe(room.Id);
        Assert.Null(_hub.Send(room.Id, "리뷰"));
        var card = (await Until(ch, e => e.Kind is "approval" or "idle")).Last().Approval;
        if (card is not null)
        {
            Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Deny, null));
            await Until(ch, e => e.Kind == "idle");
        }
        Assert.Equal("decline", (string?)answer!["result"]!["action"]);
        return card;
    }

    [Fact]
    public async Task CommandRunMode_NoCard()
    {
        ModeCardTests.WriteServer(Path.Combine(_dir, "srv"), ws: _ws);
        var room = CodexRoom();
        JsonObject? answer = null;
        _setup = s => s.OnTurn = async f =>
        {
            answer = await f.RequestAsync("e1", "mcpServer/elicitation/request", Elicit("hb-orchestration", "run_mode", new JsonObject { ["mode"] = "design_main", ["input"] = "x" }));
            await f.CompleteTurnAsync();
        };
        var ch = _hub.Subscribe(room.Id);
        await RunToEnd(room, "설계", ch);
        Assert.Equal("accept", (string?)answer!["result"]!["action"]);
    }

    [Fact]
    public async Task CommandCards_EscalatedNotTurnAllowable_EmptyDeclinedWithoutCard()
    {
        var room = CodexRoom();
        var answers = new Dictionary<string, JsonObject>();
        _setup = s => s.OnTurn = async f =>
        {
            answers["empty"] = await f.RequestAsync("a0", "item/commandExecution/requestApproval", new JsonObject { ["command"] = "  " });
            answers["plain"] = await f.RequestAsync("a1", "item/commandExecution/requestApproval", new JsonObject { ["command"] = "dotnet test" });
            answers["up"] = await f.RequestAsync("a2", "item/commandExecution/requestApproval", new JsonObject { ["command"] = "curl x", ["reason"] = "네트워크 필요" });
            await f.CompleteTurnAsync();
        };
        var ch = _hub.Subscribe(room.Id);
        Assert.Null(_hub.Send(room.Id, "시험"));
        var plain = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Equal("dotnet test", plain.Summary); // 빈 명령은 카드 없이 거절됐다
        Assert.True(plain.TurnAllow);
        Assert.Null(_hub.Decide(room.Id, plain.Id, ApprovalChoice.Allow, null));
        var up = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Equal("curl x", up.Summary);
        Assert.False(up.TurnAllow); // 샌드박스 밖 명령은 "이 턴 동안 묻지 않기"로 풀지 않는다
        Assert.Null(_hub.Decide(room.Id, up.Id, ApprovalChoice.Deny, null));
        await Until(ch, e => e.Kind == "idle");
        Assert.Equal("decline", (string?)answers["empty"]["result"]!["decision"]);
        Assert.Equal("accept", (string?)answers["plain"]["result"]!["decision"]);
        Assert.Equal("decline", (string?)answers["up"]["result"]!["decision"]);
    }

    [Fact]
    public async Task RaisedMidTurn_EditJudgedAtStartLevel()
    {
        var room = CodexRoom();
        JsonObject? answer = null;
        _setup = s => s.OnTurn = async f =>
        {
            _store.Update(room.Id, r => r with { Level = PermissionLevel.App }); // 턴 도중 올림 — 다음 턴부터
            await f.NotifyAsync("item/started", new JsonObject { ["item"] = new JsonObject { ["type"] = "fileChange", ["id"] = "f1", ["changes"] = new JsonArray(new JsonObject { ["path"] = Path.Combine(_ws, "CLAUDE.md") }) } });
            answer = await f.RequestAsync("r1", "item/fileChange/requestApproval", new JsonObject { ["itemId"] = "f1" });
            await f.CompleteTurnAsync();
        };
        await RunToEnd(room, "고쳐");
        Assert.Equal("decline", (string?)answer!["result"]!["decision"]); // 명령 단계 보호 경로
    }

    [Fact]
    public async Task Questions_ObjectAndTextOptions_LoggedWithAnswer()
    {
        var room = CodexRoom();
        _setup = s => s.OnTurn = async f =>
        {
            await f.AgentMessageAsync("m1", "어느 쪽?", questions: JsonNode.Parse("""[{"title":"고르기","options":[{"label":"가","description":"설명"},"나",3]}]""")!.AsArray());
            await f.CompleteTurnAsync();
        };
        var end = await RunToEnd(room, "물어봐");
        Assert.True(end.Ok, end.Text);
        Assert.Equal("어느 쪽?\n\n**고르기**\n- 가\n- 나", Chat(room)[^1].Text);
    }

    [Fact]
    public async Task FailedTurn_LogsPartialThenNote()
    {
        var room = CodexRoom();
        _setup = s => s.OnTurn = async f =>
        {
            await f.NotifyAsync("item/agentMessage/delta", new JsonObject { ["delta"] = "반쯤", ["itemId"] = "m1" });
            await f.CompleteTurnAsync("failed", error: "usage limit");
        };
        var end = await RunToEnd(room, "길게");
        Assert.False(end.Ok);
        var chat = Chat(room);
        Assert.StartsWith("반쯤", chat[^2].Text);
        Assert.Equal(ChatSpeaker.System, chat[^1].Speaker);
        Assert.Contains("실행 오류: usage limit", chat[^1].Text);
    }

    [Fact]
    public async Task WorkspaceNotAllowed_RefusesBeforeLogging()
    {
        new CodexSettings(() => _options.DataFolder, _options.WorkspacePath).Save([]);
        var room = CodexRoom();
        var end = await RunToEnd(room, "안녕");
        Assert.False(end.Ok);
        Assert.Contains("Codex를 켜지 않았습니다", end.Text);
        lock (_servers) Assert.Empty(_servers);
        Assert.Empty(Chat(room));
    }
}
