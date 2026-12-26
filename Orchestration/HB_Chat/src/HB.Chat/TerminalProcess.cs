using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static HB.Chat.PseudoConsole;

namespace HB.Chat;

/// <summary>터미널 하나의 프로세스 — 내 셸(ConPTY, <see cref="PseudoConsole"/>) · 지휘자 프로세스(파이프, <see cref="PipedProcess"/>).</summary>
public interface ITerminalProcess : IDisposable
{
    /// <summary>출력을 끝까지 읽어 조각마다 넘긴다 (한 번에 하나씩).</summary>
    Task PumpAsync(Action<byte[]> onChunk);

    Task<int> WaitForExitAsync();

    /// <summary>입력 (내 셸만). 받지 않으면 false.</summary>
    bool Write(ReadOnlySpan<byte> data);

    void Resize(short cols, short rows);

    /// <summary>프로세스 트리를 끝낸다.</summary>
    void Kill();

    /// <summary>프로세스가 끝난 뒤: 남은 자손을 끝내고 읽기가 끝나게 한다 (ConPTY는 콘솔을 닫아야 읽기가 끝난다).</summary>
    void Finish();
}

/// <summary>
/// 프로세스 출력 파이프 읽기. 파이프 읽기는 글이 올 때까지 스레드를 붙잡으므로 전용 스레드에서 한다 — 스레드 풀에서 읽으면 풀이 바쁠 때
/// 읽기가 시작되기 전에 명령이 끝나 출력이 통째로 빠지고, 도는 터미널마다 풀 스레드를 차지한다.
/// </summary>
internal static class OutputPipe
{
    public static Task PumpAsync(Stream stream, Action<byte[]> onChunk) => Task.Factory.StartNew(() =>
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (stream.Read(buffer) is > 0 and var n) onChunk(buffer[..n]);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}

/// <summary>터미널 프로세스 환경: 앱 환경에서 이 앱의 주소 설정만 뺀다 — 터미널로 띄운 다른 ASP.NET 서버가 같은 포트에 붙지 않게.</summary>
public static class TerminalEnvironment
{
    public static readonly IReadOnlyList<string> Removed =
        ["ASPNETCORE_URLS", "ASPNETCORE_HTTP_PORTS", "ASPNETCORE_HTTPS_PORTS", "DOTNET_URLS", "DOTNET_HTTP_PORTS", "DOTNET_HTTPS_PORTS"];

    public static SortedDictionary<string, string> Current(IReadOnlyDictionary<string, string>? extra = null)
    {
        var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables())
            if (e.Key is string k && e.Value is string v && !Removed.Contains(k, StringComparer.OrdinalIgnoreCase)) env[k] = v;
        foreach (var (k, v) in extra ?? new Dictionary<string, string>()) env[k] = v;
        return env;
    }

    /// <summary>CreateProcess 환경 블록 (UTF-16, "k=v\0…\0", 이름 차례).</summary>
    public static string Block(SortedDictionary<string, string> env)
    {
        var sb = new StringBuilder();
        foreach (var (k, v) in env) sb.Append(k).Append('=').Append(v).Append('\0');
        return sb.Append('\0').ToString();
    }
}

/// <summary>
/// 지휘자 프로세스 (결정 3 "나눠서 둘 다"): ConPTY가 아니라 파이프로 띄운다 — ConPTY 출력은 화면 다시 그리기(커서 이동 · 지우기)라
/// 줄로 쌓을 수 없어 terminal_read가 앞 출력을 잃었다 (사용자 방 지휘자 보고). stdout · stderr를 섞어 읽고, 입력은 바로 닫는다(EOF).
/// 끝내기는 프로세스별 Job째(<see cref="ProcessJob.Turn"/> — 중간 부모가 먼저 끝난 손자도) + 프로세스 트리째, 앱이 끝나면 앱 Job이 모두 끝낸다.
/// 멈춘 채 띄워 Job에 넣은 뒤 깨운다 — Process.Start는 바로 돌기 시작해, 넣기 전에 생긴 자손이 Job 밖에 남을 수 있었다.
/// 파이프면 파이썬이 출력을 모아 두므로 PYTHONUNBUFFERED · PYTHONIOENCODING을 넣는다.
/// </summary>
public sealed class PipedProcess : ITerminalProcess
{
    private readonly Process _process;
    private readonly ProcessJob.Turn? _job;
    private readonly FileStream[] _outputs; // stdout · stderr
    // 끝내기 · 해제는 한 잠금으로 — Process는 스레드 안전하지 않다 (중지의 Kill과 읽기 끝의 Dispose가 겹칠 수 있음)
    private readonly Lock _gate = new();
    private bool _disposed;

    private PipedProcess(Process process, ProcessJob.Turn? job, SafeFileHandle output, SafeFileHandle error)
    {
        _process = process;
        _job = job;
        _outputs = [new(output, FileAccess.Read, 1), new(error, FileAccess.Read, 1)];
    }

    /// <param name="extraEnv">더 넣을 환경 변수 (앱 기본 위에 덮어씀).</param>
    public static PipedProcess Start(string command, string workingDirectory, IReadOnlyDictionary<string, string>? extraEnv = null)
    {
        // ComSpec이 없으면 시스템 폴더의 cmd — 작업 폴더 · PATH의 같은 이름이 대신 뜨지 않게 (OpenShell과 같음)
        var shell = Environment.GetEnvironmentVariable("ComSpec") is { } c && !string.IsNullOrWhiteSpace(c)
            ? c : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var extra = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["PYTHONUNBUFFERED"] = "1", ["PYTHONIOENCODING"] = "utf-8" };
        foreach (var (k, v) in extraEnv ?? new Dictionary<string, string>()) extra[k] = v;
        // /s: 바깥 따옴표 한 쌍만 벗긴다 — 명령 안의 따옴표는 그대로
        return StartSuspended($"\"{shell.Trim().Trim('"')}\" /d /s /c \"{command}\"", workingDirectory, TerminalEnvironment.Block(TerminalEnvironment.Current(extra)));
    }

    private static PipedProcess StartSuspended(string commandLine, string workingDirectory, string environment)
    {
        var environmentBlock = Marshal.StringToHGlobalUni(environment);
        IntPtr inputRead = IntPtr.Zero, inputWrite = IntPtr.Zero, outputRead = IntPtr.Zero, outputWrite = IntPtr.Zero, errorRead = IntPtr.Zero, errorWrite = IntPtr.Zero;
        IntPtr attributes = IntPtr.Zero, inherited = IntPtr.Zero;
        var info = default(ProcessInformation);
        try
        {
            if (!CreatePipe(out inputRead, out inputWrite, IntPtr.Zero, 0) || !CreatePipe(out outputRead, out outputWrite, IntPtr.Zero, 0) ||
                !CreatePipe(out errorRead, out errorWrite, IntPtr.Zero, 0))
                throw Win32("CreatePipe");

            // 자식 쪽 끝 셋만 물려준다 (목록) — 앱이 들고 있는 다른 핸들은 이 자식에게 가지 않는다
            IntPtr[] child = [inputRead, outputWrite, errorWrite];
            var size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            var list = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(list, 1, 0, ref size))
            {
                Marshal.FreeHGlobal(list);
                throw Win32("InitializeProcThreadAttributeList");
            }
            attributes = list;
            inherited = Marshal.AllocHGlobal(IntPtr.Size * child.Length);
            Marshal.Copy(child, 0, inherited, child.Length);
            if (!UpdateProcThreadAttribute(attributes, 0, ProcThreadAttributeHandleList, inherited, IntPtr.Size * child.Length, IntPtr.Zero, IntPtr.Zero))
                throw Win32("UpdateProcThreadAttribute");

            var startup = new StartupInfoEx { AttributeList = attributes };
            startup.StartupInfo.cb = Marshal.SizeOf<StartupInfoEx>();
            startup.StartupInfo.Flags = StartfUseStdHandles;
            (startup.StartupInfo.StdInput, startup.StartupInfo.StdOutput, startup.StartupInfo.StdError) = (inputRead, outputWrite, errorWrite);
            // 상속은 띄우기 바로 앞에서 켜고 띄운 뒤 바로 닫는다 — 그 사이 다른 곳의 Process.Start가 띄운 자식이 물려받는 틈을 짧게
            foreach (var h in child)
                if (!SetHandleInformation(h, HandleFlagInherit, HandleFlagInherit)) throw Win32("SetHandleInformation");
            if (!CreateProcess(null, commandLine, IntPtr.Zero, IntPtr.Zero, true,
                    ExtendedStartupInfoPresent | CreateSuspended | CreateUnicodeEnvironment | CreateNoWindow, environmentBlock, workingDirectory, ref startup, out info))
                throw Win32("CreateProcess");
            Close(ref inputRead);
            Close(ref outputWrite);
            Close(ref errorWrite);
            Close(ref inputWrite); // 입력은 바로 끝(EOF)

            Process process;
            try
            {
                process = Process.GetProcessById(info.ProcessId);
                _ = process.SafeHandle; // 깨우기 전에 잡아 둔다 — 끝난 뒤에도 종료 코드를 읽게
            }
            catch
            {
                TerminateProcess(info.Process, 1); // 멈춘 채 남지 않게
                throw;
            }
            var job = ProcessJob.Turn.Attach(process); // 넣지 못하면 null — 트리 종료만 남음
            if (ResumeThread(info.Thread) == uint.MaxValue)
            {
                var error = Win32("ResumeThread");
                TerminateProcess(info.Process, 1); // 멈춘 채 남지 않게
                job?.Dispose();
                process.Dispose();
                throw error;
            }
            var result = new PipedProcess(process, job, new SafeFileHandle(outputRead, ownsHandle: true), new SafeFileHandle(errorRead, ownsHandle: true));
            outputRead = errorRead = IntPtr.Zero;
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(environmentBlock);
            if (attributes != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(attributes);
            }
            Marshal.FreeHGlobal(inherited);
            foreach (var h in new[] { inputRead, inputWrite, outputRead, outputWrite, errorRead, errorWrite, info.Process, info.Thread })
                if (h != IntPtr.Zero) CloseHandle(h);
        }
    }

    private static void Close(ref IntPtr handle)
    {
        CloseHandle(handle);
        handle = IntPtr.Zero;
    }

    private const uint CreateNoWindow = 0x08000000;
    private const uint HandleFlagInherit = 1;
    private static readonly IntPtr ProcThreadAttributeHandleList = 0x00020002;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    /// <summary>stdout · stderr 바이트를 섞어 넘긴다 — 글로 읽을 때는 스트림마다 디코더를 두는 <see cref="PumpAsync(Action{int, byte[]})"/>를 쓴다.</summary>
    public Task PumpAsync(Action<byte[]> onChunk) => PumpAsync((_, chunk) => onChunk(chunk));

    /// <summary>스트림을 가려 넘긴다 (0 = stdout, 1 = stderr) — 글자 디코더를 스트림마다 둘 때 ('!' 명령 · 지휘자 터미널).</summary>
    public Task PumpAsync(Action<int, byte[]> onChunk)
    {
        var gate = new Lock();
        Task Read(int index) => OutputPipe.PumpAsync(_outputs[index], chunk =>
        {
            lock (gate) onChunk(index, chunk);
        });
        return Task.WhenAll(Read(0), Read(1));
    }

    public async Task<int> WaitForExitAsync()
    {
        await _process.WaitForExitAsync();
        return _process.ExitCode;
    }

    public bool Write(ReadOnlySpan<byte> data) => false; // 읽기 전용 — 지휘자에게도 입력 도구는 없다

    public void Resize(short cols, short rows) { }

    public void Kill()
    {
        lock (_gate)
        {
            if (!_disposed) KillLocked();
        }
    }

    public void Finish() => Kill(); // 셸이 끝나도 자손(분리된 자식)이 파이프를 잡고 있을 수 있다

    /// <summary>
    /// 트리째 먼저(Job에 넣지 못했을 때도 끝나게), 그다음 Job째(부모가 끝난 손자까지).
    /// 트리 일부를 못 끝내면 AggregateException이 온다.
    /// </summary>
    private void KillLocked()
    {
        try { _process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException) { }
        _job?.Terminate();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            KillLocked();
            foreach (var output in _outputs) output.Dispose();
            _process.Dispose();
            _job?.Dispose();
        }
    }
}
