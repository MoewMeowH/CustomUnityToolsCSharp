using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json.Nodes;
using HB.Chat;

namespace HB.Chat.Tests;

/// <summary>
/// 시험용 codex app-server: 메모리 파이프로 JSON-RPC를 주고받는다. 기본 답(initialize · config/read · thread/* · mcpServerStatus/list · hooks/list · turn/start)을 하고,
/// turn/start 뒤에는 <see cref="OnTurn"/> 대본을 돌린다. 받은 줄은 <see cref="Received"/>에 남는다.
/// </summary>
public sealed class FakeAppServer : ICodexProcess
{
    private readonly Pipe _toServer = new(), _toClient = new();
    private readonly StreamWriter _serverOut;
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _answers = new();
    private readonly Task _loop;
    private readonly CancellationTokenSource _killed = new();

    public ConcurrentQueue<JsonObject> Received { get; } = new();
    public IReadOnlyList<string> Args { get; }
    public IReadOnlyDictionary<string, string> Env { get; }

    /// <summary>요청마다 답 (null이면 기본 답). 기본 답을 바꿀 때.</summary>
    public Func<string, JsonObject, JsonNode?>? Respond { get; set; }

    /// <summary>JSON-RPC 오류로 답할 요청 → 글.</summary>
    public Dictionary<string, string> Errors { get; } = [];

    /// <summary>turn/start 응답 뒤에 돌 대본.</summary>
    public Func<FakeAppServer, Task>? OnTurn { get; set; }

    /// <summary>실효 설정 (config/read의 config).</summary>
    public JsonObject Effective { get; set; } = [];

    /// <summary>mcpServerStatus/list 페이지들.</summary>
    public List<JsonArray> StatusPages { get; set; } = [];

    /// <summary>hooks/list 답의 data.</summary>
    public JsonArray Hooks { get; set; } = [];

    /// <summary>initialize에 답하지 않는다 (기동 상한 시험).</summary>
    public bool Silent { get; set; }

    /// <summary>답하지 않고 붙잡을 요청 — 받으면 <see cref="HeldSeen"/>이 완료된다.</summary>
    public HashSet<string> Hold { get; } = [];
    private readonly ConcurrentDictionary<string, JsonNode> _heldIds = new();

    /// <summary>붙잡아 둔 요청에 이제 기본 답을 보낸다.</summary>
    public Task ReleaseAsync(string method) =>
        SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = _heldIds[method].DeepClone(), ["result"] = Default(method, []) });

    public TaskCompletionSource HeldSeen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool Killed => _killed.IsCancellationRequested;
    public bool InputClosed { get; private set; }

    public FakeAppServer(IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env)
    {
        Args = args;
        Env = env;
        Input = new StreamWriter(_toServer.Writer.AsStream(), new UTF8Encoding(false)) { AutoFlush = true };
        Output = new StreamReader(_toClient.Reader.AsStream(), Encoding.UTF8);
        _serverOut = new StreamWriter(_toClient.Writer.AsStream(), new UTF8Encoding(false)) { AutoFlush = true };
        _loop = Task.Run(LoopAsync);
    }

    public TextWriter Input { get; }
    public TextReader Output { get; }
    public Task<string> ErrorTail => Task.FromResult("fake stderr");

    public IEnumerable<JsonObject> Requests(string method) => Received.Where(m => (string?)m["method"] == method && m.ContainsKey("id"));

    public async Task SendAsync(JsonObject message)
    {
        await _write.WaitAsync();
        try { await _serverOut.WriteLineAsync(message.ToJsonString()); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        finally { _write.Release(); }
    }

    /// <summary>날것 한 줄 (깨진 JSON · 긴 줄 시험).</summary>
    public async Task SendRawAsync(string line)
    {
        await _write.WaitAsync();
        try { await _serverOut.WriteLineAsync(line); }
        finally { _write.Release(); }
    }

    public Task NotifyAsync(string method, JsonObject p) => SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = p });

    /// <summary>서버 요청을 보내고 답(result 또는 error가 든 줄)을 기다린다.</summary>
    public Task<JsonObject> RequestAsync(string id, string method, JsonObject p)
    {
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _answers[id] = tcs;
        _ = SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = p });
        return tcs.Task;
    }

    public Task AgentMessageAsync(string id, string text, string? phase = null, JsonArray? questions = null)
    {
        var item = new JsonObject { ["type"] = "agentMessage", ["id"] = id, ["text"] = text };
        if (phase is not null) item["phase"] = phase;
        if (questions is not null) item["questions"] = questions;
        return NotifyAsync("item/completed", new JsonObject { ["item"] = item, ["threadId"] = "th", ["turnId"] = "tu-1" });
    }

    public Task CompleteTurnAsync(string status = "completed", string turnId = "tu-1", string? error = null)
    {
        var turn = new JsonObject { ["id"] = turnId, ["status"] = status, ["items"] = new JsonArray() };
        if (error is not null) turn["error"] = new JsonObject { ["message"] = error };
        return NotifyAsync("turn/completed", new JsonObject { ["threadId"] = "th", ["turn"] = turn });
    }

    /// <summary>EOF를 보낸다 (프로세스가 죽은 것처럼).</summary>
    public void Die() => _toClient.Writer.Complete();

    private async Task LoopAsync()
    {
        using var reader = new StreamReader(_toServer.Reader.AsStream(), Encoding.UTF8);
        while (await reader.ReadLineAsync() is { } line)
        {
            if (JsonNode.Parse(line) is not JsonObject m) continue;
            Received.Enqueue(m);
            var method = (string?)m["method"];
            if (method is null && (string?)m["id"]?.ToString() is { } answered && _answers.TryRemove(answered, out var tcs))
            {
                tcs.TrySetResult(m);
                continue;
            }
            if (method is null || !m.ContainsKey("id")) continue;
            var id = m["id"]!.DeepClone();
            var p = m["params"] as JsonObject ?? [];
            if (method == "initialize" && Silent) continue;
            if (Hold.Contains(method))
            {
                _heldIds[method] = id;
                HeldSeen.TrySetResult();
                continue;
            }
            if (Errors.TryGetValue(method, out var error))
            {
                await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32000, ["message"] = error } });
                continue;
            }
            var result = Respond?.Invoke(method, p) ?? Default(method, p);
            if (result is null) continue;
            await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result });
            if (method == "turn/start") await NotifyAsync("turn/started", new JsonObject { ["threadId"] = "th", ["turn"] = result["turn"]?.DeepClone() });
            if (method == "turn/start" && OnTurn is { } turn) _ = Task.Run(() => turn(this));
            if (method == "turn/interrupt") _ = CompleteTurnAsync("interrupted");
        }
        InputClosed = true;
        _toClient.Writer.Complete();
    }

    private JsonNode? Default(string method, JsonObject p) => method switch
    {
        "initialize" => new JsonObject { ["userAgent"] = "fake" },
        "config/read" => new JsonObject { ["config"] = Effective.DeepClone(), ["origins"] = new JsonObject() },
        "thread/start" => new JsonObject { ["thread"] = new JsonObject { ["id"] = "th-new" } },
        "thread/resume" => new JsonObject { ["thread"] = new JsonObject { ["id"] = (string?)p["threadId"] } },
        "mcpServerStatus/list" => Page(p),
        "hooks/list" => new JsonObject { ["data"] = Hooks.DeepClone() },
        "turn/start" => new JsonObject { ["turn"] = new JsonObject { ["id"] = "tu-1", ["status"] = "inProgress", ["items"] = new JsonArray() } },
        "turn/interrupt" => new JsonObject(),
        _ => null,
    };

    private JsonObject Page(JsonObject p)
    {
        var index = int.TryParse((string?)p["cursor"], out var c) ? c : 0;
        var data = index < StatusPages.Count ? (JsonArray)StatusPages[index].DeepClone() : [];
        var page = new JsonObject { ["data"] = data };
        if (index + 1 < StatusPages.Count) page["nextCursor"] = (index + 1).ToString();
        return page;
    }

    public void CloseInput()
    {
        try { Input.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    public async Task<bool> WaitExitAsync(TimeSpan timeout) => await Task.WhenAny(_loop, Task.Delay(timeout)) == _loop;

    public void Kill()
    {
        _killed.Cancel();
        _toServer.Writer.Complete();
        _toClient.Writer.Complete();
    }

    public void Dispose() => Kill();
}
