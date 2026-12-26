using System.Collections.Concurrent;
using HB.Chat;

namespace HB.Chat.Tests;

/// <summary>
/// 쉬는 실행 (ClaudeSession) — 진짜 claude 대신 TestData/fake-claude-session.ps1 (한 프로세스 여러 턴, 2.1.316 실측 모양).
/// 시간 값은 세션마다 넘긴다 (전역 기본값은 시험 어셈블리 시작 때 정한 값 그대로).
/// </summary>
public sealed class ClaudeSessionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-session-" + Guid.NewGuid().ToString("N"));
    private ClaudeSession.SessionTimings _timings = new() { IdleGrace = TimeSpan.FromMilliseconds(700), CloseGrace = TimeSpan.FromSeconds(1) };
    private readonly ConcurrentQueue<StreamEvent> _events = new();
    private readonly List<ToolPermission> _asked = [];
    private SessionState? _askedIn;
    private ClaudeSession? _session;
    private Action<StreamEvent>? _slow;

    public ClaudeSessionTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        _session?.Stop();
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static ProcessSpec Fake(params string[] extra) => new("powershell.exe",
        ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
         Path.Combine(AppContext.BaseDirectory, "TestData", "fake-claude-session.ps1"), Guid.NewGuid().ToString("D"), .. extra], Path.GetTempPath());

    private async Task<ClaudeSession> Start(string prompt)
    {
        var (session, error) = await ClaudeSession.StartAsync(Fake(ClaudeSession.ReplayFlag), prompt, ev => { _slow?.Invoke(ev); _events.Enqueue(ev); }, (p, _) =>
        {
            lock (_asked)
            {
                _asked.Add(p);
                _askedIn = _session?.State;
            }
            return Task.FromResult(PermissionDecision.Allow(p.InputJson));
        }, _timings);
        Assert.Null(error);
        return _session = session!;
    }

    /// <summary>조건에 맞는 이벤트가 올 때까지 (앞의 이벤트는 버린다).</summary>
    private async Task<T> Next<T>(Func<T, bool>? match = null, int seconds = 20) where T : StreamEvent
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            while (_events.TryDequeue(out var ev))
                if (ev is T t && (match?.Invoke(t) ?? true)) return t;
            await Task.Delay(20);
        }
        throw new TimeoutException($"{typeof(T).Name}가 오지 않았다");
    }

    /// <summary>가짜 claude의 bgfile · fgfile이 기다리는 파일 — 작업 · 턴이 끝나는 때를 시험이 정한다 (시간으로 정하면 PC가 바쁠 때 차례가 바뀐다).</summary>
    private string Gate(string name) => Path.Combine(_dir, name);

    private void Open(string name) => File.WriteAllText(Gate(name), "");

    private async Task<SessionExit> Exit(int seconds = 20) => await _session!.Completion.WaitAsync(TimeSpan.FromSeconds(seconds));

    [Fact]
    public async Task MissingReplayFlag_IsRefused()
    {
        var (session, error) = await ClaudeSession.StartAsync(Fake(), "say hi", _ => { }, null);
        Assert.Null(session);
        Assert.Contains(ClaudeSession.ReplayFlag, error);
    }

    /// <summary>
    /// 기본 (2.1.316 실측 1): 작업 시작 → 쉼 → 쉬는 중 말 → 그 말의 턴 → 작업 끝 → 자동 턴 → 작업 없음 → 잠깐 뒤 닫힘.
    /// </summary>
    [Fact]
    public async Task Rest_Message_AutoTurn_ThenCloses()
    {
        var session = await Start($"bgfile {Gate("b1")} b1");
        var first = await Next<TurnEndedEvent>();
        Assert.Equal((true, "started b1", SessionState.Idle), (first.User, first.Result.Text, first.Next));
        Assert.Equal("b1", Assert.Single((await Next<SessionIdleEvent>()).Tasks).TaskId);

        Assert.Equal(SendStatus.Sent, await session.SendAsync("say hi"));
        Assert.False((await Next<TurnBeganEvent>()).Auto);
        var reply = await Next<TurnEndedEvent>();
        Assert.Equal((true, "hi", SessionState.Idle), (reply.User, reply.Result.Text, reply.Next));

        Open("b1");
        Assert.True((await Next<TurnBeganEvent>()).Auto);
        var auto = await Next<TurnEndedEvent>();
        Assert.Equal((false, "auto b1"), (auto.User, auto.Result.Text));
        Assert.Equal("done", (await Next<SessionClosingEvent>()).By);
        var exit = await Exit();
        Assert.Equal((false, "done", 0, 0), (exit.Cut, exit.ClosedBy, exit.Left.Count, exit.ExitCode));
        Assert.Equal(SendStatus.Closed, await session.SendAsync("say late"));
    }

    /// <summary>작업이 없는 보통 턴: result 뒤 잠깐 쉬었다가(그사이 말이면 같은 프로세스) 닫힌다.</summary>
    [Fact]
    public async Task NoTasks_ClosesAfterGrace_ButTakesMessageMeanwhile()
    {
        var session = await Start("say one");
        Assert.Equal(SessionState.Idle, (await Next<TurnEndedEvent>()).Next);
        Assert.Equal(SendStatus.Sent, await session.SendAsync("say two"));
        Assert.Equal("two", (await Next<TurnEndedEvent>(e => e.User)).Result.Text);
        Assert.Equal("done", (await Next<SessionClosingEvent>()).By);
        Assert.False((await Exit()).Cut);
    }

    /// <summary>IdleGrace 0: 작업 없는 턴은 result에서 바로 닫기로 정한다 — 그 알림 뒤의 말은 새 프로세스로 (Closed).</summary>
    [Fact]
    public async Task ZeroGrace_ClosesAtResult()
    {
        _timings = _timings with { IdleGrace = TimeSpan.Zero };
        var session = await Start("say one");
        Assert.Equal(SessionState.Closing, (await Next<TurnEndedEvent>()).Next);
        Assert.Equal(SendStatus.Closed, await session.SendAsync("say two"));
        Assert.Equal("done", (await Next<SessionClosingEvent>()).By);
        Assert.False((await Exit()).Cut);
    }

    /// <summary>턴 도중 작업이 끝나면 그 턴 답에 들어가고 자동 턴은 없다 (2.1.316 실측 2). 응답 중의 말은 Busy.</summary>
    [Fact]
    public async Task TaskEndsDuringTurn_IsFolded_NoAutoTurn()
    {
        var session = await Start($"bgfile {Gate("b2")} b2");
        await Next<SessionIdleEvent>();
        Assert.Equal(SendStatus.Sent, await session.SendAsync($"fgfile {Gate("fg")}"));
        await Next<TurnBeganEvent>();
        Assert.Equal(SendStatus.Busy, await session.SendAsync("say queued"));
        Open("b2");
        await Next<BackgroundTasksEvent>(e => e.Tasks.Count == 0);
        Open("fg");
        var fg = await Next<TurnEndedEvent>();
        Assert.Equal((true, "fg done (also ended: b2)"), (fg.User, fg.Result.Text));
        Assert.Equal("done", (await Next<SessionClosingEvent>()).By);
        await Exit();
        Assert.DoesNotContain(_events, e => e is TurnBeganEvent);
    }

    /// <summary>
    /// 끝 알림과 동시에 넣은 말 (2.1.316 실측 3): 자동 턴이 먼저 돌고(되돌림 없음 → User=false, 보낸 말은 아직 기다림) 그 뒤 말의 턴.
    /// </summary>
    [Fact]
    public async Task MessageRacesNotification_AutoTurnFirst_ThenUserTurn()
    {
        var session = await Start("bgnow b3");
        await Next<SessionIdleEvent>();
        Assert.Equal(SendStatus.Sent, await session.SendAsync("say mine"));
        Assert.False((await Next<TurnBeganEvent>()).Auto); // 보낸 뒤라 응답 중 — 아직 누구 턴인지 모른다
        var auto = await Next<TurnEndedEvent>();
        Assert.Equal((false, "auto b3", SessionState.Responding), (auto.User, auto.Result.Text, auto.Next));
        Assert.Equal(SendStatus.Busy, await session.SendAsync("say other"));
        var mine = await Next<TurnEndedEvent>();
        Assert.Equal((true, "mine", SessionState.Idle), (mine.User, mine.Result.Text, mine.Next));
        await Exit();
    }

    /// <summary>작업 하나 끝내기 (stop_task): 프로세스는 살고 자동 턴 없이, 작업이 없어지면 닫힌다. 없는 작업은 false.</summary>
    [Fact]
    public async Task StopTask_StopsWithoutAutoTurn()
    {
        var session = await Start("server s1");
        await Next<SessionIdleEvent>();
        Assert.False(await session.StopTaskAsync("nope"));
        Assert.True(await session.StopTaskAsync("s1"));
        Assert.Empty((await Next<SessionIdleEvent>(e => e.Tasks.Count == 0)).Tasks);
        Assert.Equal("done", (await Next<SessionClosingEvent>()).By);
        await Exit();
        Assert.DoesNotContain(_events, e => e is TurnBeganEvent);
    }

    /// <summary>모두 끝내기: 쉬는 중에만. 안 끝나는 작업이 있어 CLI가 안 끝나면 유예 뒤 트리 정리.</summary>
    [Fact]
    public async Task WrapUp_KillsServerAfterGrace()
    {
        var session = await Start("server s2");
        await Next<SessionIdleEvent>();
        Assert.True(session.WrapUp());
        Assert.False(session.WrapUp());
        Assert.Equal(("wrapup", 1), ((await Next<SessionClosingEvent>()).By, (await Exit()).Left.Count));
        Assert.Equal("wrapup", (await session.Completion).ClosedBy);
        Assert.False((await session.Completion).Cut);
    }

    /// <summary>응답 중 "지금 끝내기"는 턴을 자르지 않고 그 턴 끝에 닫는다 (/cross-review 52ac1810e1 self C6).</summary>
    [Fact]
    public async Task WrapUp_WhileResponding_ClosesAtTurnEnd()
    {
        var session = await Start("server s6");
        await Next<SessionIdleEvent>();
        Assert.Equal(SendStatus.Sent, await session.SendAsync($"fgfile {Gate("fg")}"));
        await Next<TurnBeganEvent>();
        Assert.True(session.WrapUp());
        Open("fg");
        var fg = await Next<TurnEndedEvent>(e => e.User);
        Assert.Equal(("fg done", SessionState.Closing), (fg.Result.Text, fg.Next));
        Assert.Equal("wrapup", (await Next<SessionClosingEvent>()).By);
        Assert.Equal(("wrapup", 1), ((await Exit()).ClosedBy, (await session.Completion).Left.Count));
    }

    /// <summary>설정 확인 · 권한 낮춤의 끝내기: 응답 중이면 쓰던 답을 끝까지 받고 그 턴 끝에 닫는다 (/self-review af6ffa3da5 C1).</summary>
    [Fact]
    public async Task EndAfterTurn_WhileResponding_KeepsAnswer()
    {
        var session = await Start("server s9");
        await Next<SessionIdleEvent>();
        Assert.Equal(SendStatus.Sent, await session.SendAsync($"fgfile {Gate("fg")}"));
        await Next<TurnBeganEvent>();
        session.EndAfterTurn("settings");
        Open("fg");
        var fg = await Next<TurnEndedEvent>(e => e.User);
        Assert.Equal(("fg done", true, SessionState.Closing), (fg.Result.Text, fg.Result.Ok, fg.Next));
        var exit = await Exit();
        Assert.Equal(("settings", 1, false), (exit.ClosedBy, exit.Left.Count, exit.Cut));
    }

    /// <summary>쉬는 중이면 끝내기는 바로 정리.</summary>
    [Fact]
    public async Task EndAfterTurn_WhileIdle_StopsNow()
    {
        var session = await Start("server s10");
        await Next<SessionIdleEvent>();
        session.EndAfterTurn("settings");
        Assert.Equal(("settings", false), ((await Exit(10)).ClosedBy, (await session.Completion).Cut));
    }

    /// <summary>지금 도는 작업이 이 목록이 될 때까지.</summary>
    private async Task Running(params string[] ids)
    {
        for (var i = 0; i < 1000 && !_session!.Tasks.Select(t => t.TaskId).SequenceEqual(ids); i++) await Task.Delay(20);
        Assert.Equal(ids, _session!.Tasks.Select(t => t.TaskId));
    }

    /// <summary>상한은 작업마다: 시간이 다 된 작업만 끄고, 나중에 띄운 작업과 프로세스는 산다. 다 꺼지면 스스로 닫는다.</summary>
    [Fact]
    public async Task Cap_WhileIdle_StopsOnlyThatTask()
    {
        _timings = _timings with { Cap = TimeSpan.FromSeconds(6) };
        var session = await Start("server old");
        await Next<SessionIdleEvent>();
        await Task.Delay(3000);
        Assert.Equal(SendStatus.Sent, await session.SendAsync("server new"));
        await Next<TurnEndedEvent>(e => e.User);
        await Running("new");
        Assert.Equal(SessionState.Idle, session.State);
        await Running();
        Assert.Equal("done", (await Next<SessionClosingEvent>()).By);
        await Exit();
    }

    /// <summary>답하는 중에 시간이 다 돼도 그 작업만 바로 끈다 — 답은 이어지고 프로세스도 닫지 않는다.</summary>
    [Fact]
    public async Task Cap_WhileResponding_KeepsAnswer()
    {
        _timings = _timings with { Cap = TimeSpan.FromSeconds(4) };
        var session = await Start("server old");
        await Next<SessionIdleEvent>();
        Assert.Equal(SendStatus.Sent, await session.SendAsync($"fgfile {Gate("fg")}"));
        await Next<TurnBeganEvent>();
        await Running();
        Assert.Equal(SessionState.Responding, session.State);
        Open("fg");
        var fg = await Next<TurnEndedEvent>(e => e.User);
        Assert.Equal(("fg done", SessionState.Idle), (fg.Result.Text, fg.Next));
    }

    /// <summary>끄지 못하는 작업이 남으면 프로세스를 닫는다 — 안 끝나는 작업이 프로세스를 영원히 잡지 않게.</summary>
    [Theory]
    [InlineData("nostop")]
    [InlineData("nostopok")] // 껐다고 답했는데 목록에 남음
    public async Task Cap_CannotStop_WhileIdle_Closes(string how)
    {
        _timings = _timings with { Cap = TimeSpan.FromSeconds(1), IdleGrace = TimeSpan.FromSeconds(10) };
        var session = await Start(how);
        await Next<TurnEndedEvent>();
        Assert.Equal(SendStatus.Sent, await session.SendAsync("server stuck"));
        Assert.Equal(("cap", 1), ((await Next<SessionClosingEvent>()).By, (await Exit()).Left.Count));
        Assert.DoesNotContain(_events, e => e is TaskCappedEvent);
    }

    /// <summary>답하는 중이면 끄지 못해도 답을 자르지 않고 그 턴 끝에 닫는다.</summary>
    [Fact]
    public async Task Cap_CannotStop_WhileResponding_ClosesAtTurnEnd()
    {
        _timings = _timings with { Cap = TimeSpan.FromSeconds(3), IdleGrace = TimeSpan.FromSeconds(10) };
        var session = await Start("nostop");
        await Next<TurnEndedEvent>();
        Assert.Equal(SendStatus.Sent, await session.SendAsync("server stuck"));
        await Next<TurnEndedEvent>();
        Assert.Equal(SendStatus.Sent, await session.SendAsync($"fgfile {Gate("fg")}"));
        await Next<TurnBeganEvent>();
        await Task.Delay(6000); // 상한 3초 + 다시 보기 1초를 넘긴다
        Assert.Equal(SessionState.Responding, session.State);
        Open("fg");
        var fg = await Next<TurnEndedEvent>(e => e.User);
        Assert.Equal(("fg done", true, SessionState.Closing), (fg.Result.Text, fg.Result.Ok, fg.Next));
        Assert.Equal("cap", (await Exit()).ClosedBy);
    }

    /// <summary>끄기가 거절됐어도 곧 스스로 끝난 작업이면 닫지 않는다 — 작업이 끝난 뒤의 자동 턴을 받는다.</summary>
    [Fact]
    public async Task Cap_CannotStop_ButTaskEndsItself_KeepsRunning()
    {
        _timings = _timings with { Cap = TimeSpan.FromSeconds(1), IdleGrace = TimeSpan.FromSeconds(3) };
        var capped = false;
        _slow = ev => capped |= ev is TaskCappedEvent;
        var session = await Start("nostopend");
        await Next<TurnEndedEvent>();
        Assert.Equal(SendStatus.Sent, await session.SendAsync("server b1"));
        await Next<TurnEndedEvent>();
        Assert.Equal("auto b1", (await Next<TurnEndedEvent>(e => !e.User)).Result.Text);
        Assert.Equal("done", (await Exit()).ClosedBy);
        Assert.False(capped); // 앱이 끈 것이 아니다
    }

    /// <summary>끄기의 답이 늦어도(안 와도) 끝 알림이 껐다고 하면 껐다고 알린다.</summary>
    [Fact]
    public async Task Cap_StopsWithoutAnswer_StillSaysSo()
    {
        _timings = _timings with { Cap = TimeSpan.FromSeconds(1), IdleGrace = TimeSpan.FromSeconds(10), ControlTimeout = TimeSpan.FromMilliseconds(500) };
        var session = await Start("nostopanswer");
        await Next<TurnEndedEvent>();
        Assert.Equal(SendStatus.Sent, await session.SendAsync("server b1"));
        Assert.Equal("b1", (await Next<TaskCappedEvent>()).Task.TaskId);
        Assert.Equal(SessionState.Idle, session.State);
    }

    /// <summary>작업이 다 끝난 뒤 새로 띄운 작업은 제 시각부터 센다.</summary>
    [Fact]
    public async Task Cap_NewTaskAfterAllEnded_HasItsOwnTime()
    {
        _timings = _timings with { Cap = TimeSpan.FromSeconds(6), IdleGrace = TimeSpan.FromSeconds(10) };
        var session = await Start($"bgfile {Gate("b1")} b1");
        var started = DateTime.UtcNow;
        await Next<SessionIdleEvent>();
        Open("b1");
        await Next<TurnEndedEvent>(e => !e.User);
        await Task.Delay(3000);
        Assert.Equal(SendStatus.Sent, await session.SendAsync("server b2"));
        await Next<TurnEndedEvent>(e => e.User);
        await Task.Delay(started.AddSeconds(7.5) - DateTime.UtcNow is { Ticks: > 0 } left ? left : TimeSpan.Zero);
        Assert.Equal(("b2", SessionState.Idle), (Assert.Single(session.Tasks).TaskId, session.State));
    }

    /// <summary>쉬는 중 모델 · 강도 변경 (set_model · apply_flag_settings): 프로세스와 작업을 살린 채.</summary>
    [Fact]
    public async Task SetModelAndEffort_WhileResting()
    {
        var session = await Start("server s5");
        await Next<SessionIdleEvent>();
        Assert.True(await session.SetModelAsync("haiku"));
        Assert.True(await session.SetEffortAsync("low"));
        Assert.Equal(SessionState.Idle, session.State);
        Assert.Single(session.Tasks);
    }

    /// <summary>쉬는 중 백그라운드 작업(서브에이전트)의 승인 요청도 받는다 — 허용 뒤 작업이 끝나 자동 턴.</summary>
    [Fact]
    public async Task PermissionWhileResting_IsAnswered()
    {
        var gate = Path.Combine(_dir, "ask-now");
        await Start($"bgask {gate} a1");
        await Next<SessionIdleEvent>();
        File.WriteAllText(gate, "");
        var auto = await Next<TurnEndedEvent>(e => !e.User);
        Assert.Equal("auto a1", auto.Result.Text);
        lock (_asked)
        {
            Assert.Equal("Bash", Assert.Single(_asked).Tool);
            Assert.Equal(SessionState.Idle, _askedIn);
        }
    }

    /// <summary>턴 도중 프로세스가 죽으면 Cut.</summary>
    [Fact]
    public async Task DiesMidTurn_IsCut()
    {
        await Start("die");
        var exit = await Exit();
        Assert.Equal((true, 3, null), (exit.Cut, exit.ExitCode, exit.ClosedBy));
        Assert.Contains("fake died", exit.Stderr);
    }

    /// <summary>응답 중 중지: 바로 트리를 끝내고 Cut · stop.</summary>
    [Fact]
    public async Task StopWhileResponding_IsCut()
    {
        var session = await Start("fg 30000");
        await Next<TurnBeganEvent>();
        session.Stop();
        var exit = await Exit(10);
        Assert.Equal((true, "stop"), (exit.Cut, exit.ClosedBy));
    }

    /// <summary>claude가 끝났는데 남은 프로그램이 출력을 쥐고 있어도 턴 · 실행이 끝난다 (턴 도중 죽음).</summary>
    [Fact]
    public async Task OrphanHoldsOutput_AfterDeath_StillExits()
    {
        await Start("leavedie");
        var exit = await Exit(15);
        Assert.Equal((true, 3, null), (exit.Cut, exit.ExitCode, exit.ClosedBy));
        Assert.Contains("fake died", exit.Stderr); // 남은 프로그램이 stderr를 쥐어도 받은 데까지는 보인다
    }

    /// <summary>남은 프로그램이 JSON 줄을 계속 써도(구조화 로그 등) 실행이 끝난다.</summary>
    [Fact]
    public async Task OrphanKeepsWritingJson_StillExits()
    {
        _timings = _timings with { DrainMax = TimeSpan.FromSeconds(4) };
        await Start("leavejson");
        var exit = await Exit(15);
        Assert.Equal((true, 3, null), (exit.Cut, exit.ExitCode, exit.ClosedBy));
    }

    /// <summary>
    /// [중지]는 claude가 띄운 프로그램도 끝낸다 — 출력을 물려받지 않은 프로그램이면 끝 처리가 곧바로 Process를 정리해, 자식을 찾던 Kill이
    /// 조용히 그만두고 프로그램이 남았다 (가끔은 NullReferenceException).
    /// </summary>
    [Fact]
    public async Task Stop_EndsProgramsThatDoNotHoldOurOutput()
    {
        var session = await Start("child");
        using var child = System.Diagnostics.Process.GetProcessById(int.Parse((await Next<TurnEndedEvent>()).Result.Text!));
        session.Stop();
        Assert.Equal("stop", (await Exit(15)).ClosedBy);
        Assert.True(child.WaitForExit(5000), "띄운 프로그램이 남았다");
    }

    /// <summary>끝난 뒤 줄 하나의 처리가 오래 걸려도 뒤에 남은 답을 잃지 않는다.</summary>
    [Fact]
    public async Task SlowHandling_AfterExit_KeepsTheAnswer()
    {
        _timings = _timings with { DrainQuiet = TimeSpan.FromMilliseconds(200) };
        _slow = ev => { if (ev is TurnBeganEvent) Thread.Sleep(2500); };
        await Start("sayquit fine");
        Assert.False((await Exit(15)).Cut);
        Assert.Equal("fine", (await Next<TurnEndedEvent>(seconds: 1)).Result.Text);
    }

    /// <summary>한 줄의 처리가 막 끝나고 다음 줄을 읽기 전이어도 조용한 것으로 보지 않는다. 언제 확인하는지는 시험이 정한다.</summary>
    [Fact]
    public async Task GapBetweenLines_AfterExit_KeepsTheAnswer()
    {
        var clock = new StepClock();
        _timings = _timings with { DrainClock = clock };
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _slow = ev => { if (ev is OtherEvent { Type: "last" }) { reached.Set(); release.Wait(20000); } };
        await Start($"lateanswer {Gate("go")} fine");
        Assert.True(await Task.Run(() => reached.Wait(20000)));
        await clock.Step(); // 줄 하나를 처리하는 중에 확인
        Assert.True(await clock.Armed());
        release.Set();
        await Task.Delay(100);
        await clock.Step(); // 처리는 끝났고 다음 줄은 아직인 때에 확인
        var waits = clock.Armed();
        Assert.True(await Task.WhenAny(waits, _session!.Completion) == waits && await waits, "아직 답이 오지 않았는데 끝을 알림");
        Open("go");
        Assert.Equal("fine", (await Next<TurnEndedEvent>()).Result.Text);
        Assert.False((await Exit()).Cut);
    }

    /// <summary>남은 프로그램이 쓰는 보통 글은 처리하는 중이어도 끝을 미루지 않는다.</summary>
    [Fact]
    public async Task OrphanWritesPlainText_DoesNotDelayTheEnd()
    {
        var clock = new StepClock();
        _timings = _timings with { DrainClock = clock };
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var block = false;
        _slow = ev => { if (Volatile.Read(ref block) && ev is OtherEvent { Type: "invalid" }) { reached.Set(); release.Wait(20000); } };
        await Start("leavedie");
        Assert.True(await clock.Armed()); // claude는 끝났고 남은 출력을 기다린다
        Volatile.Write(ref block, true);
        Assert.True(await Task.Run(() => reached.Wait(20000)));
        await clock.Step();
        if (await clock.Armed(500)) await clock.Step(); // 첫 확인 뒤에 읽은 JSON 줄이 있었으면 한 번 더
        var waits = await clock.Armed(500);
        release.Set();
        Assert.False(waits, "보통 글을 처리하는 동안 끝을 미룸");
    }

    /// <summary>시험이 넘기는 시계 — 기다림은 <see cref="Step"/>을 부를 때 끝난다.</summary>
    private sealed class StepClock : TimeProvider
    {
        private readonly SemaphoreSlim _armed = new(0);
        private Action? _fire;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _fire = () => callback(state);
            _armed.Release();
            return new Handle();
        }

        /// <summary>기다리는 중인가 (그럴 때까지 최대 ms).</summary>
        public async Task<bool> Armed(int ms = 20000)
        {
            if (!await _armed.WaitAsync(ms)) return false;
            _armed.Release();
            return true;
        }

        public async Task Step()
        {
            Assert.True(await _armed.WaitAsync(20000));
            _fire!();
        }

        private sealed class Handle : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => default;
        }
    }

    /// <summary>남은 프로그램이 출력을 쥐고 있어도 [중지]가 듣는다.</summary>
    [Fact]
    public async Task OrphanHoldsOutput_StopStillWorks()
    {
        var session = await Start("leavefg 30000");
        await Next<TurnBeganEvent>();
        await Task.Delay(1500);
        session.Stop();
        var exit = await Exit(15);
        Assert.Equal((true, "stop"), (exit.Cut, exit.ClosedBy));
    }

    /// <summary>정상 답 뒤 남은 프로그램이 출력을 쥐고 있어도 실행이 끝난다 (답은 잃지 않는다).</summary>
    [Fact]
    public async Task OrphanHoldsOutput_AfterAnswer_StillExits()
    {
        await Start("leave done");
        Assert.Equal("done", (await Next<TurnEndedEvent>()).Result.Text);
        Assert.False((await Exit(15)).Cut);
    }

    /// <summary>모양이 다른 줄은 건너뛰고 그 턴이 이어진다.</summary>
    [Fact]
    public async Task UnexpectedLines_AreSkipped()
    {
        await Start("odd fine");
        Assert.Equal("fine", (await Next<TurnEndedEvent>()).Result.Text);
        Assert.Null((await Exit()).Error);
    }
}
