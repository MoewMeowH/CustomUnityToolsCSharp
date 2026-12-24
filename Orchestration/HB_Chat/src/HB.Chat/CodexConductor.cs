using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HB.Chat;

/// <summary>Codex 지휘자 한 턴의 입력 (<see cref="CodexConductor.RunAsync"/>).</summary>
/// <param name="Overrides">app-server 실행 인자 <c>-c 키=값</c> — 사용자 설정을 기동 때부터 덮는 값.</param>
/// <param name="Env">app-server 환경에 더할 값 (MCP 자식이 env_vars로 물려받는다).</param>
public sealed record CodexTurnSpec(
    string Workspace, string? Model, string? Effort, string ApprovalPolicy, string? Sandbox,
    string? ThreadId, string Rules, string Input,
    IReadOnlyList<string> Overrides, IReadOnlyDictionary<string, string> Env);

/// <summary>실행기가 부르는 쪽 — 설정 모양 · 알림 · 서버 요청(승인)을 맡는다.</summary>
public interface ICodexTurnHost
{
    /// <summary>
    /// <c>config/read</c>로 받은 실효 설정 → 스레드 config와 켜져 있어야 할 MCP 서버 이름(그 밖의 서버가 켜져 있으면 턴을 시작하지 않는다).
    /// 턴을 시작하지 않을 까닭이 있으면 Refusal.
    /// </summary>
    (JsonObject? Config, IReadOnlySet<string> Expected, string? Refusal) ShapeConfig(JsonObject effective);

    /// <summary>
    /// <c>turn/start</c> 응답을 받음 — 말과 규칙이 이 스레드에 들어간 것이 확인됐다. 턴이 끝나기를 기다리지 않고 바로 부른다
    /// (앱이 꺼지면 그 뒤를 기록할 틈이 없다). 응답을 받지 못한 채 끝나면 부르지 않는다.
    /// </summary>
    void OnTurnStarted(string threadId);

    /// <summary>알림 하나 (stdout 읽기 작업에서 바로 부른다 — 가벼운 일만).</summary>
    void OnNotification(string method, JsonObject p);

    /// <summary>서버 요청(승인 · 질문) 하나의 답 result. 읽기 작업을 막지 않게 따로 돈다. ct는 턴이 끝나거나 중지되면 취소된다.</summary>
    Task<JsonNode> OnServerRequestAsync(string method, JsonObject p, CancellationToken ct);
}

/// <summary>띄운 app-server (테스트는 메모리 파이프로 바꾼다).</summary>
public interface ICodexProcess : IDisposable
{
    TextWriter Input { get; }
    TextReader Output { get; }

    /// <summary>stderr 끝부분 — 프로세스가 끝나면 완료.</summary>
    Task<string> ErrorTail { get; }

    void CloseInput();
    Task<bool> WaitExitAsync(TimeSpan timeout);

    /// <summary>프로세스 트리째 끝낸다.</summary>
    void Kill();
}

/// <summary>app-server를 띄우는 방법 (인자 · 작업 폴더 · 더할 환경).</summary>
public delegate ICodexProcess CodexProcessStarter(IReadOnlyList<string> args, string workingDirectory, IReadOnlyDictionary<string, string> env);

/// <summary>
/// 한 턴의 결과. Delivered = 입력이 스레드에 들어갔거나(<c>turn/start</c> 응답을 받음 — 그 뒤 실패 · 중지여도) 들어갔을 수 있음(보낸 뒤 응답 없이 중지).
/// 받은 것이 확실한 때는 <see cref="ICodexTurnHost.OnTurnStarted"/>.
/// ThreadId는 Delivered일 때만 (섞임 검사에 걸린 새 스레드를 방에 남기지 않는다). ResumeError는 <c>thread/resume</c>이 오류로 끝났을 때 그 글.
/// </summary>
public sealed record CodexTurnOutcome(RunResult Result, string? ThreadId, bool Delivered, string? ResumeError);

/// <summary>JSON-RPC 오류 응답.</summary>
public sealed class CodexRpcException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>app-server가 끝났거나 읽을 수 없는 줄을 보냈다.</summary>
public sealed class CodexClosedException(string message) : Exception(message);

/// <summary>
/// 혼자 쓰는 Codex 지휘자 방의 한 턴: 턴마다 <c>codex app-server</c>(stdio JSON-RPC)를 띄우고 턴이 끝나면 닫는다.
/// initialize → config/read(사용자 · 프로젝트 층이 합쳐진 실효 설정 — 호스트가 끌 MCP를 고른다) → thread/start · resume →
/// 섞임 검사(켜진 MCP · 훅) → turn/start → turn/completed. 서버 요청(승인)은 호스트가 따로 답하고 읽기 작업은 기다리지 않는다.
/// 시간 상한은 없다(Claude 방과 같음) — 기동 요청만 <see cref="StartupLimit"/>. 예외를 던지지 않고 실패는 결과로 돌려준다.
/// </summary>
public static class CodexConductor
{
    /// <summary>initialize ~ turn/start 응답까지의 상한.</summary>
    public static TimeSpan StartupLimit { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>중지 뒤 turn/interrupt의 turn/completed를 기다리는 시간.</summary>
    public static readonly TimeSpan InterruptWait = TimeSpan.FromSeconds(5);

    /// <summary>stdin을 닫은 뒤 스스로 끝나기를 기다리는 시간 — 넘으면 트리째 끝낸다.</summary>
    public static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(3);

    /// <summary>stdin 한 줄 쓰기 상한 — app-server가 읽지 않아 파이프가 차면 넘는다. 넘으면 트리째 끝낸다 (기동 제한 · 중지도 막힌 쓰기는 풀지 못한다).</summary>
    public static TimeSpan WriteLimit { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// app-server에서 끄는 기능 — 훅 · 플러그인 · 앱(커넥터) · 브라우저 · 컴퓨터 조작 (사용자 · 프로젝트 설정의 것이 섞이지 않게, 확정 9).
    /// </summary>
    public static readonly IReadOnlyList<string> DisabledFeatures =
        ["hooks", "plugins", "remote_plugin", "apps", "browser_use", "browser_use_external", "computer_use", "in_app_browser"];

    /// <summary>app-server 인자: <c>app-server --disable …</c> + 덮는 값 <c>-c 키=값</c>.</summary>
    public static IReadOnlyList<string> Args(IReadOnlyList<string> overrides)
    {
        var args = new List<string> { "app-server" };
        foreach (var feature in DisabledFeatures) args.AddRange(["--disable", feature]);
        foreach (var o in overrides) args.AddRange(["-c", o]);
        return args;
    }

    public static async Task<CodexTurnOutcome> RunAsync(CodexTurnSpec spec, ICodexTurnHost host, CodexProcessStarter start, CancellationToken stop)
    {
        ICodexProcess proc;
        try
        {
            proc = start(Args(spec.Overrides), spec.Workspace, spec.Env);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return Fail($"Codex 실행 실패: {ex.Message}", notStarted: true);
        }
        using var session = new Session(proc, host);
        session.Start();
        string? thread = null;
        var delivered = false;
        try
        {
            string turnId;
            using (var startup = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                startup.CancelAfter(StartupLimit);
                try
                {
                    await session.CallAsync("initialize", new JsonObject { ["clientInfo"] = new JsonObject { ["name"] = "hb_chat", ["version"] = "1" } }, startup.Token);
                    await session.NotifyAsync("initialized");
                    var read = await session.CallAsync("config/read", new JsonObject { ["cwd"] = spec.Workspace, ["includeLayers"] = true }, startup.Token);
                    // 모양이 다르면 끌 서버 · 섞이는 키를 못 보므로 시작하지 않는다 (빈 설정으로 보면 검사가 조용히 통과한다)
                    if (read["config"] is not JsonObject effective) return Fail("Codex 설정 응답(config/read) 모양이 달라 시작하지 않았습니다.", notStarted: true);
                    var (config, expected, refusal) = host.ShapeConfig(effective);
                    if (refusal is not null || config is null) return Fail(refusal ?? "Codex 설정을 읽지 못했습니다.", notStarted: true);

                    var threadParams = new JsonObject
                    {
                        ["cwd"] = spec.Workspace,
                        ["approvalPolicy"] = spec.ApprovalPolicy,
                        ["approvalsReviewer"] = "user",
                        ["config"] = config,
                    };
                    if (spec.Sandbox is not null) threadParams["sandbox"] = spec.Sandbox;
                    if (!string.IsNullOrWhiteSpace(spec.Model)) threadParams["model"] = spec.Model;
                    JsonNode started;
                    if (spec.ThreadId is null)
                    {
                        threadParams["developerInstructions"] = spec.Rules;
                        started = await session.CallAsync("thread/start", threadParams, startup.Token);
                    }
                    else
                    {
                        threadParams["threadId"] = spec.ThreadId;
                        threadParams["excludeTurns"] = true;
                        try { started = await session.CallAsync("thread/resume", threadParams, startup.Token); }
                        catch (CodexRpcException ex)
                        {
                            return new CodexTurnOutcome(Failed($"이어 가던 Codex 대화를 열지 못했습니다: {ex.Message}", notStarted: true), null, false, ex.Message);
                        }
                    }
                    var newThread = (string?)started["thread"]?["id"];
                    if (string.IsNullOrEmpty(newThread)) return Fail("Codex가 스레드 ID를 주지 않았습니다.", notStarted: true);

                    // 섞임 검사 (확정 9): 이번 방이 붙이지 않은 MCP가 켜져 있거나 훅이 있으면 시작하지 않는다
                    var stray = new List<string>();
                    string? cursor = null;
                    var pages = 0;
                    do
                    {
                        // threadId가 없으면 스레드 config(끈 서버)가 아닌 사용자 설정 그대로의 상태가 온다 (실제 codex 0.177.3)
                        var p = new JsonObject { ["threadId"] = newThread };
                        if (cursor is not null) p["cursor"] = cursor;
                        var list = await session.CallAsync("mcpServerStatus/list", p, startup.Token);
                        if (list["data"] is not JsonArray servers) return Fail("Codex MCP 상태 응답 모양이 달라 시작하지 않았습니다.", notStarted: true);
                        foreach (var s in servers)
                            if ((string?)s?["name"] is { } name && (string?)s["runtimeStatus"] != "disabled" && !expected.Contains(name))
                                stray.Add(name);
                        cursor = (string?)list["nextCursor"];
                    }
                    while (cursor is { Length: > 0 } && ++pages < 100);
                    var hooks = await session.CallAsync("hooks/list", new JsonObject { ["threadId"] = newThread }, startup.Token);
                    if (hooks["data"] is not JsonArray hookEntries) return Fail("Codex 훅 목록 응답 모양이 달라 시작하지 않았습니다.", notStarted: true);
                    foreach (var entry in hookEntries)
                        foreach (var hook in entry?["hooks"] as JsonArray ?? [])
                            stray.Add("훅 " + ((string?)hook?["event"] ?? (string?)hook?["name"] ?? "?"));
                    if (stray.Count > 0)
                        return Fail($"사용자 Codex 설정의 MCP · 훅이 꺼지지 않아 멈췄습니다: {string.Join(", ", stray.Distinct())}", notStarted: true);

                    var turnParams = new JsonObject
                    {
                        ["threadId"] = newThread,
                        ["input"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = spec.Input }),
                    };
                    if (!string.IsNullOrWhiteSpace(spec.Effort)) turnParams["effort"] = spec.Effort;
                    if (!string.IsNullOrWhiteSpace(spec.Model)) turnParams["model"] = spec.Model;
                    startup.Token.ThrowIfCancellationRequested();
                    var starting = session.CallAsync("turn/start", turnParams, CancellationToken.None);
                    JsonNode turn;
                    try { turn = await starting.WaitAsync(startup.Token); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested)
                    {
                        // 이미 보낸 뒤의 중지: Codex는 턴을 시작했을 수 있다 — 턴 번호를 받아야 멈출 수 있으니 응답을 잠깐 기다린다 (그사이 온 요청은 거절)
                        await session.DeclinePendingAsync();
                        try { turn = await starting.WaitAsync(InterruptWait); }
                        catch (Exception ex) when (ex is TimeoutException or CodexClosedException or CodexRpcException)
                        {
                            _ = starting.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                            // 오류 응답이면 받지 않은 것, 응답이 없으면 전달됐을 수 있는 것으로 본다 (스레드를 남긴다)
                            var refused = ex is CodexRpcException;
                            return new CodexTurnOutcome(new RunResult(false, true, "중지됨", session.LastAnswer, null, refused ? null : newThread, 0, 0, null) { NotStarted = refused },
                                refused ? null : newThread, !refused, null);
                        }
                    }
                    turnId = (string?)turn["turn"]?["id"] ?? "";
                    thread = newThread;
                    delivered = true;
                    session.TurnId = turnId;
                    host.OnTurnStarted(newThread);
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    return Fail($"Codex가 {StartupLimit.TotalSeconds:0}초 안에 응답하지 않았습니다.", notStarted: !delivered);
                }
            }

            JsonObject? completed;
            try
            {
                completed = await session.TurnCompleted.Task.WaitAsync(stop);
            }
            catch (OperationCanceledException)
            {
                // 중지 — 순서 고정: 새 요청은 거절 상태로 → 기다리는 요청에 거절 답 → interrupt → completed를 잠깐 기다림
                await session.DeclinePendingAsync();
                if (turnId.Length > 0)
                {
                    try
                    {
                        using var wait = new CancellationTokenSource(InterruptWait);
                        await session.CallAsync("turn/interrupt", new JsonObject { ["threadId"] = thread, ["turnId"] = turnId }, wait.Token);
                        await session.TurnCompleted.Task.WaitAsync(wait.Token);
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or CodexRpcException or CodexClosedException) { }
                }
                return new CodexTurnOutcome(new RunResult(false, true, "중지됨", session.LastAnswer, null, thread, 0, 0, null), thread, delivered, null);
            }
            var turnInfo = completed?["turn"];
            var status = (string?)turnInfo?["status"];
            var error = (string?)turnInfo?["error"]?["message"] ?? session.LastError;
            var result = status switch
            {
                "completed" => new RunResult(true, false, null, session.LastAnswer, null, thread, 0, 0, null),
                "interrupted" => new RunResult(false, false, error ?? "Codex 턴이 중단됐습니다.", session.LastAnswer, null, thread, 0, 0, null),
                _ => new RunResult(false, false, error ?? $"Codex 턴 실패 ({status ?? "상태 없음"})", session.LastAnswer, null, thread, 0, 0, null),
            };
            return new CodexTurnOutcome(result, thread, delivered, null);
        }
        catch (OperationCanceledException)
        {
            // 턴 시작 전 중지 — interrupt 없이 정리
            return new CodexTurnOutcome(new RunResult(false, true, "중지됨", null, null, thread, 0, 0, null) { NotStarted = !delivered }, thread, delivered, null);
        }
        catch (CodexClosedException ex)
        {
            var tail = await session.ErrorTailAsync();
            var why = ex.Message + (string.IsNullOrWhiteSpace(tail) ? "" : ": " + LastLine(tail));
            return new CodexTurnOutcome(Failed(why, notStarted: !delivered) with { Stderr = tail }, thread, delivered, null);
        }
        catch (CodexRpcException ex)
        {
            return new CodexTurnOutcome(Failed($"Codex 요청 실패: {ex.Message}", notStarted: !delivered), thread, delivered, null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            // 응답 · 설정 값의 형이 다름 (JsonNode 형 바꾸기 실패) — 예외를 던지지 않고 실패로
            return new CodexTurnOutcome(Failed($"Codex 응답 · 설정 모양을 읽지 못했습니다: {ex.Message}", notStarted: !delivered), thread, delivered, null);
        }
        finally
        {
            await session.CloseAsync();
        }
    }

    private static RunResult Failed(string error, bool notStarted) => new(false, false, error, null, null, null, 0, 0, null) { NotStarted = notStarted };

    private static CodexTurnOutcome Fail(string error, bool notStarted) => new(Failed(error, notStarted), null, false, null);

    /// <summary>stderr 마지막 줄 — 오류 글(방 오류 · 대화 기록)에 실린다. 값이 들어 있을 수 있는 줄(= · 따옴표)은 가린다.</summary>
    internal static string LastLine(string text)
    {
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
        if (line.IndexOfAny(['=', '"', '\'']) >= 0) return "(stderr 마지막 줄은 값이 들어 있을 수 있어 가림)";
        return line.Length > 300 ? line[..300] + "…" : line;
    }

    /// <summary>
    /// 서버 요청의 거절 답 (중지 · 끝난 턴 · 호스트 오류). 모르는 요청이면 null — JSON-RPC 오류로 답한다.
    /// </summary>
    public static JsonNode? DeclineFor(string method) => method switch
    {
        "item/commandExecution/requestApproval" or "item/fileChange/requestApproval" => new JsonObject { ["decision"] = "decline" },
        "mcpServer/elicitation/request" => new JsonObject { ["action"] = "decline" },
        "item/tool/requestUserInput" => new JsonObject { ["answers"] = new JsonObject() },
        "item/permissions/requestApproval" => new JsonObject { ["permissions"] = new JsonObject() },
        _ => null,
    };

    /// <summary>한 턴의 JSON-RPC 연결: stdout 읽기 작업 하나 · stdin 쓰기 잠금 하나 · 서버 요청마다 작업 하나.</summary>
    private sealed class Session(ICodexProcess proc, ICodexTurnHost host) : IDisposable
    {
        private readonly SemaphoreSlim _write = new(1, 1);
        private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode>> _calls = new();
        private readonly ConcurrentDictionary<string, ServerCall> _serverCalls = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource _end = new();
        private long _nextId;
        private volatile bool _writesClosed;
        private Task? _reader;
        /// <summary>서버 요청 등록과 중지 전환을 묶는 잠금 — 중지 검사를 지난 요청이 거절 답 목록을 비껴 뒤늦게 등록되지 않게.</summary>
        private readonly object _serveGate = new();

        public readonly TaskCompletionSource<JsonObject?> TurnCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Stopping;
        public volatile string? TurnId;
        public volatile string? LastAnswer;
        public volatile string? LastError;

        private sealed class ServerCall(JsonNode id, string method)
        {
            public readonly JsonNode Id = id;
            public readonly string Method = method;
            public readonly CancellationTokenSource Cts = new();
            public int Answered;
            public readonly TaskCompletionSource Sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Task? Work;
        }

        public void Start() => _reader = Task.Run(ReadLoopAsync);

        public async Task<JsonNode> CallAsync(string method, JsonObject p, CancellationToken ct)
        {
            var id = Interlocked.Increment(ref _nextId);
            var tcs = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
            _calls[id] = tcs;
            try
            {
                if (TurnCompleted.Task.IsFaulted) throw TurnCompleted.Task.Exception!.InnerException!;
                if (!await WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = p }))
                    throw new CodexClosedException("Codex에 요청을 보내지 못했습니다");
                return await tcs.Task.WaitAsync(ct);
            }
            finally { _calls.TryRemove(id, out _); }
        }

        public Task NotifyAsync(string method) => WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method });

        /// <summary>
        /// 한 줄 쓰기 — 닫힌 뒤 쓰기는 버린다. 못 쓰면 false. <see cref="WriteLimit"/> 안에 못 쓰면(파이프가 참) 쓰기를 닫고 트리째 끝낸다 —
        /// 읽기 작업이 EOF를 받아 기다리는 응답 · 턴 끝이 모두 실패로 풀린다.
        /// </summary>
        private async Task<bool> WriteAsync(JsonObject message)
        {
            if (!await _write.WaitAsync(WriteLimit))
            {
                Jam();
                return false;
            }
            try
            {
                if (_writesClosed) return false;
                var line = message.ToJsonString() + "\n";
                var write = Task.Run(async () =>
                {
                    await proc.Input.WriteAsync(line);
                    await proc.Input.FlushAsync();
                });
                if (await Task.WhenAny(write, Task.Delay(WriteLimit)) != write)
                {
                    _ = write.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    Jam();
                    return false;
                }
                await write;
                return true;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { return false; }
            finally { _write.Release(); }
        }

        /// <summary>쓰기가 막힘: 더 쓰지 않고 트리째 끝낸다.</summary>
        private void Jam()
        {
            _writesClosed = true;
            proc.Kill();
        }

        private async Task ReadLoopAsync()
        {
            Exception closed = new CodexClosedException("Codex가 턴 도중 끝났습니다");
            try
            {
                while (await proc.Output.ReadLineAsync() is { } line)
                {
                    if (line.Length == 0) continue;
                    if (line.Length > ClaudeRunner.MaxLineChars)
                    {
                        closed = new CodexClosedException($"Codex가 너무 긴 줄({line.Length:N0}자)을 보내 멈췄습니다");
                        break;
                    }
                    JsonObject? m;
                    try { m = JsonNode.Parse(line) as JsonObject; }
                    catch (JsonException)
                    {
                        closed = new CodexClosedException("Codex가 읽을 수 없는 줄을 보내 멈췄습니다");
                        break;
                    }
                    if (m is null) continue;
                    var method = (string?)m["method"];
                    var hasId = m.ContainsKey("id");
                    if (method is null && hasId) Complete(m);
                    else if (method is not null && hasId) Serve(method, m);
                    else if (method is not null) Notified(method, m["params"] as JsonObject ?? []);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
            // EOF · 깨진 줄: 기다리는 응답과 턴 끝을 모두 실패시킨다 — 남은 대기가 없게
            foreach (var (_, tcs) in _calls) tcs.TrySetException(closed);
            TurnCompleted.TrySetException(closed);
            try { _end.Cancel(); } catch (ObjectDisposedException) { }
        }

        private void Complete(JsonObject m)
        {
            if (m["id"] is not JsonValue v || !v.TryGetValue<long>(out var id) || !_calls.TryGetValue(id, out var tcs)) return;
            if (m["error"] is JsonObject error)
                tcs.TrySetException(new CodexRpcException((int?)error["code"] ?? 0, (string?)error["message"] ?? "알 수 없는 오류"));
            else tcs.TrySetResult(m["result"] ?? new JsonObject());
        }

        private void Notified(string method, JsonObject p)
        {
            switch (method)
            {
                case "turn/completed":
                    if (TurnId is null || (string?)p["turn"]?["id"] is not { } done || done == TurnId) TurnCompleted.TrySetResult(p);
                    break;
                case "item/completed" when p["item"] is JsonObject { } item && (string?)item["type"] == "agentMessage":
                    if ((string?)item["text"] is { Length: > 0 } text) LastAnswer = text;
                    break;
                case "error" when p["willRetry"]?.GetValueKind() != JsonValueKind.True:
                    LastError = (string?)p["error"]?["message"] ?? LastError;
                    break;
            }
            try { host.OnNotification(method, p); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { } // 화면 처리 실패가 턴을 막지 않게
        }

        private void Serve(string method, JsonObject m)
        {
            var id = m["id"]!.DeepClone();
            var call = new ServerCall(id, method);
            var key = id.ToJsonString();
            bool refuse;
            lock (_serveGate)
            {
                // 모르는 요청은 호스트에 묻지 않고 JSON-RPC 오류로 답한다
                refuse = Stopping || _end.IsCancellationRequested || DeclineFor(method) is null;
                if (!refuse) _serverCalls[key] = call;
            }
            if (refuse)
            {
                call.Cts.Dispose();
                _ = AnswerAsync(call, DeclineFor(method));
                return;
            }
            var p = m["params"] as JsonObject ?? [];
            var linked = CancellationTokenSource.CreateLinkedTokenSource(_end.Token, call.Cts.Token);
            call.Work = Task.Run(async () =>
            {
                JsonNode? answer;
                try { answer = await host.OnServerRequestAsync(method, p, linked.Token); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { answer = DeclineFor(method); }
                finally { linked.Dispose(); }
                await AnswerAsync(call, Stopping ? DeclineFor(method) : answer);
                _serverCalls.TryRemove(key, out _);
                call.Cts.Dispose();
            });
        }

        /// <summary>서버 요청에 한 번만 답한다 (result 또는 -32601). 이미 다른 쪽이 답하는 중이면 그 쓰기가 끝날 때까지 기다린다 —
        /// 중지 때 카드 작업이 먼저 답을 쓰기 시작해도 거절 답이 interrupt보다 먼저 나가게.</summary>
        private async Task AnswerAsync(ServerCall call, JsonNode? result)
        {
            if (Interlocked.Exchange(ref call.Answered, 1) == 1)
            {
                await call.Sent.Task;
                return;
            }
            var message = result is not null
                ? new JsonObject { ["jsonrpc"] = "2.0", ["id"] = call.Id.DeepClone(), ["result"] = result.DeepClone() }
                : new JsonObject { ["jsonrpc"] = "2.0", ["id"] = call.Id.DeepClone(), ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "HB_Chat이 받지 않는 요청입니다." } };
            try { await WriteAsync(message); }
            finally { call.Sent.TrySetResult(); }
        }

        /// <summary>중지: 새 요청을 거절 상태로 바꾸고, 기다리는 서버 요청마다 카드 대기를 취소하고 거절을 응답으로 보낸다.</summary>
        public async Task DeclinePendingAsync()
        {
            ServerCall[] pending;
            lock (_serveGate)
            {
                Stopping = true;
                pending = [.. _serverCalls.Values];
            }
            foreach (var call in pending)
            {
                try { call.Cts.Cancel(); } catch (ObjectDisposedException) { }
                await AnswerAsync(call, DeclineFor(call.Method));
            }
        }

        public async Task<string> ErrorTailAsync()
        {
            try { return await proc.ErrorTail.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (TimeoutException) { return ""; }
        }

        /// <summary>정리: 쓰기 닫힘 → stdin 닫기 → 기다림 → 남으면 트리째 끝냄 → 읽기 · 서버 요청 작업이 끝날 때까지.</summary>
        public async Task CloseAsync()
        {
            Stopping = true;
            try { _end.Cancel(); } catch (ObjectDisposedException) { }
            if (await _write.WaitAsync(WriteLimit))
            {
                try { _writesClosed = true; }
                finally { _write.Release(); }
            }
            else Jam();
            try { proc.CloseInput(); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
            if (!await proc.WaitExitAsync(ExitWait)) proc.Kill();
            if (_reader is { } reader && await Task.WhenAny(reader, Task.Delay(ExitWait)) != reader)
            {
                proc.Kill();
                await Task.WhenAny(reader, Task.Delay(ExitWait));
            }
            var works = _serverCalls.Values.Select(c => c.Work).OfType<Task>().ToArray();
            if (works.Length > 0) await Task.WhenAny(Task.WhenAll(works), Task.Delay(ExitWait));
        }

        public void Dispose()
        {
            _end.Dispose();
            proc.Dispose();
        }
    }
}

/// <summary>실제 <c>codex app-server</c> 프로세스 — 띄우자마자 턴 Job에 넣고, 끝낼 때 트리째 정리한다.</summary>
public sealed class CodexAppServerProcess : ICodexProcess
{
    private readonly Process _proc;
    private readonly ProcessJob.Turn? _job;

    private CodexAppServerProcess(Process proc, ProcessJob.Turn? job)
    {
        _proc = proc;
        _job = job;
        ErrorTail = ReadTail(proc.StandardError, 4000);
    }

    public TextWriter Input => _proc.StandardInput;
    public TextReader Output => _proc.StandardOutput;
    public Task<string> ErrorTail { get; }

    public static ICodexProcess Start(string exe, IReadOnlyList<string> args, string workingDirectory, IReadOnlyDictionary<string, string> env)
    {
        var utf8 = new UTF8Encoding(false);
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["CODEX_MANAGED_BY_NPM"] = "1";
        ChildEnvironment.Clean(psi.Environment);
        foreach (var (k, v) in env) psi.Environment[k] = v;
        var proc = new Process { StartInfo = psi };
        if (!proc.Start())
        {
            proc.Dispose();
            throw new InvalidOperationException("Codex를 시작하지 못했습니다.");
        }
        // 이 턴의 자손(MCP 서버 · 명령)까지 묶는다 — 못 묶으면 정리를 보장할 수 없어 띄우지 않는다
        var job = ProcessJob.Turn.Attach(proc);
        if (job is null && OperatingSystem.IsWindows())
        {
            try { proc.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            proc.Dispose();
            throw new InvalidOperationException("Codex 프로세스를 정리 묶음(Job)에 넣지 못했습니다.");
        }
        return new CodexAppServerProcess(proc, job);
    }

    public void CloseInput() => _proc.StandardInput.Close();

    public async Task<bool> WaitExitAsync(TimeSpan timeout)
    {
        try
        {
            await _proc.WaitForExitAsync().WaitAsync(timeout);
            return true;
        }
        catch (TimeoutException) { return false; }
        catch (InvalidOperationException) { return true; }
    }

    public void Kill()
    {
        try { if (!_proc.HasExited) _proc.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
        _job?.Terminate();
    }

    public void Dispose()
    {
        Kill();
        _job?.Dispose();
        _proc.Dispose();
    }

    private static async Task<string> ReadTail(StreamReader reader, int limit)
    {
        var sb = new StringBuilder();
        var buf = new char[4096];
        try
        {
            int n;
            while ((n = await reader.ReadAsync(buf)) > 0)
            {
                sb.Append(buf, 0, n);
                if (sb.Length > limit * 2) sb.Remove(0, sb.Length - limit);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        return sb.Length > limit ? sb.ToString(sb.Length - limit, limit) : sb.ToString();
    }
}
