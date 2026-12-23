using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using HB.Orchestration.Agents.Work;

namespace HB.Orchestration.Agents.Providers;

/// <summary>
/// 실제 프로세스 실행. Job 객체로 자손까지 묶고, 부모가 끝난 뒤 <see cref="ExitGrace"/>가 지나면 Job째 끝내 파이프를 닫는다
/// (자손이 출력 파이프를 물고 남으면 읽기가 시간 상한까지 막힌다 — HB_Chat sol 리뷰 ②-P2). 시간 초과 · 취소면 모두 끝내고 기다린다.
/// </summary>
public static class CodexCliProcess
{
    public static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(10);

    /// <summary>stderr는 끝부분만 (실패 이유 한 줄용).</summary>
    private const int StderrTail = 4000;

    public static async Task<CliProcessResult> RunAsync(CliInvocation inv, TimeSpan timeout, CancellationToken ct)
    {
        var utf8 = new UTF8Encoding(false);
        var psi = new ProcessStartInfo(inv.Executable)
        {
            WorkingDirectory = inv.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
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
            throw new CliException($"[codex-cli] '{inv.Executable}'를 실행하지 못했습니다 ({ex.Message}). Codex CLI 설치 · 제공사 ExecutablePath를 확인하세요.", null, false);
        }

        // 입력을 쓰기 전에 넣는다: codex는 프롬프트를 다 받기 전에는 명령을 띄우지 않는다.
        using var job = ProcessJob.Attach(process);
        void KillAll()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception) { /* 이미 끝남 */ }
            job?.Terminate();
        }

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        using var kill = linked.Token.Register(KillAll);
        _ = ReapAsync(process, job);
        // stdout은 받는 대로 모은다 — 자손이 파이프를 물고 남아 끝까지 읽지 못해도 이미 받은 이벤트(답 · usage)는 쓸 수 있게 (/cross-review 90978dee2f C4).
        var collected = new StringBuilder();
        var collectedGate = new Lock();
        var stdout = Task.Run(async () =>
        {
            var buf = new char[8192];
            int n;
            try
            {
                while ((n = await process.StandardOutput.ReadAsync(buf)) > 0)
                    lock (collectedGate) collected.Append(buf, 0, n);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        }, CancellationToken.None);
        var stderr = ReadTail(process.StandardError);
        try
        {
            await process.StandardInput.WriteAsync(inv.Stdin.AsMemory(), linked.Token);
            process.StandardInput.Close();
        }
        catch (IOException) { /* 바로 끝난 프로세스 — 아래에서 출력으로 본다 */ }
        catch (OperationCanceledException) { /* 아래에서 시간 초과 · 취소로 본다 */ }

        try
        {
            await process.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            KillAll();
            await WaitExitQuietly(process);
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            // TimeoutException은 재시도 대상이다 — 재시도를 켠 에이전트에서 시간 상한 × 시도 횟수만큼 멈추지 않게 재시도 없는 실패로 둔다.
            throw new CliException($"[codex-cli] {timeout.TotalSeconds:0}초 안에 끝나지 않아 멈췄습니다. appsettings의 TimeoutSeconds를 늘리세요.", ErrorKind.Timeout, retryable: false);
        }

        // 부모가 끝나도 자손이 파이프를 물고 있으면 ReapAsync가 ExitGrace 뒤 Job째 끝낸다. Job이 없으면(Attach 실패) 끝낼 수 없어
        // 기다리지 않고 받은 만큼으로 판단한다 — 시간 초과 실패로 답을 버리지 않는다.
        string? note = null;
        try { await stdout.WaitAsync(ExitGrace + ExitWait); }
        catch (TimeoutException)
        {
            KillAll();
            note = $"[codex-cli] 끝난 뒤에도 자손 프로세스가 출력 파이프를 물고 있어 기다리지 않았다 (Job {(job is null ? "없음 — 자손이 남았을 수 있음" : "있음")}).";
        }
        string output;
        lock (collectedGate) output = collected.ToString();

        string tail;
        try { tail = await stderr.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { tail = ""; KillAll(); }
        return new CliProcessResult(process.ExitCode, output, note is null ? tail : $"{tail}\n{note}");
    }

    /// <summary>작업 실행 끝의 Job 종료 확인 대기 (호출자 ct가 아닌 자체 상한 — 취소된 실행에서도 확인이 돈다).</summary>
    public static readonly TimeSpan TreeEndWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 작업 실행. <see cref="RunAsync"/>와 다른 것: stdout을 문자 단위로 줄로 끊어 수집기에 넘긴다 (모으지 않는다, 한 줄 상한을 넘으면 앞 64K만 보고 줄 끝까지 버린다).
    /// 종료 순서는 정상 · 시간 초과 · 취소 모두: 부모 종료 대기(정상이면 ExitGrace 유예 — 자손 정리 기회) → Job째 끝냄 → 출력 리더 끝 대기 →
    /// Job 안 프로세스가 0이 될 때까지 100ms 간격 최대 <see cref="TreeEndWait"/> → events.ProcessTreeEnded (Job 없음 · 확인 못 함이면 false).
    /// 그 뒤 시간 초과 · 취소 예외를 던지거나 결과(Stdout 빈 글)를 돌려준다. 셸이 Start-Process로 띄운 손자는 codex가 끝난 뒤에도 남는다 (2026-12-05 관문 실측).
    /// </summary>
    public static async Task<CliProcessResult> RunWorkAsync(CliInvocation inv, CodexEventCollector events, TimeSpan timeout, CancellationToken ct)
    {
        var utf8 = new UTF8Encoding(false);
        var psi = new ProcessStartInfo(inv.Executable)
        {
            WorkingDirectory = inv.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
            CreateNoWindow = true,
        };
        foreach (var a in inv.Arguments) psi.ArgumentList.Add(a);
        foreach (var (k, v) in inv.Environment)
        {
            if (v is null) psi.Environment.Remove(k);
            else psi.Environment[k] = v;
        }

        using var process = new Process { StartInfo = psi };
        try { process.Start(); }
        catch (System.ComponentModel.Win32Exception ex)
        {
            events.ProcessTreeEnded = true; // 띄우지 못했다 — 남은 프로세스 없음
            throw new CliException($"[codex-cli] '{inv.Executable}'를 실행하지 못했습니다 ({ex.Message}). Codex CLI 설치 · 제공사 ExecutablePath를 확인하세요.", null, false);
        }

        using var job = ProcessJob.Attach(process);
        void KillAll()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception) { /* 이미 끝남 */ }
            job?.Terminate();
        }

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        var stdout = Task.Run(() => PumpLines(process.StandardOutput, events), CancellationToken.None);
        var stderr = ReadTail(process.StandardError);
        try
        {
            await process.StandardInput.WriteAsync(inv.Stdin.AsMemory(), linked.Token);
            process.StandardInput.Close();
        }
        catch (IOException) { /* 바로 끝난 프로세스 — 아래에서 본다 */ }
        catch (OperationCanceledException) { /* 아래에서 시간 초과 · 취소로 본다 */ }

        var stopped = false;
        try { await process.WaitForExitAsync(linked.Token); }
        catch (OperationCanceledException) { stopped = true; }

        if (stopped) KillAll();
        else
        {
            await Task.Delay(ExitGrace, CancellationToken.None);
            job?.Terminate();
        }
        await WaitExitQuietly(process);
        try { await stdout.WaitAsync(ExitWait, CancellationToken.None); } catch (TimeoutException) { KillAll(); }
        string tail;
        try { tail = await stderr.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None); }
        catch (TimeoutException) { tail = ""; }

        using (var treeWait = new CancellationTokenSource(TreeEndWait))
        {
            var active = job?.ActiveProcessCount();
            while (active is > 0 && !treeWait.IsCancellationRequested)
            {
                try { await Task.Delay(100, treeWait.Token); } catch (OperationCanceledException) { }
                active = job!.ActiveProcessCount();
            }
            events.ProcessTreeEnded = active == 0;
        }

        if (stopped)
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            throw new CliException($"[codex-cli] {timeout.TotalSeconds:0}초 안에 끝나지 않아 멈췄습니다 (작업 실행 상한).", ErrorKind.Timeout, retryable: false);
        }
        return new CliProcessResult(process.ExitCode, "", tail);
    }

    /// <summary>stdout을 문자 단위로 줄로 끊어 수집기에 넘긴다. 파이프는 상한과 상관없이 끝까지 읽는다.</summary>
    internal static async Task PumpLines(StreamReader reader, CodexEventCollector events)
    {
        var line = new StringBuilder();
        var discarding = false;
        var buf = new char[8192];
        int n;
        try
        {
            while ((n = await reader.ReadAsync(buf)) > 0)
            {
                for (var i = 0; i < n; i++)
                {
                    var c = buf[i];
                    if (c == '\n')
                    {
                        if (!discarding) events.OnLine(line.ToString());
                        line.Clear();
                        discarding = false;
                        continue;
                    }
                    if (discarding) continue;
                    line.Append(c);
                    if (line.Length > CodexEventCollector.MaxLineChars)
                    {
                        events.OnOversizedLine(line.ToString(0, CodexEventCollector.OversizedHeadChars));
                        line.Clear();
                        discarding = true;
                    }
                }
            }
            if (!discarding && line.Length > 0) events.OnLine(line.ToString());
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    private static readonly ConcurrentDictionary<string, string> Versions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// <c>codex --version</c> 첫 줄 (기록용). 성공한 값만 실행 파일마다 기억한다 — 실패(null)는 다음 실행에서 다시 묻는다.
    /// 본 실행과 같은 환경 정리를 쓰고, 시간 초과 · 오류면 프로세스를 끝낸다 (/cross-review 90978dee2f C7 · e37c6e41c9 C5 · b476ab3099 1-F3).
    /// </summary>
    public static async Task<string?> VersionAsync(string executable)
    {
        if (Versions.TryGetValue(executable, out var known)) return known;
        // stdin을 받아서 닫는다: 서버의 stdin을 물려주면 안 된다 (ReviewWorkFolder.GitStartInfo).
        var psi = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        psi.ArgumentList.Add("--version");
        foreach (var (k, v) in CodexArguments.ChildEnvironment(npmMarker: false))
            if (v is null) psi.Environment.Remove(k);
        Process? p = null;
        try
        {
            p = Process.Start(psi);
            if (p is null) return null;
            p.StandardInput.Close();
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var errors = p.StandardError.ReadToEndAsync(wait.Token);
            var text = await p.StandardOutput.ReadToEndAsync(wait.Token);
            await p.WaitForExitAsync(wait.Token);
            await errors;
            var version = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            if (version is not null) Versions[executable] = version;
            return version;
        }
        catch (Exception)
        {
            try { if (p is { HasExited: false }) p.Kill(entireProcessTree: true); } catch (Exception) { /* 이미 끝남 */ }
            return null;
        }
        finally
        {
            p?.Dispose();
        }
    }

    private static async Task ReapAsync(Process process, ProcessJob? job)
    {
        if (job is null) return;
        try
        {
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.Delay(ExitGrace);
            job.Terminate();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or System.ComponentModel.Win32Exception) { }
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

    private static async Task<string> ReadTail(StreamReader reader)
    {
        var sb = new StringBuilder();
        var buf = new char[4096];
        int n;
        try
        {
            while ((n = await reader.ReadAsync(buf)) > 0)
            {
                sb.Append(buf, 0, n);
                if (sb.Length > StderrTail * 2) sb.Remove(0, sb.Length - StderrTail);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        return sb.Length > StderrTail ? sb.ToString(sb.Length - StderrTail, StderrTail) : sb.ToString();
    }
}
