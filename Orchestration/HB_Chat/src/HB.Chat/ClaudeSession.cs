using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;

namespace HB.Chat;

/// <summary>쉬는 실행의 상태. 응답 중 = 턴이 돌거나 보낸 말이 아직 턴을 받지 못함, 쉼 = 백그라운드 작업만 남아 말을 받음.</summary>
public enum SessionState { Responding, Idle, Closing, Exited }

/// <summary>턴 시작 (CLI가 턴마다 내는 system init — 2.1.316 실측). Auto는 쉬는 중(보낸 말 없음)에 CLI가 스스로 시작한 턴.</summary>
public sealed record TurnBeganEvent(int Turn, bool Auto) : StreamEvent;

/// <summary>
/// 턴 끝 (result). User는 그 턴에서 보낸 말의 되돌림(replay)을 봤다는 뜻 — 아니면 자동 턴이거나 이어 가기 앞의 빈 결과(ghost)다.
/// Next는 이 result 뒤의 상태 (응답 중이면 보낸 말이 아직 턴을 기다린다).
/// </summary>
public sealed record TurnEndedEvent(int Turn, bool User, ResultEvent Result, SessionState Next) : StreamEvent;

/// <summary>쉬는 중 작업 목록 (쉬기 시작 · 쉬는 중 목록이 바뀔 때).</summary>
public sealed record SessionIdleEvent(IReadOnlyList<BackgroundTask> Tasks) : StreamEvent;

/// <summary>상한이 지나 앱이 끈 작업 (프로세스 · 다른 작업은 산다).</summary>
public sealed record TaskCappedEvent(BackgroundTask Task) : StreamEvent;

/// <summary>쉬는 실행을 닫기 시작함 — By: wrapup(모두 끝내기) · cap(상한이 지난 작업을 따로 끄지 못함) · done(작업이 다 끝나 할 일 없음). Left는 그때 남은 작업 수.</summary>
public sealed record SessionClosingEvent(string By, int Left) : StreamEvent;

/// <summary>
/// 프로세스가 끝남. Cut은 응답 중(턴 도중 · 보낸 말이 턴을 받기 전)에 끝났다는 뜻 — 그 말의 턴은 결과가 없다.
/// ClosedBy는 <see cref="SessionClosingEvent.By"/> 또는 stop(중지) · null(스스로 끝남), Left는 그때 남은 작업.
/// </summary>
public sealed record SessionExit(int? ExitCode, string? Error, string? Stderr, bool Cut, string? ClosedBy, IReadOnlyList<BackgroundTask> Left);

/// <summary>말 보내기 결과: 보냄 · 응답 중이라 못 보냄(앱 대기열로) · 닫혔음(새 프로세스로).</summary>
public enum SendStatus { Sent, Busy, Closed }

/// <summary>
/// claude -p 프로세스 하나 = 쉬는 실행 (턴 여러 개). stdin · 닫기 · 작업 목록을 이 객체가 맡는다.
/// <list type="bullet">
/// <item>말은 쉬는 중에만 하나씩 보낸다 — 응답 중에 넣으면 CLI가 다음 말과 합쳐 한 턴으로 돈다 (실측).</item>
/// <item>턴은 init ~ result. 보낸 말의 uuid 되돌림이 그 사이에 왔으면 그 말의 턴이다 (<c>--replay-user-messages</c> 필요). 끝 알림과 동시에 넣은 말은
/// 자동 턴 뒤에 따로 돈다 (2.1.316 실측) — 그래서 result 수 · 보낸 말 수로 가르지 않는다.</item>
/// <item>작업 수는 CLI의 작업 목록(background_tasks_changed)을 따른다. result 뒤 작업이 남으면 쉰다. 작업이 없으면(끝났거나 원래 없음)
/// <see cref="SessionTimings.IdleGrace"/> 동안 자동 턴이 시작되지 않을 때 닫는다 — 끝 알림 뒤 init이 곧 온다 (실측 약 0.1초).</item>
/// <item>상한은 작업마다 처음 본 때부터 <see cref="SessionTimings.Cap"/>. 넘은 작업만 끈다(stop_task) — 답 · 다른 작업은 이어진다.
/// 끄지 못했는데 아직 돌면 프로세스를 닫는다 (쉬는 중이면 바로, 응답 중이면 그 턴 끝에) — 안 끝나는 작업이 프로세스를 영원히 잡지 않게.</item>
/// <item>닫기 결정과 말 받기는 같은 잠금 아래 — 닫기로 정한 뒤의 말은 <see cref="SendStatus.Closed"/>로 돌려 새 프로세스로 가게 한다.</item>
/// <item>stdin을 닫은 뒤 <see cref="SessionTimings.CloseGrace"/> 안에 안 끝나면 트리를 정리한다 (안 끝나는 백그라운드 명령이 있으면 CLI가 안 끝난다, 실측).</item>
/// </list>
/// 콜백(onEvent)은 읽기 고리 한 곳에서 차례로 부른다 (닫기 · 상한으로 끔 알림만 다른 스레드). 예외를 던지지 않는다.
/// </summary>
public sealed class ClaudeSession
{
    /// <summary>
    /// 시간 값 기본 — 시험 어셈블리가 시작할 때 한 번만 줄인다(IdleGrace 0 = 작업 없는 턴은 result에서 바로 닫음, 예전 한 실행 한 턴과 같게).
    /// 시험 하나가 바꿔야 하면 전역 대신 <see cref="StartAsync"/>에 값을 넘긴다 (시험 클래스는 함께 돈다).
    /// </summary>
    internal static SessionTimings DefaultTimings { get; set; } = new();

    /// <summary>
    /// 시간 값. Cap = 백그라운드 작업 하나의 상한, IdleGrace = 작업이 없을 때 자동 턴을 기다렸다 닫는 시간(0 이하면 result에서 바로 닫음),
    /// WriteTimeout = stdin 한 줄 쓰기 제한(넘으면 CLI가 입력을 안 읽는 것으로 보고 트리 정리 — design_main dbeb07f870),
    /// CloseGrace = stdin을 닫은 뒤 스스로 끝나기를 기다리는 시간, ControlTimeout = 제어 요청 답 기다림,
    /// DrainQuiet = 프로세스가 끝난 뒤 남은 출력이 이만큼 조용하면 더 기다리지 않음 (남은 자식이 출력을 쥐고 있을 수 있다),
    /// DrainMax = 조용하지 않아도 여기까지만 (남은 자식이 JSON 줄을 계속 쓸 수 있다), DrainClock = DrainQuiet을 재는 시계 (시험이 확인하는 때를 정한다).
    /// </summary>
    public sealed record SessionTimings
    {
        public TimeSpan Cap { get; init; } = TimeSpan.FromMinutes(RestCapMinutes);
        public TimeSpan IdleGrace { get; init; } = TimeSpan.FromSeconds(3);
        public TimeSpan WriteTimeout { get; init; } = TimeSpan.FromSeconds(15);
        public TimeSpan CloseGrace { get; init; } = TimeSpan.FromSeconds(10);
        public TimeSpan ControlTimeout { get; init; } = TimeSpan.FromSeconds(15);
        public TimeSpan DrainQuiet { get; init; } = TimeSpan.FromSeconds(2);
        public TimeSpan DrainMax { get; init; } = TimeSpan.FromSeconds(10);
        public TimeProvider DrainClock { get; init; } = TimeProvider.System;
    }

    /// <summary>작업이 다 끝난 뒤 자동 턴(init)을 기다리는 최소 시간.</summary>
    private static readonly TimeSpan AutoTurnWait = TimeSpan.FromSeconds(1);

    /// <summary>상한 시계의 최소 간격 — 시계가 시각보다 조금 먼저 울려도 헛돌지 않게.</summary>
    private static readonly TimeSpan MinCapWait = TimeSpan.FromMilliseconds(20);

    /// <summary>상한 시계의 최대 간격 — 화면에 보인 시각은 벽시계라, PC가 자다 깨도 그 시각에 맞게 자주 다시 본다.</summary>
    private static readonly TimeSpan MaxCapWait = TimeSpan.FromMinutes(1);

    /// <summary>끄지 못한 작업이 스스로 끝나 목록에서 빠지는지 더 보는 시간 — CLI도 명령을 최대 2시간에 끊어 두 제한이 겹칠 수 있다.</summary>
    private static readonly TimeSpan StopRecheck = TimeSpan.FromSeconds(1);

    /// <summary>백그라운드 작업 하나의 상한 (분) — 방 규칙 · 승인 카드에도 보인다.</summary>
    public const int RestCapMinutes = 120;

    private readonly SessionTimings _t;
    private readonly Process _proc;
    private readonly ClaudeRunner.StdinWriter _input;
    private readonly Action<StreamEvent> _onEvent;
    private readonly Func<ToolPermission, CancellationToken, Task<string>>? _onPermission;
    private readonly CancellationTokenSource _life = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _asks = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ControlResponseEvent>> _controls = new();
    private readonly TaskCompletionSource<SessionExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private readonly Timer _capTimer;
    private readonly Timer _idleTimer;

    // 아래는 _gate 안에서만
    private SessionState _state = SessionState.Responding;
    private string? _pending;       // 보냈는데 아직 되돌림을 못 본 말의 uuid
    private int _turn;
    private bool _inTurn;
    private bool _turnUser;
    private IReadOnlyList<BackgroundTask> _tasks = [];
    private readonly Dictionary<string, TaskCap> _caps = new(StringComparer.Ordinal); // 도는 작업마다
    private string? _closeAtTurnEnd; // 응답 중 받은 닫기 (지금 끝내기 · 설정 바뀜) — 그 턴 끝에
    private string? _closedBy;
    private IReadOnlyList<BackgroundTask> _closedLeft = [];
    private int _controlSeq;

    /// <summary>줄 처리와 "더 받지 않기로 함"을 가른다 — 끝을 알린 뒤 늦은 줄이 상태 · 화면을 바꾸지 않게.</summary>
    private readonly Lock _lineGate = new();
    private bool _abandoned;    // _lineGate 안에서만
    private int _linesRead;     // JSON 줄을 읽을 때와 처리를 끝낼 때마다 하나씩 (남은 자식이 쓰는 보통 글은 세지 않는다)
    private volatile bool _handling; // 줄 하나를 처리하는 중 — 오래 걸려도 조용한 것이 아니다
    private string? _readError;

    /// <summary>트리를 끝내는 중에 Process를 정리하지 않게 — claude가 먼저 죽어 끝 처리가 정리하면 자식을 찾던 Kill이 그만둬 띄운 프로그램이 남는다.</summary>
    private readonly Lock _killGate = new();

    private ClaudeSession(Process proc, Action<StreamEvent> onEvent, Func<ToolPermission, CancellationToken, Task<string>>? onPermission, SessionTimings timings)
    {
        _t = timings;
        _proc = proc;
        _input = new ClaudeRunner.StdinWriter(proc.StandardInput);
        _onEvent = onEvent;
        _onPermission = onPermission;
        _capTimer = new Timer(_ => CapReached());
        _idleTimer = new Timer(_ => IdleCheck());
    }

    /// <summary>지금 상태.</summary>
    public SessionState State { get { lock (_gate) return _state; } }

    /// <summary>지금 백그라운드 작업 목록 (CLI가 마지막으로 알린 것).</summary>
    public IReadOnlyList<BackgroundTask> Tasks { get { lock (_gate) return _tasks; } }

    /// <summary>작업 하나의 상한. Stopping = 끄기를 보냄, Stuck = 끄지 못했는데 아직 돈다.</summary>
    private sealed class TaskCap(DateTimeOffset at)
    {
        public readonly DateTimeOffset At = at;
        public bool Stopping;
        public bool Stopped; // 앱이 끄는 중에 껐다는 끝 알림(stopped)이 왔다
        public bool Stuck;
    }

    /// <summary>프로세스가 끝나면 완료된다.</summary>
    public Task<SessionExit> Completion => _exit.Task;

    /// <summary>
    /// 띄우고 첫 말을 보낸다. 띄우지 못했거나 첫 말을 쓰지 못하면 (null, 오류). 인자에 <c>--replay-user-messages</c>가 있어야 턴을 가른다
    /// (없으면 모든 턴이 User=false로 보인다).
    /// </summary>
    public static async Task<(ClaudeSession? Session, string? Error)> StartAsync(ProcessSpec spec, string prompt, Action<StreamEvent> onEvent,
        Func<ToolPermission, CancellationToken, Task<string>>? onPermission, SessionTimings? timings = null)
    {
        // 되돌림 없이는 보낸 말이 턴을 받았는지 몰라 응답 중에서 나오지 못한다 — 인자를 만드는 쪽의 실수를 여기서 막는다
        if (!spec.Args.Contains(ReplayFlag, StringComparer.Ordinal)) return (null, $"내부 오류: 쉬는 실행에는 {ReplayFlag} 인자가 필요해요.");
        var proc = new Process { StartInfo = ClaudeRunner.StartInfo(spec) };
        try
        {
            if (!proc.Start())
            {
                proc.Dispose();
                return (null, "프로세스를 시작하지 못했어요.");
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            proc.Dispose();
            return (null, $"실행 실패: {ex.Message}");
        }
        var session = new ClaudeSession(proc, onEvent, onPermission, timings ?? DefaultTimings);
        var uuid = Guid.NewGuid().ToString("D");
        lock (session._gate) session._pending = uuid;
        _ = session.ReadLoopAsync();
        // 쓰지 못했으면 프로세스가 끝났거나 정리됐다 — 읽기 고리가 끝(Cut)을 알린다
        if (await session.WriteAsync(ClaudeRunner.InitializeLine)) await session.WriteAsync(ClaudeRunner.UserLine(prompt, uuid));
        return (session, null);
    }

    /// <summary>사용자 말 되돌림 인자 — 반드시 있어야 한다 (띄우는 쪽이 <see cref="WithReplay"/>로 붙인다).</summary>
    public const string ReplayFlag = "--replay-user-messages";

    /// <summary>되돌림 인자를 붙인다 — 시험용 실행기(ProcessFactory)가 만든 인자에도.</summary>
    internal static ProcessSpec WithReplay(ProcessSpec spec) =>
        spec.Args.Contains(ReplayFlag, StringComparer.Ordinal) ? spec : spec with { Args = [.. spec.Args, ReplayFlag] };

    /// <summary>
    /// 쉬는 중이면 말을 보낸다. 응답 중이면 <see cref="SendStatus.Busy"/>(앱 대기열에 두고 다음 쉼에), 닫는 중 · 끝났으면 <see cref="SendStatus.Closed"/>(새 프로세스로).
    /// 쓰기에 실패하면(제한 시간이면 트리 정리) <see cref="SendStatus.Closed"/> — 받지 않은 말로 치고 끝(Cut)에 세지 않는다.
    /// </summary>
    public async Task<SendStatus> SendAsync(string prompt)
    {
        var uuid = Guid.NewGuid().ToString("D");
        lock (_gate)
        {
            if (_state is SessionState.Closing or SessionState.Exited) return SendStatus.Closed;
            if (_state != SessionState.Idle) return SendStatus.Busy;
            _state = SessionState.Responding;
            _pending = uuid;
            _idleTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        if (await WriteAsync(ClaudeRunner.UserLine(prompt, uuid))) return SendStatus.Sent;
        // 받지 않은 말로 친다 — 부른 쪽이 새 프로세스로 다시 보내므로 이 실행의 끝(Cut)에 다시 세지 않는다
        lock (_gate)
        {
            if (_pending == uuid) _pending = null;
        }
        return SendStatus.Closed;
    }

    /// <summary>모델을 바꾼다 — 다음 턴부터 (set_model, 2.1.316 실측: 프로세스를 안 죽이고 작업도 산다). 답이 성공이면 true.</summary>
    public async Task<bool> SetModelAsync(string model) =>
        await ControlAsync(new { subtype = "set_model", model }) is { Ok: true };

    /// <summary>추론 강도를 바꾼다 — 다음 턴부터, 세션 한정 (apply_flag_settings effortLevel, 2.1.316 실측: 출처 flagSettings). null이면 강도 지정을 뺀다(CLI 문구: "string or null").</summary>
    public async Task<bool> SetEffortAsync(string? effort) =>
        await ControlAsync(new { subtype = "apply_flag_settings", settings = new { effortLevel = effort } }) is { Ok: true };

    /// <summary>작업 하나를 끝낸다 (stop_task, 2.1.316 실측: 바로 stopped 끝 알림 · 자동 턴 없음 · 프로세스는 산다).</summary>
    public async Task<bool> StopTaskAsync(string taskId) =>
        await ControlAsync(new { subtype = "stop_task", task_id = taskId }) is { Ok: true };

    /// <summary>
    /// 지금 답만 멈춘다 (interrupt, 2.1.316 실측 2026-11-04: 곧바로 성공 답 · 도는 전경 도구는 거절 · 그 턴은 result error_during_execution,
    /// 백그라운드 작업은 산다 · 프로세스도 산다). 답이 성공이면 true.
    /// </summary>
    public async Task<bool> InterruptAsync() =>
        await ControlAsync(new { subtype = "interrupt" }) is { Ok: true };

    /// <summary>
    /// 보낸 사용자 말을 CLI가 받아(되돌림을 봄) 그 턴을 답하는 중이면 interrupt를 보내기 시작해 그 답을, 아니면 null —
    /// 자동 턴 · 받기 전의 말 · 쉬는 중에는 보내지 않는다 (/self-review 42c732f7d3 C1 · C2: 다른 턴을 멈추거나, 받기 전이라 무시됐다).
    /// 쓰기는 이 호출 안에서 시작된다(입력 줄 잠금을 먼저 잡음) — 그 뒤에 보내는 말은 interrupt 줄 다음에 들어간다.
    /// </summary>
    public Task<bool>? InterruptUserTurn()
    {
        lock (_gate)
            if (!AnsweringUserLocked) return null;
        return InterruptAsync();
    }

    /// <summary>보낸 사용자 말을 CLI가 받아 그 턴을 답하는 중인가 (끼어들기를 interrupt로 할 수 있는 때).</summary>
    public bool AnsweringUser { get { lock (_gate) return AnsweringUserLocked; } }

    private bool AnsweringUserLocked => _state == SessionState.Responding && _inTurn && _turnUser && _pending is null;

    /// <summary>제어 요청 하나 — 답(또는 제한 시간 · 프로세스 끝이면 null).</summary>
    internal async Task<ControlResponseEvent?> ControlAsync(object request, TimeSpan? timeout = null)
    {
        string id;
        lock (_gate)
        {
            if (_state == SessionState.Exited) return null;
            id = "hbchat_c" + ++_controlSeq;
        }
        var answer = new TaskCompletionSource<ControlResponseEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        _controls[id] = answer;
        try
        {
            if (!await WriteAsync(ClaudeRunner.ControlLine(id, request))) return null;
            var done = await Task.WhenAny(answer.Task, Task.Delay(timeout ?? _t.ControlTimeout, _life.Token)).ConfigureAwait(false);
            return done == answer.Task ? answer.Task.Result : null;
        }
        catch (OperationCanceledException)
        {
            return answer.Task.IsCompletedSuccessfully ? answer.Task.Result : null;
        }
        finally
        {
            _controls.TryRemove(id, out _);
        }
    }

    /// <summary>
    /// 모두 끝낸다 (화면 "지금 끝내기"): 쉬는 중이면 바로 stdin을 닫고 유예 뒤 트리 정리, 응답 중이면 그 턴 끝에 (턴을 자르지 않는다 — 자르려면 <see cref="Stop"/>).
    /// 이미 닫는 중 · 끝났으면 false.
    /// </summary>
    public bool WrapUp()
    {
        lock (_gate)
        {
            if (_state == SessionState.Responding)
            {
                _closeAtTurnEnd ??= "wrapup";
                return true;
            }
        }
        return Close("wrapup", onlyIdle: true);
    }

    /// <summary>
    /// 작업째 끝낸다 — 응답 중이면 그 턴을 자르지 않고 턴 끝에 (설정 바꾸기 확인 · 권한 낮춤, /self-review af6ffa3da5 C1), 아니면 바로 트리 정리.
    /// by는 끝 알림의 ClosedBy.
    /// </summary>
    public void EndAfterTurn(string by)
    {
        lock (_gate)
        {
            if (_state == SessionState.Responding)
            {
                _closeAtTurnEnd = by;
                return;
            }
        }
        Stop(by);
    }

    /// <summary>바로 트리를 끝낸다 (중지 · 끼어들기 · 앱 종료). 응답 중이었으면 끝 알림의 Cut이 참. by는 끝 알림의 ClosedBy (설정 바뀜이면 "settings").</summary>
    public void Stop(string by = "stop")
    {
        lock (_gate)
        {
            if (_state == SessionState.Exited) return;
            if (_closedBy is null)
            {
                _closedBy = by;
                _closedLeft = _tasks;
            }
            if (_state != SessionState.Responding) _state = SessionState.Closing;
        }
        KillTree();
    }

    private bool Close(string by, bool onlyIdle)
    {
        int left;
        lock (_gate)
        {
            if (_state is SessionState.Closing or SessionState.Exited) return false;
            if (onlyIdle && _state != SessionState.Idle) return false;
            left = MarkClosing(by);
        }
        FinishClosing(by, left);
        return true;
    }

    /// <summary>닫기로 정한다 (잠금 안에서) — 그 뒤의 말은 <see cref="SendStatus.Closed"/>. 남은 작업 수를 돌려준다.</summary>
    private int MarkClosing(string by)
    {
        _state = SessionState.Closing;
        _closedBy ??= by;
        _closedLeft = _tasks;
        _idleTimer.Change(Timeout.Infinite, Timeout.Infinite);
        _capTimer.Change(Timeout.Infinite, Timeout.Infinite);
        return _tasks.Count;
    }

    private void FinishClosing(string by, int left)
    {
        Emit(new SessionClosingEvent(by, left));
        _ = CloseInputAsync(killLater: true);
    }

    private async Task CloseInputAsync(bool killLater)
    {
        await _input.CloseAsync();
        if (!killLater) return;
        try
        {
            await Task.Delay(_t.CloseGrace, _life.Token);
            KillTree();
        }
        catch (OperationCanceledException) { } // 그 전에 끝남
    }

    /// <summary>가장 먼저 다 되는 작업에 시계를 맞춘다 (잠금 안에서).</summary>
    private void ArmCap()
    {
        var waiting = _caps.Values.Where(c => !c.Stopping).ToList();
        if (waiting.Count == 0)
        {
            _capTimer.Change(Timeout.Infinite, Timeout.Infinite);
            return;
        }
        var left = waiting.Min(c => c.At) - DateTimeOffset.Now;
        _capTimer.Change(left < MinCapWait ? MinCapWait : left > MaxCapWait ? MaxCapWait : left, Timeout.InfiniteTimeSpan);
    }

    private void CapReached()
    {
        List<(BackgroundTask Task, TaskCap Cap)> due;
        lock (_gate)
        {
            if (_state is SessionState.Closing or SessionState.Exited) return;
            var now = DateTimeOffset.Now;
            due = [.. _tasks.Select(t => (Task: t, Cap: _caps[t.TaskId])).Where(d => !d.Cap.Stopping && d.Cap.At <= now)];
            foreach (var d in due) d.Cap.Stopping = true;
            ArmCap();
        }
        foreach (var d in due) _ = StopCappedAsync(d.Task, d.Cap);
    }

    /// <summary>상한이 지난 작업 하나를 끈다. 못 껐는데 아직 돌면 프로세스를 닫는다 — 응답 중이면 턴을 자르지 않고 그 끝에 (<see cref="AfterResult"/>).</summary>
    private async Task StopCappedAsync(BackgroundTask task, TaskCap cap)
    {
        // 껐다는 답보다 목록이 먼저 온다 (2.1.355 실측) — 답은 성공인데 목록에 남았으면 못 끈 것으로 본다
        var stopped = await StopTaskAsync(task.TaskId);
        if (!stopped || Runs()) await Task.Delay(StopRecheck);
        int? closing = null;
        lock (_gate)
        {
            if (Runs())
            {
                cap.Stuck = true;
                if (_state != SessionState.Idle) return;
                closing = MarkClosing("cap");
            }
        }
        if (closing is { } left) FinishClosing("cap", left);
        else if (stopped || cap.Stopped) Emit(new TaskCappedEvent(task)); // 끄기의 답은 늦거나 안 올 수 있다. 둘 다 아니면 그사이 스스로 끝났다

        // 같은 ID로 다시 도는 작업은 새 상한을 갖는다
        bool Runs() { lock (_gate) return _caps.GetValueOrDefault(task.TaskId) == cap; }
    }

    private void IdleCheck()
    {
        int left;
        lock (_gate)
        {
            if (_state != SessionState.Idle || _tasks.Count > 0 || _inTurn) return;
            left = MarkClosing("done");
        }
        FinishClosing("done", left);
    }

    /// <summary>한 줄 쓰기 — 제한 시간 안에 못 쓰면 트리를 정리한다. 닫힌 뒤의 쓰기는 버리고 false.</summary>
    private async Task<bool> WriteAsync(string line)
    {
        var write = _input.WriteAsync(line);
        if (await Task.WhenAny(write, Task.Delay(_t.WriteTimeout)).ConfigureAwait(false) != write)
        {
            KillTree();
            return false;
        }
        return await write;
    }

    private void KillTree()
    {
        lock (_killGate) ClaudeRunner.Kill(_proc);
    }

    private void Emit(StreamEvent ev)
    {
        try { _onEvent(ev); } catch { /* 화면 쪽 실패가 실행을 멈추지 않게 */ }
    }

    /// <summary>출력을 끝까지 읽어 줄마다 처리한다. 예외를 던지지 않는다 — 읽지 못하면 프로세스를 끝낸다 (살려 두면 턴이 끝나지 않는다).</summary>
    private async Task ReadLinesAsync(StreamReader output)
    {
        try
        {
            while (await output.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length > ClaudeRunner.MaxLineChars)
                {
                    _readError = "출력 한 줄이 너무 길어 실행을 끝냈어요.";
                    KillTree();
                    return;
                }
                var ev = StreamParser.Parse(line);
                if (ev is null) continue;
                lock (_lineGate)
                {
                    if (_abandoned) continue; // 끝을 알린 뒤 — 남은 자식이 막히지 않게 읽기만 한다
                    var counts = ev is not OtherEvent { Type: "invalid" };
                    if (counts) Interlocked.Increment(ref _linesRead);
                    _handling = counts;
                    try
                    {
                        if (!Handle(ev)) continue;
                        Emit(ev);
                        if (ev is ResultEvent r) AfterResult(r);
                    }
                    finally
                    {
                        if (counts) Interlocked.Increment(ref _linesRead);
                        _handling = false;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _readError ??= $"출력 읽기 실패: {ex.Message}";
            KillTree();
        }
    }

    /// <summary>
    /// 읽기를 돌리고 프로세스가 끝나면 끝을 알린다. 끝은 프로세스로 정한다 — claude가 띄운 프로그램이 출력을 물려받아 쥐고 있으면
    /// 출력은 닫히지 않는다 (그것까지 기다리면 방이 "실행 중"에 멈추고 중지도 듣지 않는다). 남은 프로그램은 끝내지 않는다.
    /// </summary>
    private async Task ReadLoopAsync()
    {
        var errors = new ClaudeRunner.TailText(ClaudeRunner.MaxStderrChars);
        var stderrTask = errors.ReadAsync(_proc.StandardError);
        var lines = ReadLinesAsync(_proc.StandardOutput);
        var exited = _proc.WaitForExitAsync(CancellationToken.None);
        await Task.WhenAny(lines, exited);
        if (!exited.IsCompleted)
        {
            // 출력을 닫고도 안 끝나면 유예 뒤 정리한다
            _ = CloseInputAsync(killLater: true);
            await exited;
        }
        var drained = Task.WhenAll(lines, stderrTask);
        var draining = Stopwatch.StartNew();
        // _handling을 먼저 읽는다 — 나중에 읽으면 그 사이 끝난 처리를 놓쳐, 다음 줄을 읽기 직전을 조용한 것으로 본다
        for (int seen = -1, now; !drained.IsCompleted && draining.Elapsed < _t.DrainMax && (_handling | (now = Volatile.Read(ref _linesRead)) != seen); seen = now)
            await Task.WhenAny(drained, Task.Delay(_t.DrainQuiet, _t.DrainClock));
        lock (_lineGate) _abandoned = true;
        // 남은 자식이 stdin도 쥐고 있으면 쓰다 만 줄이 잠금을 놓지 않는다 — 닫기를 끝까지 기다리지 않는다
        await Task.WhenAny(_input.CloseAsync(), Task.Delay(_t.DrainQuiet));
        var error = _readError;
        var stderr = errors.Text;
        bool cut;
        string? by;
        IReadOnlyList<BackgroundTask> left;
        lock (_gate)
        {
            cut = _state == SessionState.Responding && (_inTurn || _pending is not null);
            _state = SessionState.Exited;
            by = _closedBy;
            left = _closedLeft;
            _idleTimer.Dispose();
            _capTimer.Dispose();
        }
        _life.Cancel();
        foreach (var ask in _asks.Values)
            try { ask.Cancel(); } catch (ObjectDisposedException) { }
        int? code = null;
        try { code = _proc.ExitCode; } catch (InvalidOperationException) { }
        lock (_killGate) _proc.Dispose();
        _exit.TrySetResult(new SessionExit(code, error, string.IsNullOrWhiteSpace(stderr) ? null : stderr, cut, by, left));
    }

    /// <summary>줄 하나의 상태 반영. false면 화면에 넘기지 않는다 (제어 요청 · 앱 제어 요청의 답).</summary>
    private bool Handle(StreamEvent ev)
    {
        switch (ev)
        {
            case ControlRequestEvent control:
                var ask = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
                if (!_asks.TryAdd(control.RequestId, ask))
                {
                    ask.Dispose(); // 같은 ID가 아직 답을 기다린다
                    return false;
                }
                _ = ClaudeRunner.AnswerAsync(_input, control, _onPermission, _asks, ask, _life.Token);
                return false;
            case ControlCancelEvent cancel:
                if (_asks.TryGetValue(cancel.RequestId, out var withdrawn))
                    try { withdrawn.Cancel(); } catch (ObjectDisposedException) { }
                return false;
            case ControlResponseEvent response:
                if (_controls.TryGetValue(response.RequestId, out var waiting)) waiting.TrySetResult(response);
                return false;
            case InitEvent:
                bool auto;
                int turn;
                lock (_gate)
                {
                    auto = _state == SessionState.Idle;
                    if (auto) _state = SessionState.Responding;
                    _inTurn = true;
                    _turnUser = false;
                    turn = ++_turn;
                    _idleTimer.Change(Timeout.Infinite, Timeout.Infinite);
                }
                Emit(new TurnBeganEvent(turn, auto));
                return true;
            case ReplayEvent replay:
                lock (_gate)
                {
                    if (replay.Uuid is not null && replay.Uuid == _pending)
                    {
                        _pending = null;
                        _turnUser = true;
                    }
                }
                return true;
            case TaskEvent { Phase: "done", Status: "stopped" } ended: // 작업이 목록에서 빠지기 전에 온다 (2.1.355 실측)
                lock (_gate)
                    if (_caps.GetValueOrDefault(ended.TaskId) is { Stopping: true } capped) capped.Stopped = true;
                return true;
            case BackgroundTasksEvent list:
                IReadOnlyList<BackgroundTask> tasks;
                bool idle;
                lock (_gate)
                {
                    _tasks = list.Tasks;
                    foreach (var gone in _caps.Keys.Except(_tasks.Select(t => t.TaskId)).ToList()) _caps.Remove(gone);
                    foreach (var t in _tasks) _caps.TryAdd(t.TaskId, new TaskCap(DateTimeOffset.Now + _t.Cap));
                    if (_state is not (SessionState.Closing or SessionState.Exited)) ArmCap();
                    (tasks, idle) = (_tasks, _state == SessionState.Idle);
                    // 쉬는 중 작업이 다 빠졌다 = 끝 알림 — 곧 자동 턴이 온다 (실측 약 0.1초). IdleGrace가 0이어도 그만큼은 기다린다
                    if (idle && tasks.Count == 0) _idleTimer.Change(_t.IdleGrace > AutoTurnWait ? _t.IdleGrace : AutoTurnWait, Timeout.InfiniteTimeSpan);
                }
                if (idle) Emit(new SessionIdleEvent(tasks));
                return true;
            default:
                return true;
        }
    }

    /// <summary>result 뒤: 보낸 말이 아직 턴을 못 받았으면 응답 중 그대로, 상한이 지난 작업을 끄지 못했으면 닫기, 아니면 쉼 (작업이 없으면 자동 턴을 잠깐 기다렸다 닫음).</summary>
    private void AfterResult(ResultEvent result)
    {
        int turn;
        bool user;
        SessionState next;
        IReadOnlyList<BackgroundTask> tasks;
        string? closeBy = null;
        var left = 0;
        lock (_gate)
        {
            turn = _turn;
            user = _turnUser;
            _inTurn = false;
            _turnUser = false;
            if (_state == SessionState.Responding && _pending is null)
            {
                // 닫기는 TurnEnded를 내기 전에 정한다 — 그 알림을 받고 바로 보낸 말이 닫히는 프로세스로 가지 않게
                if (_closeAtTurnEnd is { } pendingBy) closeBy = pendingBy;
                else if (_caps.Values.Any(c => c.Stuck)) closeBy = "cap";
                else if (_tasks.Count == 0 && _t.IdleGrace <= TimeSpan.Zero) closeBy = "done";
                else
                {
                    _state = SessionState.Idle;
                    if (_tasks.Count == 0) _idleTimer.Change(_t.IdleGrace, Timeout.InfiniteTimeSpan);
                }
                if (closeBy is not null) left = MarkClosing(closeBy);
            }
            next = _state;
            tasks = _tasks;
        }
        Emit(new TurnEndedEvent(turn, user, result, next));
        if (closeBy is not null) FinishClosing(closeBy, left);
        else if (next == SessionState.Idle) Emit(new SessionIdleEvent(tasks));
    }
}
