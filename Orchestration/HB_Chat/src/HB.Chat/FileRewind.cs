using System.Diagnostics;
using System.Text.Json;

namespace HB.Chat;

/// <summary>
/// CLI에게 어느 사용자 말 뒤로 쓰기 도구가 고친 파일을 그 전으로 돌리게 한다 (제어 요청 rewind_files, 2.1.355 실측).
/// 말을 보내지 않고 그 세션으로 잠깐 띄워 제어 요청만 주고받는다 — 모델은 돌지 않는다. 띄우기만 해도 세션 기록이 조금 늘어난다.
/// CLI는 턴이 끝난 뒤 밖에서 고친 줄도 말없이 덮고, 잠긴 파일을 못 돌려도 성공이라고 답한다 — 부르는 쪽이 가린다 (<see cref="RoomHub"/>).
/// </summary>
internal sealed class FileRewind : IAsyncDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    /// <summary>답 하나. Files는 dry run일 때만 (지금 내용이 사본과 다른 파일의 전체 경로).</summary>
    public sealed record Answer(bool Can, IReadOnlyList<string> Files, string? Error);

    private readonly Process _proc;
    private readonly ClaudeRunner.StdinWriter _input;
    private readonly ClaudeRunner.TailText _stderr = new(ClaudeRunner.MaxStderrChars);
    private readonly Task _errors;
    private int _asked;

    private FileRewind(Process proc)
    {
        _proc = proc;
        _input = new(proc.StandardInput);
        _errors = _stderr.ReadAsync(proc.StandardError);
    }

    public static IReadOnlyList<string> Args(string sessionId, string model) =>
    [
        "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--model", model, "--resume", sessionId,
        "--tools", "", "--strict-mcp-config", "--settings", """{"disableAllHooks":true,"crossSessionInbound":"refuse"}""", "--no-chrome",
    ];

    /// <summary>띄우지 못하면 예외 (Win32Exception · InvalidOperationException).</summary>
    public static FileRewind Start(ProcessSpec spec)
    {
        var env = new Dictionary<string, string>(spec.Environment) { [ClaudeArgs.FileCheckpointVariable] = "true" };
        var proc = Process.Start(ClaudeRunner.StartInfo(spec with { Environment = env })) ?? throw new InvalidOperationException("claude를 띄우지 못했어요.");
        return new FileRewind(proc);
    }

    /// <param name="messageId">걷어낼 사용자 말의 uuid.</param>
    /// <param name="dry">파일을 고치지 않고 목록만 받는다.</param>
    public async Task<Answer> AskAsync(string messageId, bool dry)
    {
        var id = $"hbchat_rewind_{++_asked}";
        using var timeout = new CancellationTokenSource(Wait);
        try
        {
            if (_asked == 1) await _input.WriteAsync(ClaudeRunner.InitializeLine);
            await _input.WriteAsync(ClaudeRunner.ControlLine(id, new { subtype = "rewind_files", user_message_id = messageId, dry_run = dry }));
            while (await _proc.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
                if (StreamParser.Parse(line) is ControlResponseEvent answer && answer.RequestId == id)
                    return answer.Ok ? Parse(answer.ResponseJson) : new(false, [], answer.Error ?? "까닭 없음");
        }
        catch (OperationCanceledException) { return new(false, [], $"{Wait.TotalSeconds:0}초 안에 답이 없어요"); }
        await Task.WhenAny(_errors, Task.Delay(1000));
        return new(false, [], _stderr.Text.Trim() is { Length: > 0 } said ? RoomList.Cut(said, 300) : "claude가 답하지 않고 끝났어요");
    }

    private static Answer Parse(string? json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json ?? "null");
            var e = doc.RootElement;
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("canRewind", out var can)) return new(false, [], "모르는 모양의 답이에요");
            var files = e.TryGetProperty("filesChanged", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(f => f.GetString()).OfType<string>().ToList() : [];
            return new(can.ValueKind == JsonValueKind.True, files, e.TryGetProperty("error", out var error) ? error.GetString() : null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return new(false, [], "모르는 모양의 답이에요"); }
    }

    /// <summary>stdin을 닫아 스스로 끝나게 하고, 끝날 때까지 기다린다 (끝나며 쓰는 세션 기록까지). 안 끝나면 프로세스 트리째 끝낸다.</summary>
    public async ValueTask DisposeAsync()
    {
        await _input.CloseAsync();
        try
        {
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var rest = _proc.StandardOutput.ReadToEndAsync(grace.Token); // 출력이 차 있으면 끝나지 못한다
            await _proc.WaitForExitAsync(grace.Token);
            await rest;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException) { }
        ClaudeRunner.Kill(_proc);
        _proc.Dispose();
    }
}
