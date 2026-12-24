using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HB.Chat;

/// <summary>띄울 프로세스. Args는 <see cref="ClaudeArgs"/>가 만든 값 (테스트는 가짜 claude 스크립트 앞 인자를 붙인다).</summary>
public sealed record ProcessSpec(string FileName, IReadOnlyList<string> Args, string WorkingDirectory)
{
    /// <summary>자식 프로세스에 더할 환경 변수 (이름 → 값). 이 앱 환경을 물려받은 위에 덮는다 (<see cref="ClaudeArgs.RunEnvironment"/>).</summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
}

/// <summary>
/// 실행 하나의 결과. Ok는 result 이벤트가 성공으로 왔을 때만. SessionId는 init에서 받은 실제 ID.
/// UnknownLines는 화면에 쓰지 않은 줄 수 (형식이 바뀌었는지 볼 때).
/// </summary>
public sealed record RunResult(
    bool Ok, bool Cancelled, string? Error, string? Text, double? CostUsd, string? SessionId, int Denials, int OtherLines, string? Stderr)
{
    /// <summary>마지막 assistant 요청의 컨텍스트 크기 (토큰). 중지돼도 그때까지 본 값.</summary>
    public long? ContextTokens { get; init; }

    /// <summary>모델의 컨텍스트 창 (result modelUsage). result가 없으면 null.</summary>
    public int? ContextWindow { get; init; }

    /// <summary>이 턴의 마지막 지휘자 상태 한 줄 (post_turn_summary, 3차 b). 없으면 null.</summary>
    public StatusEvent? Status { get; init; }

    /// <summary>claude를 띄우기 전에 막힘 (작업 폴더 검사 등, 4차 C2) — 사용자 말이 세션 기록에 남지 않았다.</summary>
    public bool NotStarted { get; init; }
}

/// <summary>
/// CLI가 묻는 도구 승인 하나 (control_request can_use_tool, 3차 0번 실측). InputJson은 도구 입력 원문, RequestJson은 요청 원문
/// (description · permission_suggestions · decision_reason 포함).
/// </summary>
public sealed record ToolPermission(string RequestId, string Tool, string InputJson, string RequestJson);

/// <summary>claude -p를 띄우고 stdin · stdout stream-json으로 말하는 도우미 (<see cref="ClaudeSession"/>이 쓴다).</summary>
public static class ClaudeRunner
{
    /// <summary>stdout 한 줄 상한 (글자). 넘으면 실행을 끝낸다.</summary>
    public const int MaxLineChars = 8 * 1024 * 1024;

    /// <summary>stderr는 끝부분만 이만큼 남긴다.</summary>
    public const int MaxStderrChars = 16 * 1024;

    /// <summary>승인을 물을 곳이 없을 때(onPermission 없음)의 거절 문구 — 그 전 --permission-prompts none과 같은 뜻.</summary>
    public const string NoApprover = "승인할 사람이 없어 자동으로 거절했습니다. 다시 시도하지 말고, 무엇이 필요한지 사용자에게 말하세요.";

    /// <summary>
    /// 명령 단계가 아닌 방에서 CLI가 스스로 허용하지 않은 파일 쓰기를 거절할 때 (명령 방은 카드로 묻는다).
    /// 무엇을 할지 알린다 (사용자 보고 2026-10-30: %TEMP%에 Write가 카드 없이 거절돼 "승인을 못 받는다"로 보였다).
    /// </summary>
    public const string NoWriteApprover =
        "이 방에서는 Write · Edit로 쓸 수 없어 자동으로 거절했습니다 (명령 단계 방이면 작업 폴더 밖 쓰기는 승인 카드로 묻습니다). " +
        "같은 쓰기를 다시 시도하지 말고, 작업 폴더 안에 쓰거나 무엇이 필요한지 사용자에게 말하세요.";

    /// <summary>
    /// CLI가 스스로 허용하지 않은 읽기(작업 폴더 · 첨부 폴더 밖)를 거절할 때 — 이 앱에는 읽기 승인 카드가 없다. "승인할 사람이 없다"로 보이면 화면 앞의 사용자와
    /// 지휘자가 헷갈려(사용자 보고 2026-10-30) 까닭을 그대로 적는다.
    /// </summary>
    public const string NoReadApprover =
        "작업 폴더 밖 파일 · 폴더 읽기는 이 방에서 받지 않아 자동으로 거절했습니다 (읽기 승인 카드 없음 — 작업 폴더 · 첨부 파일은 읽을 수 있음). " +
        "같은 읽기를 다시 시도하지 말고, 필요하면 사용자에게 그 파일을 첨부하거나 작업 폴더로 옮겨 달라고 말하세요.";

    /// <summary>읽기 도구 — 승인 요청까지 왔으면 <see cref="NoReadApprover"/>로 거절한다.</summary>
    public static readonly IReadOnlySet<string> ReadTools = new HashSet<string>(StringComparer.Ordinal) { "Read", "Grep", "Glob", "NotebookRead", "LS" };

    /// <summary>파일 쓰기 도구 — 승인 요청까지 왔으면 <see cref="NoWriteApprover"/>로 거절한다.</summary>
    public static readonly IReadOnlySet<string> WriteTools = new HashSet<string>(StringComparer.Ordinal) { "Write", "Edit", "MultiEdit", "NotebookEdit" };

    /// <summary>띄울 프로세스 설정 (숨김 · UTF-8 입출력 · 인자 하나씩 · 환경 정리).</summary>
    internal static ProcessStartInfo StartInfo(ProcessSpec spec)
    {
        var utf8 = new UTF8Encoding(false);
        var psi = new ProcessStartInfo(spec.FileName)
        {
            WorkingDirectory = spec.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
        };
        foreach (var a in spec.Args) psi.ArgumentList.Add(a);
        // 이 앱을 Claude Code 세션 안에서 띄웠을 때 물려받는 표시. 띄운 claude가 자기를 하위 세션으로 보지 않게 뺀다.
        psi.Environment.Remove("CLAUDECODE");
        // 서브에이전트 강도는 앱 설정만 — 이 앱을 띄운 환경의 값이 설정을 비운 방 · 명령 방에 새지 않게
        psi.Environment.Remove(ClaudeArgs.SubagentEffortVariable);
        ChildEnvironment.Clean(psi.Environment);
        foreach (var (name, value) in spec.Environment) psi.Environment[name] = value;
        return psi;
    }

    /// <summary>SDK가 처음 보내는 제어 요청 (0번 실측에서 쓴 모양 그대로 — 훅은 넘기지 않는다).</summary>
    internal const string InitializeLine = """{"type":"control_request","request_id":"hbchat_init","request":{"subtype":"initialize","hooks":null}}""";

    /// <summary>
    /// stdin 한 줄 상한 (UTF-8 바이트). 한 번에 써도 약 300KB 줄에서는 CLI가 init조차 내지 않았다 (131KB 정상, 2.1.312 실측 —
    /// /self-review 70170a8801 C4). 넘는 말은 띄우기 전에 막는다 (RoomHub).
    /// </summary>
    public const int MaxStdinLineBytes = 120 * 1024;

    /// <summary>uuid를 단 사용자 말 한 줄 — <c>--replay-user-messages</c>가 그 uuid로 되돌려 준다 (2.1.316 실측).
    /// 한글은 \uXXXX(6바이트)로 바꾸지 않고 UTF-8 그대로 — 줄이 약 절반 (위 상한 때문).</summary>
    internal static string UserLine(string prompt, string uuid) => JsonSerializer.Serialize(new
    {
        type = "user",
        message = new { role = "user", content = prompt },
        parent_tool_use_id = (string?)null,
        session_id = "",
        uuid,
    }, LineJson);

    /// <summary>앱이 CLI에 보내는 제어 요청 한 줄 (set_model · apply_flag_settings · stop_task — 2.1.316 실측 모양).</summary>
    internal static string ControlLine(string requestId, object request) => JsonSerializer.Serialize(new
    {
        type = "control_request",
        request_id = requestId,
        request,
    }, LineJson);

    private static readonly JsonSerializerOptions LineJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// 제어 요청 하나에 답한다. can_use_tool이면 onPermission(없으면 거절), 그 밖의 종류는 오류 답 (initialize에 훅을 넘기지 않아 올 일이 없다).
    /// onPermission이 던지거나 답 JSON이 깨졌으면 거절로 답한다 — 답이 없으면 CLI가 멈춰 있게 된다 (지휘자 검토 C2).
    /// CLI가 그 요청을 거뒀으면(control_cancel_request — 요청 토큰만 끊기고 실행 토큰은 그대로) 답을 쓰지 않는다.
    /// </summary>
    internal static async Task AnswerAsync(StdinWriter input, ControlRequestEvent control,
        Func<ToolPermission, CancellationToken, Task<string>>? onPermission,
        ConcurrentDictionary<string, CancellationTokenSource> asks, CancellationTokenSource ask, CancellationToken run)
    {
        try
        {
            string response;
            if (control.Subtype == "can_use_tool")
            {
                try
                {
                    var permission = ParsePermission(control);
                    var decision = permission is null ? PermissionDecision.Deny("승인 요청 모양을 읽지 못해 거절했습니다.")
                        : onPermission is null ? PermissionDecision.Deny(NoApprover)
                        : await onPermission(permission, ask.Token);
                    response = SuccessLine(control.RequestId, decision);
                }
                catch (Exception ex)
                {
                    response = SuccessLine(control.RequestId, PermissionDecision.Deny($"승인 처리 중 오류로 거절했습니다: {ex.GetType().Name}"));
                }
                if (ask.IsCancellationRequested && !run.IsCancellationRequested) return; // CLI가 거둔 요청
            }
            else
            {
                response = JsonSerializer.Serialize(new
                {
                    type = "control_response",
                    response = new { subtype = "error", request_id = control.RequestId, error = $"HB_Chat은 {control.Subtype} 요청을 받지 않습니다." },
                });
            }
            await input.WriteAsync(response);
        }
        finally
        {
            asks.TryRemove(new KeyValuePair<string, CancellationTokenSource>(control.RequestId, ask));
            ask.Dispose();
        }
    }

    private static string SuccessLine(string requestId, string decision) => JsonSerializer.Serialize(new
    {
        type = "control_response",
        response = new { subtype = "success", request_id = requestId, response = JsonNode.Parse(decision) },
    });

    private static ToolPermission? ParsePermission(ControlRequestEvent control)
    {
        try
        {
            using var doc = JsonDocument.Parse(control.RequestJson);
            var e = doc.RootElement;
            if (!e.TryGetProperty("tool_name", out var tool) || tool.ValueKind != JsonValueKind.String || tool.GetString() is not { Length: > 0 } name)
                return null;
            var inputJson = e.TryGetProperty("input", out var i) && i.ValueKind == JsonValueKind.Object ? i.GetRawText() : "{}";
            return new ToolPermission(control.RequestId, name, inputJson, control.RequestJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>stdin 줄 쓰기 (한 번에 하나). 닫은 뒤 · 프로세스가 끝난 뒤의 쓰기는 버린다.</summary>
    internal sealed class StdinWriter(StreamWriter writer)
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private bool _closed;

        /// <summary>썼으면 true. 닫힌 뒤 · 쓰기 실패면 false.</summary>
        public async Task<bool> WriteAsync(string line)
        {
            await _gate.WaitAsync();
            try
            {
                if (_closed) return false;
                // 한 줄은 한 번에 쓴다: StreamWriter로 쓰면 버퍼(4KB) 단위로 나뉘어 파이프에 들어가는데, 약 8KB를 넘는 줄이 여러 번에 나뉘어
                // 들어오면 stdin을 열어 둔 CLI가 그 줄을 처리하지 않고 멈췄다 (2.1.312 실측 — 9KB 줄: 나눠 쓰면 멈춤 · 한 번에 쓰면 20KB도 됨,
                //). 긴 말 · 한글(\uXXXX로 6배)이 걸린다. \r\n 대신 \n — 줄 끝 모양을 실측과 같게.
                await writer.FlushAsync();
                var bytes = writer.Encoding.GetBytes(line + "\n");
                await writer.BaseStream.WriteAsync(bytes);
                await writer.BaseStream.FlushAsync();
                return true;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                _closed = true;
                return false;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task CloseAsync()
        {
            await _gate.WaitAsync();
            try
            {
                if (_closed) return;
                _closed = true;
                writer.Close();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
            finally
            {
                _gate.Release();
            }
        }
    }

    internal static void Kill(Process proc)
    {
        try
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        // 그 사이 스스로 끝나는 트리면 Kill이 AggregateException("Not all processes in process tree could be terminated")을 던진다 —
        // 쉬는 실행은 끝나는 중인 프로세스에 중지 · 앱 종료가 겹칠 수 있다 (시험에서 확인). 이미 정리된 Process면 ObjectDisposedException
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException or ObjectDisposedException) { }
    }

    /// <summary>끝까지 읽으며 마지막 글만 남긴다. 읽는 중에도 받은 데까지 볼 수 있다 (남은 자식이 stderr를 쥐면 읽기가 끝나지 않는다).</summary>
    internal sealed class TailText(int limit)
    {
        private readonly StringBuilder _text = new();

        public string Text
        {
            get { lock (_text) return _text.Length > limit ? _text.ToString(_text.Length - limit, limit) : _text.ToString(); }
        }

        public async Task ReadAsync(StreamReader reader)
        {
            var buf = new char[4096];
            int n;
            while ((n = await reader.ReadAsync(buf)) > 0)
                lock (_text)
                {
                    _text.Append(buf, 0, n);
                    if (_text.Length > limit * 2) _text.Remove(0, _text.Length - limit);
                }
        }
    }
}
