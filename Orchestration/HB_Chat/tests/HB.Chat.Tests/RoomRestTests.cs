using System.Threading.Channels;
using HB.Chat;
using Microsoft.Extensions.Options;

namespace HB.Chat.Tests;

/// <summary>
/// 방의 쉬는 실행 (백그라운드 명령 — Claude 앱처럼): RoomHub + ClaudeSession, 진짜 claude 대신 TestData/fake-claude-session.ps1
/// (한 프로세스 여러 턴 · 2.1.316 실측 모양). 시간 값은 이 허브에만 준다.
/// </summary>
public sealed class RoomRestTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-rest-" + Guid.NewGuid().ToString("N"));
    private readonly RoomStore _store;
    private readonly RoomHub _hub;
    private readonly ChatOptions _options;
    private int _launched;

    public RoomRestTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "ws"));
        Directory.CreateDirectory(Path.Combine(_dir, "projects"));
        File.WriteAllText(Path.Combine(_dir, "ws", ".mcp.json"), """{"mcpServers":{"hb-orchestration":{"command":"dotnet"}}}""");
        _options = new ChatOptions
        {
            DataDir = Path.Combine(_dir, "data"),
            ClaudeProjectsDir = Path.Combine(_dir, "projects"),
            Workspaces = new(StringComparer.OrdinalIgnoreCase) { ["ws"] = Path.Combine(_dir, "ws") },
            ApprovalTimeoutSeconds = 20,
        };
        _store = new RoomStore(Path.Combine(_dir, "data", "rooms.json"));
        var script = Path.Combine(AppContext.BaseDirectory, "TestData", "fake-claude-session.ps1");
        _hub = new RoomHub(_store, new ChatTranscripts(() => Path.Combine(_dir, "projects")), Options.Create(_options))
        {
            Log = new ApprovalLog(() => _options.DataFolder),
            ProcessFactory = (room, spec, workspace) =>
            {
                Interlocked.Increment(ref _launched);
                return new ProcessSpec("powershell.exe", ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, spec.SessionId], workspace);
            },
            SessionTimings = new() { IdleGrace = TimeSpan.FromSeconds(1.5), CloseGrace = TimeSpan.FromSeconds(1) },
        };
    }

    public void Dispose()
    {
        _hub.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private Room CommandRoom() => _store.Create("ws", PermissionLevel.Command, "opus", null);

    /// <summary>모든 조건을 본 뒤까지 읽는다 (턴 끝과 작업 줄은 차례가 정해져 있지 않다).</summary>
    private static async Task<List<LiveEvent>> UntilAll(Channel<LiveEvent> ch, params Func<LiveEvent, bool>[] all)
    {
        var seen = new List<LiveEvent>();
        var left = all.ToList();
        using var cts = new CancellationTokenSource(Wait);
        try
        {
            await foreach (var ev in ch.Reader.ReadAllAsync(cts.Token))
            {
                if (ev.Kind is "rooms" or "face") continue;
                seen.Add(ev);
                left.RemoveAll(f => f(ev));
                if (left.Count == 0) break;
            }
        }
        catch (OperationCanceledException)
        {
            // 시간 초과면 그때까지 본 알림을 보인다
            throw new TimeoutException("기다리던 알림이 오지 않음. 본 알림: " + string.Join(", ",
                seen.Select(e => e.Kind + (e.BackgroundCount is { } n ? $"[{n}]" : "") + (e.Text is { } t ? "(" + t[..Math.Min(60, t.Length)] + ")" : ""))));
        }
        return seen;
    }

    /// <summary>'!' 명령: 앱이 작업 폴더에서 돌리고 끝나면 결과를 bash 모드 꼴의 말 하나로 지휘자에게 보낸다.</summary>
    [Fact]
    public async Task Shell_RunsInWorkspace_ThenSendsResultToConductor()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        Assert.Null(_hub.RunShell(room.Id, "echo SHELL_OK& cd", Path.Combine(_dir, "ws")));
        var seen = await UntilAll(ch, e => e.Kind == "shell-end" && e.Ok == true,
            e => e.Kind == "start" && e.Prompt?.StartsWith("<bash-input>echo SHELL_OK& cd</bash-input>\n<bash-stdout>SHELL_OK", StringComparison.Ordinal) == true,
            e => e.Kind == "end");
        Assert.Contains(seen, e => e.Kind == "shell-start" && e.Shell?.Command == "echo SHELL_OK& cd");
        var prompt = seen.First(e => e.Kind == "start").Prompt!;
        Assert.Contains(Path.Combine(_dir, "ws"), prompt);   // cd = 작업 폴더
        Assert.DoesNotContain("<bash-stderr>", prompt);       // 종료 0
        Assert.Equal(1, _launched);
    }

    /// <summary>도는 중에는 하나만, [중지]는 트리째 끄고 "사용자가 중지"로 결과를 보낸다.</summary>
    [Fact]
    public async Task Shell_OneAtATime_StopKillsAndReports()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        var ws = Path.Combine(_dir, "ws");
        Assert.Null(_hub.RunShell(room.Id, "ping -n 60 127.0.0.1", ws));
        await UntilAll(ch, e => e.Kind == "shell-start");
        Assert.NotNull(_hub.RunShell(room.Id, "echo again", ws));
        Assert.True(_hub.StopShell(room.Id));
        await UntilAll(ch, e => e.Kind == "shell-end" && e.Ok == false && e.Detail!.StartsWith("사용자가 중지"),
            e => e.Kind == "start" && e.Prompt!.Contains("<bash-stderr>사용자가 중지</bash-stderr>"));
        Assert.False(_hub.StopShell(room.Id));
    }

    /// <summary>작업 폴더의 같은 이름 스크립트가 PATH의 명령보다 먼저 돌지 않는다 (보안 C1 — cmd 실측과 같은 꼴).</summary>
    [Fact]
    public async Task Shell_DoesNotRunWorkspaceScriptForBareName()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        var ws = Path.Combine(_dir, "ws");
        File.WriteAllText(Path.Combine(ws, "hostname.bat"), "@echo HIJACKED");
        Assert.Null(_hub.RunShell(room.Id, "hostname", ws));
        var seen = await UntilAll(ch, e => e.Kind == "start" && e.Prompt!.StartsWith("<bash-input>hostname", StringComparison.Ordinal));
        Assert.DoesNotContain("HIJACKED", seen.Last().Prompt);
        Assert.Contains(Environment.MachineName, seen.Last().Prompt, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>지휘자용 출력: 앞 · 뒤 15,000자 + 가운데 생략, 화면 snapshot은 보낸 것까지만, 서로게이트 쌍은 가르지 않는다 (C3 · C8 · C10).</summary>
    [Fact]
    public void ShellRun_KeepsHeadAndTail_AndSnapshotExcludesUnsent()
    {
        var run = new ShellCommands.ShellRun("x");
        run.Keep(new string('a', ShellCommands.ShellKeepChars - 1) + "😀" + new string('b', 40_000) + "끝");
        var output = run.Output();
        Assert.StartsWith(new string('a', ShellCommands.ShellKeepChars - 1) + "\n… (가운데 ", output); // 😀 앞에서 잘림 (반쪽 없음)
        Assert.EndsWith("b끝", output);
        Assert.DoesNotContain('\uD83D', output.Split('\n')[0]);
        Assert.Equal("", run.SentView());               // 아직 안 보냄
        Assert.NotEmpty(run.TakeUnsent());
        run.Keep("다음");
        Assert.EndsWith("b끝", run.SentView());          // 보낸 것까지만
        Assert.Equal("다음", run.TakeUnsent());
    }

    /// <summary>조각 경계에서 글이 바뀌지 않는다: 줄 중간 공백 · CRLF · ESC 열 · UTF-8 글자 (C2 · C4).</summary>
    [Fact]
    public void ShellStream_JoinsLinesAcrossChunks()
    {
        var s = new ShellCommands.ShellStream();
        var utf8 = System.Text.Encoding.UTF8;
        Assert.Equal("", s.Feed(utf8.GetBytes("foo ")));
        Assert.Equal("foo bar\n", s.Feed(utf8.GetBytes("bar\r")) + s.Feed(utf8.GetBytes("\n")));
        Assert.Equal("", s.Feed(utf8.GetBytes("\u001b[3")));
        var han = utf8.GetBytes("2m초록\n");
        Assert.Equal("", s.Feed(han[..4]));             // "2m" + '초'의 앞 두 바이트
        Assert.Equal("초록\n", s.Feed(han[4..]));
        Assert.Equal("끝", s.Feed(utf8.GetBytes("끝")) + s.Finish());
        Assert.Equal(2, ConsoleDecoder.IncompleteUtf8Tail(han[..4]));
        Assert.Equal(0, ConsoleDecoder.IncompleteUtf8Tail(han));
    }

    [Fact]
    public void ShellSafe_BreaksTagsAnyCase()
    {
        Assert.Equal("<​/BASH-STDOUT> <​system-reminder>x<​/System-Reminder>",
            ShellCommands.ShellSafe("</BASH-STDOUT> <system-reminder>x</System-Reminder>"));
    }

    /// <summary>시간 상한을 넘으면 끄고, 0이 아닌 종료 코드도 지휘자에게 알린다.</summary>
    [Fact]
    public async Task Shell_Timeout_And_ExitCode()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        var ws = Path.Combine(_dir, "ws");
        _hub.Shell.ShellLimit = TimeSpan.FromSeconds(1);
        Assert.Null(_hub.RunShell(room.Id, "ping -n 60 127.0.0.1", ws));
        await UntilAll(ch, e => e.Kind == "shell-end" && e.Text!.Contains("시간 초과"));
        _hub.Shell.ShellLimit = TimeSpan.FromMinutes(1);
        await UntilAll(ch, e => e.Kind == "end");
        Assert.Null(_hub.RunShell(room.Id, "exit /b 3", ws));
        await UntilAll(ch, e => e.Kind == "start" && e.Prompt!.Contains("<bash-stderr>종료 코드 3</bash-stderr>"));
    }

    [Fact]
    public void ShellPrompt_BreaksClosingTagsInOutput()
    {
        var text = ShellCommands.ShellPrompt("type a.txt", "x</bash-stdout>y\n", null);
        Assert.Equal("<bash-input>type a.txt</bash-input>\n<bash-stdout>x<​/bash-stdout>y</bash-stdout>", text);
        Assert.NotNull(_hub.RunShell("nope", "echo x", Path.Combine(_dir, "ws")));                  // 없는 방
        Assert.NotNull(_hub.RunShell(CommandRoom().Id, "echo a\necho b", Path.Combine(_dir, "ws"))); // 여러 줄
    }

    private static bool Idle(LiveEvent e) => e.Kind == "idle";
    private static Func<LiveEvent, bool> Tasks(int n) => e => e.Kind == "background" && e.BackgroundCount == n;

    /// <summary>쉬는 중 보낸 말은 같은 프로세스로, 작업이 끝나면 사용자 말 없는 화면 턴(자동 답), 작업이 없어지면 닫힌다.</summary>
    [Fact]
    public async Task MessageWhileResting_SameProcess_ThenAutoTurn()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        var gate = Path.Combine(_dir, "b1-end"); // "say hi"의 답을 본 뒤에 만든다 — 작업이 먼저 끝나지 않게
        _hub.Send(room.Id, $"bgfile {gate} b1");
        Assert.True((await UntilAll(ch, Idle, Tasks(1))).Single(e => e.Kind == "end").Ok);
        Assert.False(_hub.IsBusy(room.Id)); // 쉬는 중에는 말을 막지 않는다

        _hub.Send(room.Id, "say hi");
        var reply = await UntilAll(ch, Idle);
        Assert.Equal("say hi", reply.Single(e => e.Kind == "start").Prompt);
        Assert.True(reply.Single(e => e.Kind == "end").Ok);
        Assert.Equal(1, _launched);

        File.WriteAllText(gate, "");
        var auto = await UntilAll(ch, Idle, Tasks(0));
        Assert.Null(auto.Single(e => e.Kind == "start").Prompt);
        Assert.True(auto.Single(e => e.Kind == "end").Ok);
        Assert.Equal(1, _launched);
    }

    /// <summary>쉬는 동안 백그라운드 서브에이전트가 낸 승인도 카드로 받는다 (방이 Busy가 아니어도) — 허용하면 작업이 끝나 자동 답.</summary>
    [Fact]
    public async Task ApprovalWhileResting_IsAnswered()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        var gate = Path.Combine(_dir, "ask-now");
        _hub.Send(room.Id, $"bgask {gate} a1");
        await UntilAll(ch, Idle, Tasks(1));
        File.WriteAllText(gate, ""); // 쉬기 시작한 뒤에 묻게 한다
        var card = (await UntilAll(ch, e => e.Kind == "approval")).Single(e => e.Kind == "approval").Approval!;
        Assert.True(card.FromAgent);
        Assert.False(_hub.IsBusy(room.Id));
        Assert.True(_hub.IsResting(room.Id));
        // 쉬는 동안(화면 턴 없음)에는 "이 턴 동안 묻지 않기"가 없다 — 턴 경계가 없어 쉬는 시간 전체로 넓어진다 (self C8)
        Assert.False(card.TurnAllow);
        Assert.NotNull(_hub.Decide(room.Id, card.Id, ApprovalChoice.AllowTurn, null));
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        var auto = await UntilAll(ch, e => e.Kind == "approval-done", Idle);
        Assert.Equal("허용", auto.Single(e => e.Kind == "approval-done").Text);
        Assert.Null(auto.Single(e => e.Kind == "start").Prompt);
        Assert.True(auto.Single(e => e.Kind == "end").Ok);
    }

    /// <summary>쉬는 동안 뜬 카드 · 백그라운드 작업은 중지로 함께 끝나고, 다음 말은 새 프로세스로 돈다.</summary>
    [Fact]
    public async Task CardWhileResting_Stop_EndsAll_NextMessageNewProcess()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        var gate = Path.Combine(_dir, "ask-now");
        _hub.Send(room.Id, $"bgask {gate} a1");
        await UntilAll(ch, Idle, Tasks(1));
        File.WriteAllText(gate, "");
        var card = (await UntilAll(ch, e => e.Kind == "approval")).Single(e => e.Kind == "approval").Approval!;
        _hub.Stop(room.Id);
        Assert.Equal(RoomCards.ApprovalDone, _hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        await UntilAll(ch, e => e.Kind == "approval-done" && e.Text == "중지됨");
        _hub.Send(room.Id, "hello");
        var seen = await UntilAll(ch, e => e.Kind == "start" && e.Prompt == "hello", e => e.Kind == "end" && e.Ok == true, Idle);
        Assert.DoesNotContain(seen, e => e.Kind == "start" && e.Prompt is null); // 자동 턴은 열리지 않는다
        Assert.Equal(2, _launched);
    }

    /// <summary>
    /// 쉬는 동안의 카드에 답하자마자 보낸 말이 자동 답과 겹쳐도 말의 턴은 같은 프로세스에서 자기 결과로 끝난다
    /// (자동 답이 먼저 시작했으면 그 화면 턴 뒤에, 말이 먼저 나갔으면 자동 답이 말의 화면 턴 안에 보인다).
    /// </summary>
    [Fact]
    public async Task CardWhileResting_AllowThenMessage_MessageTurnEnds()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        var gate = Path.Combine(_dir, "ask-now");
        _hub.Send(room.Id, $"bgask {gate} a1");
        await UntilAll(ch, Idle, Tasks(1));
        File.WriteAllText(gate, "");
        var card = (await UntilAll(ch, e => e.Kind == "approval")).Single(e => e.Kind == "approval").Approval!;
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        Assert.Null(_hub.Send(room.Id, "hello"));
        var sent = false;
        var seen = await UntilAll(ch, e => (sent |= e.Kind == "start" && e.Prompt == "hello") && e.Kind == "end", Tasks(0));
        Assert.Single(seen, e => e.Kind == "start" && e.Prompt == "hello");
        Assert.All(seen.Where(e => e.Kind == "end"), e => Assert.True(e.Ok, e.Text));
        Assert.Equal(1, _launched);
    }

    /// <summary>쉬는 중 모델 · 강도만 바꾸면 프로세스를 살린 채 (set_model · apply_flag_settings) 같은 프로세스로 보낸다.</summary>
    [Fact]
    public async Task ModelChangedWhileResting_SameProcess()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "server s1");
        await UntilAll(ch, Idle, Tasks(1));
        _store.Update(room.Id, r => r with { Model = "haiku", Effort = "low" });
        _hub.Send(room.Id, "say after");
        Assert.True((await UntilAll(ch, Idle)).Single(e => e.Kind == "end").Ok);
        Assert.Equal(1, _launched);
    }

    /// <summary>
    /// 쉬는 중 프로세스 인자가 바뀌는 설정(예: 외부 요청 전에 묻기)을 바꾸면 알리고 작업을 끝낸 뒤 새로 띄운다 (임시 — 확인 창 전).
    /// </summary>
    [Fact]
    public async Task SettingsChangedWhileResting_RestartsWithNotice()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "server s2");
        await UntilAll(ch, Idle, Tasks(1));
        _store.Update(room.Id, r => r with { AskRunMode = !r.AskRunMode });
        _hub.Send(room.Id, "say fresh");
        var seen = await UntilAll(ch, Idle, e => e.Kind == "notice");
        Assert.Contains("백그라운드 작업 1개를 끝내고 새로 시작합니다", seen.Single(e => e.Kind == "notice").Text);
        Assert.True(seen.Single(e => e.Kind == "end").Ok);
        Assert.Equal(2, _launched);
    }

    /// <summary>설정에서 앱 서버를 모든 방 기본 켬으로 바꾸면 방 기록은 그대로여도 쉬는 실행을 끝내고 새로 띄운다 (붙는 서버가 달라짐).</summary>
    [Fact]
    public async Task AlwaysOnChangedWhileResting_Restarts()
    {
        _options.AppMcp = new AppMcpStore(Path.Combine(_dir, "data", "mcp-servers.json"), ["hb-orchestration", "hb-chat", "unity"]);
        Assert.Null(_options.AppMcp.Add("Rider", System.Text.Json.Nodes.JsonNode.Parse("""{"type":"http","url":"http://127.0.0.1:1/stream"}""")!.AsObject()));
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "server s2");
        await UntilAll(ch, Idle, Tasks(1));
        Assert.Null(_options.AppMcp.SetAlwaysOn("Rider", true));
        _hub.Send(room.Id, "say fresh");
        var seen = await UntilAll(ch, Idle, e => e.Kind == "notice");
        Assert.Contains("새로 시작합니다", seen.First(e => e.Kind == "notice").Text);
        Assert.Equal(2, _launched);
    }

    /// <summary>쉬는 중 설정(인자)이 바뀐 뒤 작업이 끝나면, 옛 인자로 자동 턴을 돌리지 않고 실행을 끝낸다 (security C1).</summary>
    [Fact]
    public async Task SettingsChangedWhileResting_AutoTurnNotRun()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        var gate = Path.Combine(_dir, "b2-end"); // 설정을 바꾼 뒤에 작업이 끝나게
        _hub.Send(room.Id, $"bgfile {gate} b2");
        await UntilAll(ch, Idle, Tasks(1));
        _store.Update(room.Id, r => r with { AskRunMode = !r.AskRunMode });
        File.WriteAllText(gate, "");
        var after = await UntilAll(ch, Tasks(0));
        for (var i = 0; i < 40 && _hub.IsResting(room.Id); i++) await Task.Delay(50);
        Assert.False(_hub.IsResting(room.Id));
        Assert.DoesNotContain(after, e => e.Kind == "start");
        Assert.False(_hub.IsBusy(room.Id));
    }

    /// <summary>휴지통 · 권한 낮춤이 쓰는 EndRest: 쉬는 실행을 작업째 끝내고 기록 줄을 남긴다 (1-F4).</summary>
    [Fact]
    public async Task EndRest_StopsRestingRun()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "server s4");
        await UntilAll(ch, Idle, Tasks(1));
        Assert.True(_hub.IsResting(room.Id));
        _hub.EndRest(room.Id);
        await UntilAll(ch, Tasks(0));
        Assert.False(_hub.IsResting(room.Id));
        Assert.Contains("실행을 멈추면서 백그라운드 작업 1개를 껐어요: 명령 'task s4'", File.ReadAllText(Path.Combine(_options.DataFolder, "approvals.jsonl")));
    }

    /// <summary>상한이 지난 작업만 꺼지고, 무엇을 껐는지 기록 · 열린 화면에 한 줄 남는다. 나중에 띄운 작업은 돈다.</summary>
    [Fact]
    public async Task Cap_StopsOnlyOldTask_AndSaysWhich()
    {
        var cap = TimeSpan.FromSeconds(6);
        _hub.SessionTimings = _hub.SessionTimings! with { Cap = cap };
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "server old");
        await UntilAll(ch, Idle, Tasks(1));
        await Task.Delay(3000);
        _hub.Send(room.Id, "server new");
        var two = (await UntilAll(ch, Idle, Tasks(2))).Last(e => e.BackgroundCount == 2).Tasks!;
        Assert.All(two, t => Assert.Equal(cap, t.Until - t.Since));
        Assert.True(two[0].Until < two[1].Until);
        var seen = await UntilAll(ch, Tasks(1), e => e.Kind == "background-closed");
        Assert.Equal("new", Assert.Single(seen.Last(e => e.Kind == "background").Tasks!).Id);
        var note = seen.Single(e => e.Kind == "background-closed");
        Assert.EndsWith("백그라운드 작업 1개를 껐어요: 명령 'task old'", note.Text);
        Assert.Contains("명령 'task old'", File.ReadAllText(Path.Combine(_options.DataFolder, "approvals.jsonl")));
        Assert.True(_hub.IsResting(room.Id));
        Assert.Equal(1, _launched);
    }

    /// <summary>닫기로 정한 실행이 더 내는 진행 알림은 화면에 보내지 않는다 — 비운 진행 칸에 "진행 중" 줄이 새로 생겨 남았다.</summary>
    [Fact]
    public async Task ClosingRun_LateProgress_NotShown()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "agent a1");
        await UntilAll(ch, Idle, Tasks(1), e => e.Kind == "agent" && e.Task!.Phase == "progress");
        var gate = Path.Combine(_dir, "fg-end");
        _hub.Send(room.Id, $"fgfile {gate}");
        for (var i = 0; i < 1000 && !_hub.AnsweringUser(room.Id); i++) await Task.Delay(20);
        _hub.EndRest(room.Id, "settings", afterTurn: true); // 답하는 중이라 그 턴 끝에 닫는다
        File.WriteAllText(gate, "");
        var after = await UntilAll(ch, e => e.Kind == "end", e => e.Kind == "background-closed");
        after = after[after.FindIndex(e => e.Kind == "end")..];
        Assert.DoesNotContain(after, e => e.Kind == "agent");
        Assert.DoesNotContain(after, e => e.Kind == "background" && e.BackgroundCount > 0);
    }

    /// <summary>작업 줄에 작업 목록이 실리고, 하나만 끝내면 프로세스는 살고 자동 턴도 없다 (stop_task). 방 목록 수도 따라간다.</summary>
    [Fact]
    public async Task TaskList_StopOneTask_KeepsOthers()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "server s7");
        await UntilAll(ch, Idle, Tasks(1));
        _hub.Send(room.Id, "server s8");
        var two = (await UntilAll(ch, Idle, Tasks(2))).Last(e => e.Kind == "background" && e.BackgroundCount == 2);
        Assert.Equal(["s7", "s8"], two.Tasks!.Select(t => t.Id).Order());
        Assert.All(two.Tasks!, t => Assert.Equal("command", t.Kind));
        Assert.Equal(2, _hub.RestingTasks(room.Id));

        Assert.NotNull(await _hub.StopTaskAsync(room.Id, "nope"));
        Assert.Null(await _hub.StopTaskAsync(room.Id, "s7"));
        var one = (await UntilAll(ch, Tasks(1))).Last(e => e.Kind == "background");
        Assert.Equal("s8", Assert.Single(one.Tasks!).Id);
        Assert.True(_hub.IsResting(room.Id));
        Assert.Equal(1, _hub.RestingTasks(room.Id));
        Assert.Equal(1, _launched);
    }

    /// <summary>
    /// + 요청 창 말(고른 값) 뒤의 보통 말은 같은 프로세스로 — 고른 값은 말마다 바뀌어 열쇠에 넣지 않는다 (/self-review af6ffa3da5 C2).
    /// 묻지 않는 인자로 띄운 실행에 고른 말이 오면 그때만 새로.
    /// </summary>
    [Fact]
    public async Task PickedMessage_ThenPlain_SameProcess()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "server p1");
        await UntilAll(ch, Idle, Tasks(1));
        var pick = new ModePick("design_main", new Dictionary<string, ModeRowPick>());
        _hub.Send(room.Id, "server p2", pick, interrupt: false);
        await UntilAll(ch, Idle, Tasks(1));
        Assert.Equal(2, _launched); // 묻지 않는 인자로 띄운 실행 — 고른 말은 새로
        _hub.Send(room.Id, "say plain");
        Assert.True((await UntilAll(ch, Idle)).Single(e => e.Kind == "end").Ok);
        Assert.Equal(2, _launched); // 묻는 인자로 띄운 실행은 보통 말도 이어 쓴다
        Assert.True(_hub.IsResting(room.Id));
    }

    /// <summary>쉬는 동안 첫 첨부가 생겨도 같은 프로세스 — 첨부 폴더는 띄우기 전에 만들어 둔다 (af6ffa3da5 C3).</summary>
    [Fact]
    public async Task FirstAttachmentWhileResting_SameProcess()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "server a1");
        await UntilAll(ch, Idle, Tasks(1));
        var folder = Attachments.Folder(_options.DataFolder, room.Id);
        Assert.True(Directory.Exists(folder));
        File.WriteAllText(Path.Combine(folder, "note.txt"), "x");
        _hub.Send(room.Id, "say attached");
        var seen = await UntilAll(ch, Idle);
        Assert.True(seen.Single(e => e.Kind == "end").Ok);
        Assert.DoesNotContain(seen, e => e.Kind == "notice");
        Assert.Equal(1, _launched);
    }

    /// <summary>방 규칙: "답을 끝내도 계속 돈다 · 120분".</summary>
    [Fact]
    public void Rules_SayTasksOutliveTurn()
    {
        var rest = RoomRules.For(PermissionLevel.Command, terminal: true);
        Assert.Contains("답을 끝내도 계속 돈다", rest);
        Assert.Contains($"최대 {ClaudeSession.RestCapMinutes}분", rest);
    }

    /// <summary>쉬는 중 "지금 끝내기"는 안 끝나는 작업째 정리하고 기록 줄을 남긴다. 그 뒤 말은 새 프로세스로.</summary>
    [Fact]
    public async Task WrapUpWhileResting_ThenNewProcess()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "server s3");
        await UntilAll(ch, Idle, Tasks(1));
        _hub.WrapUp(room.Id);
        await UntilAll(ch, Tasks(0));
        Assert.Contains("'지금 끝내기'로 백그라운드 작업 1개를 껐어요: 명령 'task s3'", File.ReadAllText(Path.Combine(_options.DataFolder, "approvals.jsonl")));
        _hub.Send(room.Id, "say next");
        Assert.True((await UntilAll(ch, Idle)).Single(e => e.Kind == "end").Ok);
        Assert.Equal(2, _launched);
    }

    /// <summary>
    /// 쉬는 실행은 마지막 턴이 끝난 뒤에야 프로세스가 끝나고 CLI가 그때 세션 기록에 줄을 더 쓴다 — 프로세스가 끝나면 그 크기를 이 앱이 본 크기로 적어,
    /// 다음 말에 "이 앱 밖에서 바뀌었습니다" 경고가 잘못 뜨지 않게 (사용자 화면 2026-11-04). 가짜 CLI는 기록을 쓰지 않아 시험이 턴 끝 뒤에 덧붙인다.
    /// </summary>
    [Fact]
    public async Task TranscriptGrownAfterTurn_ByRestingProcess_IsNotOutsideChange()
    {
        // 컴퓨터가 바빠도 프로세스가 끝나기 전에 줄을 덧붙이게 넉넉히
        _hub.SessionTimings = new() { IdleGrace = TimeSpan.FromSeconds(5), CloseGrace = TimeSpan.FromSeconds(1) };
        var room = CommandRoom();
        var transcript = Path.Combine(_dir, "projects", "F--ws", room.SessionId + ".jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
        File.WriteAllText(transcript, "{\"type\":\"user\"}\n");
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "say hi");
        await UntilAll(ch, Idle);
        Assert.True(_hub.IsResting(room.Id));
        File.AppendAllText(transcript, "{\"type\":\"last-prompt\"}\n"); // 프로세스가 끝나며 쓰는 줄
        for (var i = 0; i < 400 && _hub.IsResting(room.Id); i++) await Task.Delay(50);
        Assert.False(_hub.IsResting(room.Id));
        for (var i = 0; i < 200 && _store.Get(room.Id)!.KnownSize != new FileInfo(transcript).Length; i++) await Task.Delay(50);
        Assert.Equal(new FileInfo(transcript).Length, _store.Get(room.Id)!.KnownSize);

        _hub.Send(room.Id, "say again");
        var next = await UntilAll(ch, Idle);
        Assert.DoesNotContain(next, e => e.Kind == "notice" && e.Text!.Contains("앱 밖에서"));
    }

    /// <summary>
    /// 쉬는 실행이 스스로 닫히며 세션 기록에 줄을 쓰는 사이 새 말이 와도 그 줄은 이 앱이 쓴 것이다 — "이 앱 밖에서 바뀌었습니다"가 뜨지 않게
    /// (턴이 끝나고 3초쯤 뒤에 온 하위 방 보고에서 잘못 떴다, 2026-12-25).
    /// </summary>
    [Fact]
    public async Task MessageWhileRestingProcessCloses_IsNotOutsideChange()
    {
        // 닫히는 중에 스스로 죽지 않게 넉넉히 — 새 말이 끝낸다
        _hub.SessionTimings = new() { IdleGrace = TimeSpan.FromMilliseconds(500), CloseGrace = TimeSpan.FromSeconds(30) };
        var room = CommandRoom();
        var transcript = Path.Combine(_dir, "projects", "F--ws", room.SessionId + ".jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
        File.WriteAllText(transcript, "{\"type\":\"user\"}\n");
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "tail " + transcript);
        await UntilAll(ch, Idle);
        var known = _store.Get(room.Id)!.KnownSize;
        for (var i = 0; i < 400 && new FileInfo(transcript).Length == known; i++) await Task.Delay(50);
        Assert.NotEqual(known, new FileInfo(transcript).Length);

        _hub.Send(room.Id, "say again");
        var next = await UntilAll(ch, Idle);
        Assert.True(next.Single(e => e.Kind == "end").Ok);
        Assert.Equal(2, _launched);
        Assert.DoesNotContain(next, e => e.Kind == "notice" && e.Text!.Contains("앱 밖에서"));
    }

    /// <summary>
    /// 새 말이 쉬는 실행을 끝내고 새로 띄울 때: 끝나며 CLI가 쓴 줄은 이 앱이 본 크기로 적지만(사용자 화면 2026-11-04: 1,171,421 → 1,173,341),
    /// 끝내기 전에 이미 늘어 있던 것(쉬는 동안 다른 곳에서 이어 씀)은 덮지 않고 경고한다. 가짜 CLI는 죽을 때 기록을 쓸 수 없어 앞쪽은 이 시험으로 재현하지 못한다.
    /// </summary>
    [Fact]
    public async Task TranscriptGrownWhileResting_ThenRetired_StillWarnsOutsideChange()
    {
        var room = CommandRoom();
        var transcript = Path.Combine(_dir, "projects", "F--ws", room.SessionId + ".jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
        File.WriteAllText(transcript, "{\"type\":\"user\"}\n");
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "server s4");
        await UntilAll(ch, Idle, Tasks(1));
        File.AppendAllText(transcript, "{\"type\":\"user\"}\n"); // 쉬는 동안 다른 곳에서 이어 쓴 줄
        _store.Update(room.Id, r => r with { AskRunMode = !r.AskRunMode }); // 새 말이 쉬는 실행을 끝내고 새로 띄우게
        _hub.Send(room.Id, "say fresh");
        var seen = await UntilAll(ch, Idle);
        Assert.True(seen.Single(e => e.Kind == "end").Ok);
        Assert.Equal(2, _launched);
        Assert.Contains(seen, e => e.Kind == "notice" && e.Text!.Contains("앱 밖에서"));
    }

    /// <summary>
    /// 쉬는 실행에서 답하는 도중 끼어들기: 프로세스를 끊지 않고 interrupt만 보낸다 — 그 턴은 "끼어들기로 멈춤", 백그라운드 작업은 살고,
    /// 새 말은 같은 프로세스로 답한다 (결정 "끼어들기만 살림", 2.1.316 실측 2026-11-04).
    /// </summary>
    [Fact]
    public async Task Interrupt_KeepsBackgroundTasks_SameProcess()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "server s1");
        await UntilAll(ch, Idle, Tasks(1));
        _hub.Send(room.Id, "fg 8000");
        await UntilAll(ch, e => e.Kind == "start" && e.Prompt == "fg 8000");
        await UntilAnsweringUser(room.Id); // 프로세스가 그 말을 받아 답하는 중이 되게
        Assert.Null(_hub.Interrupt(room.Id, "say after"));
        var seen = await UntilAll(ch, e => e.Kind == "end" && e.Text == "끼어들기로 멈춤", e => e.Kind == "end" && e.Ok == true, Idle);
        Assert.Equal(1, _hub.InterruptsSent);
        Assert.Equal(1, _launched);
        Assert.True(_hub.IsResting(room.Id));
        Assert.Equal(1, _hub.RestingTasks(room.Id));
        Assert.Null(_store.Get(room.Id)!.LastError); // 끼어들기는 실패가 아니다
        Assert.DoesNotContain(seen, e => e.Kind == "background" && e.BackgroundCount == 0);
    }

    /// <summary>interrupt가 실패하면(오류 답) 예전처럼 실행을 끝내고 새 프로세스로 새 말을 보낸다 — 닫는 쪽으로.</summary>
    [Fact]
    public async Task Interrupt_Refused_FallsBackToEndingProcess()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "nointerrupt");
        await UntilAll(ch, Idle);
        _hub.Send(room.Id, "server s1");
        await UntilAll(ch, Idle, Tasks(1));
        _hub.Send(room.Id, "fg 8000");
        await UntilAll(ch, e => e.Kind == "start" && e.Prompt == "fg 8000");
        await UntilAnsweringUser(room.Id);
        Assert.Null(_hub.Interrupt(room.Id, "say after"));
        await UntilAll(ch, e => e.Kind == "end" && e.Text == "끼어들기로 멈춤", e => e.Kind == "end" && e.Ok == true, Idle);
        Assert.Equal(1, _hub.InterruptsSent); // interrupt를 보냈고, 거절돼 예전 길로
        Assert.Equal(2, _launched);
    }

    /// <summary>받기 전(되돌림 전)에 끼어들면 interrupt를 보내지 않고 예전 길 — 받기 전 interrupt는 CLI가 무시한다.</summary>
    [Fact]
    public async Task Interrupt_BeforeAccepted_UsesOldPath()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "server s1");
        await UntilAll(ch, Idle, Tasks(1));
        Assert.False(_hub.AnsweringUser(room.Id));
        _hub.Send(room.Id, "fg 8000");
        Assert.Null(_hub.Interrupt(room.Id, "say after")); // 같은 순간 — 아직 받지 않음
        await UntilAll(ch, e => e.Kind == "end" && e.Ok == true, Idle);
        Assert.Equal(0, _hub.InterruptsSent);
    }

    private async Task UntilAnsweringUser(string roomId)
    {
        for (var i = 0; i < 200 && !_hub.AnsweringUser(roomId); i++) await Task.Delay(25);
        Assert.True(_hub.AnsweringUser(roomId));
    }

    /// <summary>claude가 띄운 프로그램이 출력을 쥔 채 남아도 턴이 끝나고 다음 말이 새 프로세스로 돈다.</summary>
    [Fact]
    public async Task OrphanHoldingOutput_DoesNotBlockTheRoom()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        Assert.Null(_hub.Send(room.Id, "leavedie"));
        await UntilAll(ch, e => e.Kind == "end" && e.Ok == false);
        Assert.Null(_hub.Send(room.Id, "say again"));
        await UntilAll(ch, e => e.Kind == "end" && e.Ok == true);
        Assert.Equal(2, _launched);
    }

    /// <summary>방 목록이 잠겨 시작 · 결과를 저장하지 못해도 답은 오고, 저장하지 못했다고 알린다.</summary>
    [Fact]
    public async Task ResultNotSaved_IsNoticed()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        using (new FileStream(Path.Combine(_dir, "data", "rooms.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Null(_hub.Send(room.Id, "say hi"));
            await UntilAll(ch, e => e.Kind == "notice" && e.Text!.Contains("저장하지 못했습니다"), e => e.Kind == "end" && e.Ok == true);
        }
        Assert.Null(_store.Get(room.Id)!.LastRunAt);
    }
}
