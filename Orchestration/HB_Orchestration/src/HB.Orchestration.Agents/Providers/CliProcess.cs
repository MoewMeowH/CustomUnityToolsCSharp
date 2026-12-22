using System.Diagnostics;
using System.Text;

namespace HB.Orchestration.Agents.Providers;

// CLI 제공사(codex-cli · agy-cli)가 같이 쓰는 실행 · 실패 형식. 이름의 ClaudeCli는 처음 만든 claude-cli 제공사에서 온 것이다 (제공사는 지웠다).

/// <summary>한 번의 CLI 실행. Environment는 자식 프로세스에만 덮어쓸 값 (null = 지움).</summary>
public sealed record ClaudeCliInvocation(string Executable, IReadOnlyList<string> Arguments, string WorkingDirectory,
    IReadOnlyDictionary<string, string?> Environment, string Stdin)
{
    /// <summary>환경은 이름만 찍는다 (키 값 보호).</summary>
    private bool PrintMembers(StringBuilder b)
    {
        b.Append($"Executable = {Executable}, Arguments = [{string.Join(' ', Arguments)}], WorkingDirectory = {WorkingDirectory}, ");
        b.Append($"Environment = [{string.Join(", ", Environment.Keys)}], Stdin = {Stdin.Length}자");
        return true;
    }
}

public sealed record ClaudeCliProcessResult(int ExitCode, string Stdout, string Stderr);

/// <summary>프로세스 실행 (테스트에서 바꿔 끼운다). 시간 초과는 공용 실행기(<see cref="ClaudeCliProcess"/>)가 TimeoutException, codex-cli가 재시도 없는 ClaudeCliException. 사용자 취소는 OperationCanceledException.</summary>
public delegate Task<ClaudeCliProcessResult> ClaudeCliRunner(ClaudeCliInvocation invocation, TimeSpan timeout, CancellationToken ct);

/// <summary>실패한 실행이 이미 쓴 토큰 (결과 JSON에 usage가 있을 때). AgentRunner가 실패 기록에 남겨 비용에서 빠지지 않게 한다.</summary>
public sealed record ClaudeCliSpent(long InputTokens, long CachedInputTokens, long CacheWriteTokens, long OutputTokens, long? ReasoningTokens, string RawJson);

/// <summary>CLI가 돌려준 실패. RetryClassifier가 Kind · Retryable을 그대로 쓴다.</summary>
public sealed class ClaudeCliException(string message, ErrorKind? kind, bool retryable, int? status = null, ClaudeCliSpent? spent = null) : Exception(message)
{
    public ErrorKind? Kind { get; } = kind;
    public bool Retryable { get; } = retryable;
    public int? Status { get; } = status;
    public ClaudeCliSpent? Spent { get; } = spent;

    /// <summary>다시 보내기 전 대기. null이면 기본 대기 (<see cref="RetryClassifier.DelayBeforeNext"/>).</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>MAF가 감쌌어도 안쪽의 ClaudeCliException을 찾는다.</summary>
    public static ClaudeCliException? Find(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is ClaudeCliException cli) return cli;
        return null;
    }
}

/// <summary>usage 원문 (결과 JSON에서 본문 result만 뺀 것). UsageExtractor가 기록용 usageRaw로 꺼낸다.</summary>
public sealed record ClaudeCliRawResponse(string Json);

/// <summary>실제 프로세스 실행. 시간 초과 · 취소면 프로세스 트리를 끝내고 종료를 기다린다.</summary>
public static class ClaudeCliProcess
{
    /// <summary>Kill 뒤 · 입력 실패 뒤 종료를 기다리는 시간 — 작업 폴더가 잠긴 채 지우려 하지 않게 (/self-review C8 · sub_self C4).</summary>
    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(10);

    public static async Task<ClaudeCliProcessResult> RunAsync(ClaudeCliInvocation inv, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(inv.Executable)
        {
            WorkingDirectory = inv.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        foreach (var a in inv.Arguments) psi.ArgumentList.Add(a);
        foreach (var (k, v) in inv.Environment)
        {
            if (v is null) psi.Environment.Remove(k);
            else psi.Environment[k] = v;
        }

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new ClaudeCliException($"'{inv.Executable}'를 실행하지 못했습니다 ({ex.Message}). CLI 설치 · 제공사 ExecutablePath를 확인하세요.", null, false);
        }

        // 부모가 먼저 끝나도 출력 파이프를 가진 자손을 종료할 수 있게 입력 전에 Job에 넣는다.
        using var job = ProcessJob.Attach(process);
        void KillAll()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception) { /* 이미 끝남 */ }
            job?.Terminate();
        }

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        using var kill = linked.Token.Register(KillAll);
        var stdout = process.StandardOutput.ReadToEndAsync(linked.Token);
        var stderr = process.StandardError.ReadToEndAsync(linked.Token);
        try
        {
            try
            {
                await process.StandardInput.WriteAsync(inv.Stdin.AsMemory(), linked.Token);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // CLI가 입력을 읽기 전에 끝났다 (인자 오류 · 판 변경 등). 네트워크 오류로 재시도하지 말고 CLI가 남긴 출력으로 원인을 보인다 (/self-review C7 · sub_self C5).
                await WaitExitQuietly(process);
                KillAll();
                return new ClaudeCliProcessResult(process.HasExited ? process.ExitCode : -1, await Quiet(stdout), await Quiet(stderr));
            }
            await process.WaitForExitAsync(linked.Token);
            job?.Terminate(); // 정상 종료여도 남은 자손이 파이프를 닫게 한다.
            return new ClaudeCliProcessResult(process.ExitCode, await stdout, await stderr);
        }
        catch (OperationCanceledException)
        {
            KillAll();
            await WaitExitQuietly(process);
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException($"{timeout.TotalSeconds:0}초 안에 끝나지 않아 멈췄습니다.");
        }
        finally
        {
            KillAll(); // 입력·출력의 예외 경로에서도 실행 중인 프로세스를 남기지 않는다.
        }
    }

    private static async Task WaitExitQuietly(Process process)
    {
        try
        {
            using var wait = new CancellationTokenSource(ExitWait);
            await process.WaitForExitAsync(wait.Token);
        }
        catch (Exception) { /* 끝내 못 기다리면 폴더 정리는 다음 정리 때 */ }
    }

    private static async Task<string> Quiet(Task<string> read)
    {
        try { return await read; }
        catch (Exception) { return ""; }
    }
}
