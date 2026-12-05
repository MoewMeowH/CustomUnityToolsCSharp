using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HB.Orchestration.Agents.Work;

/// <summary>
/// 작업 실행의 Codex JSONL 이벤트를 한 줄씩 받아 답 · usage · 실패 · 호출 기록을 모은다 (stdout 전체를 모으지 않는다).
/// 기록은 상한까지만 남기고 개수는 끝까지 센다. 스레드 안전 — stdout 리더가 쓰고, 예외(시간 초과 · 취소) 뒤에도 WorkRun이 부분 기록을 읽는다.
/// </summary>
public sealed partial class CodexEventCollector
{
    /// <summary>한 줄 상한. 넘는 줄은 앞 64K만 <see cref="OnOversizedLine"/>로 보고 나머지는 버리며 읽는다.</summary>
    public const int MaxLineChars = 4 * 1024 * 1024;
    public const int OversizedHeadChars = 64 * 1024;
    public const int MaxRecordedCommands = 60, MaxRecordedMcpCalls = 60, MaxRecordedFileChanges = 200, MaxAnswerChars = 200_000;
    public const int MaxCommandChars = 300;

    /// <summary>앞에 붙는 개발 중 기능 경고 — error 항목으로 오지만 실패가 아니다 (CodexCliChatClient.Parse와 같음).</summary>
    private const string UnstableWarning = "Under-development features enabled";

    private readonly Lock _gate = new();
    private string? _thread, _answer, _failed, _lastError, _itemWarning;
    private bool _answerTruncated, _workStarted;
    private JsonObject? _usage;
    private int _commandCount, _commandFailures, _startedCommands, _mcpCount, _fileChangeCount, _oversized, _unparsed;
    private readonly List<WorkCommand> _commands = [];
    private readonly List<WorkMcpCall> _mcpCalls = [];
    private readonly List<WorkFileChange> _fileChanges = [];
    private bool? _treeEnded;

    /// <summary>Codex 프로세스 · Job 종료 확인 (null = 아직, true = Job 안 프로세스 0 확인, false = 확인 못 함 · Job 없음).</summary>
    public bool? ProcessTreeEnded
    {
        get { lock (_gate) return _treeEnded; }
        set { lock (_gate) _treeEnded = value; }
    }

    /// <summary>상한을 넘은 줄: 앞부분에서 항목 종류만 읽어 개수에 넣는다 (출력이 큰 셸 명령이 호출 기록에서 빠지지 않게).</summary>
    public void OnOversizedLine(string head)
    {
        var item = head.Contains("\"item.completed\"", StringComparison.Ordinal) ? OversizedItem().Match(head) : Match.Empty;
        lock (_gate)
        {
            _oversized++;
            switch (item.Success ? item.Groups[1].Value : null)
            {
                case "command_execution":
                    _workStarted = true;
                    _commandCount++;
                    if (_commands.Count < MaxRecordedCommands)
                    {
                        var command = OversizedCommand().Match(head) is { Success: true } m ? Unescape(m.Groups[1].Value) : "";
                        _commands.Add(new WorkCommand(Head(command, MaxCommandChars), null, "기록 줄이 커서 결과를 버림"));
                    }
                    break;
                case "mcp_tool_call":
                    _workStarted = true;
                    _mcpCount++;
                    break;
                case "file_change":
                    _workStarted = true;
                    break;
            }
        }
    }

    [GeneratedRegex("\"item\"\\s*:\\s*\\{[^{}]*?\"type\"\\s*:\\s*\"(\\w+)\"", RegexOptions.CultureInvariant)]
    private static partial Regex OversizedItem();

    [GeneratedRegex("\"command\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.CultureInvariant)]
    private static partial Regex OversizedCommand();

    private static string Unescape(string jsonString)
    {
        try { return JsonNode.Parse("\"" + jsonString + "\"")?.GetValue<string>() ?? ""; }
        catch (JsonException) { return jsonString; }
    }

    public void OnLine(string line)
    {
        line = line.Trim();
        if (line.Length == 0) return;
        JsonNode? ev;
        try { ev = JsonNode.Parse(line); }
        catch (JsonException) { lock (_gate) _unparsed++; return; }
        if (ev is not JsonObject) { lock (_gate) _unparsed++; return; }

        lock (_gate)
        {
            switch (Str(ev["type"]))
            {
                case "thread.started":
                    _thread = Str(ev["thread_id"]) ?? _thread;
                    break;
                case "item.started":
                    var startedType = Str(ev["item"]?["type"]);
                    if (startedType is "command_execution" or "mcp_tool_call" or "file_change") _workStarted = true;
                    if (startedType == "command_execution") _startedCommands++;
                    break;
                case "item.completed":
                    OnItem(ev["item"]);
                    break;
                case "turn.completed":
                    _usage = ev["usage"]?.DeepClone() as JsonObject;
                    break;
                case "turn.failed":
                    _failed = Str(ev["error"]?["message"]) ?? "턴 실패";
                    break;
                case "error":
                    _lastError = Str(ev["message"]) ?? _lastError;
                    break;
            }
        }
    }

    private void OnItem(JsonNode? item)
    {
        switch (Str(item?["type"]))
        {
            case "agent_message":
                if (Str(item?["text"]) is { } text)
                {
                    _answerTruncated = text.Length > MaxAnswerChars;
                    _answer = _answerTruncated ? text[..MaxAnswerChars] : text;
                }
                break;
            case "command_execution":
                _workStarted = true;
                _commandCount++;
                var exit = item?["exit_code"] is JsonValue ev && ev.TryGetValue<int>(out var code) ? code : (int?)null;
                if (exit is not (null or 0) || Str(item?["status"]) == "failed") _commandFailures++;
                if (_commands.Count < MaxRecordedCommands)
                    _commands.Add(new WorkCommand(Head(Str(item?["command"]) ?? "", MaxCommandChars), exit, Str(item?["status"])));
                break;
            case "mcp_tool_call":
                _workStarted = true;
                _mcpCount++;
                if (_mcpCalls.Count < MaxRecordedMcpCalls)
                    _mcpCalls.Add(new WorkMcpCall(Head(Str(item?["server"]) ?? "", 80), Head(Str(item?["tool"]) ?? "", 80), Head(Str(item?["status"]) ?? "", 40)));
                break;
            case "file_change":
                _workStarted = true;
                if (item?["changes"] is JsonArray changes)
                    foreach (var change in changes)
                    {
                        _fileChangeCount++;
                        if (_fileChanges.Count < MaxRecordedFileChanges)
                            _fileChanges.Add(new WorkFileChange(Head(Str(change?["path"]) ?? "", 500), Head(Str(change?["kind"]) ?? "", 20)));
                    }
                break;
            case "error" when Str(item?["message"]) is { } message && !message.Contains(UnstableWarning, StringComparison.Ordinal):
                _itemWarning ??= message;
                break;
        }
    }

    public WorkCalls Snapshot()
    {
        lock (_gate)
        {
            return new WorkCalls
            {
                ThreadId = _thread,
                Answer = _answer,
                AnswerTruncated = _answerTruncated,
                Usage = _usage?.DeepClone() as JsonObject,
                TurnFailed = _failed,
                LastError = _lastError,
                ItemWarning = _itemWarning,
                WorkStarted = _workStarted,
                CommandCount = _commandCount,
                CommandFailures = _commandFailures,
                StartedCommands = _startedCommands,
                Commands = [.. _commands],
                McpCallCount = _mcpCount,
                McpCalls = [.. _mcpCalls],
                FileChangeCount = _fileChangeCount,
                FileChanges = [.. _fileChanges],
                OversizedLines = _oversized,
                UnparsedLines = _unparsed,
                ProcessTreeEnded = _treeEnded,
            };
        }
    }

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static string Head(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}
