using System.Diagnostics;
using System.Text;

namespace HB.Orchestration.Agents.Work;

/// <summary>git 한 번 실행 결과. Output은 sink를 주지 않았을 때만 (바이트 그대로).</summary>
/// <param name="NotFound">git 실행 파일을 찾지 못함 (PATH의 절대 경로 폴더 · 실행 파일 정책).</param>
public sealed record GitResult(int ExitCode, byte[] Output, string StderrTail, bool TimedOut, bool NotFound = false)
{
    public bool Ok => ExitCode == 0 && !TimedOut && !NotFound;

    /// <summary>Output을 UTF-8로 (끝 줄바꿈 없앰).</summary>
    public string Text => Encoding.UTF8.GetString(Output).TrimEnd('\n', '\r');

    /// <summary>실패 한 줄 (기록 · 결과 글용 — stderr 꼬리의 마지막 줄).</summary>
    public string Describe(string what) =>
        NotFound ? $"{what}: git을 찾지 못함"
        : TimedOut ? $"{what}: 시간 상한을 넘김"
        : $"{what}: 종료 코드 {ExitCode} — {StderrTail.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? ""}";
}

/// <summary>
/// 작업 모드의 모든 git 호출을 같은 격리로 돌린다:
/// 부모의 GIT_* 변수를 모두 지우고(GIT_DIR · GIT_WORK_TREE · GIT_INDEX_FILE 등 — 우리가 넣는 값만 extraEnv로), LC_ALL · LANG=C (문구 판별),
/// 공통 -c (fsmonitor · safecrlf 끔, longpaths · quotepath 끔 · gc.auto=0 · 색 끔). core.autocrlf · 필터 · .gitattributes는 사용자 설정 그대로 (되돌리기가 같은 변환을 써야 함).
/// stdin은 닫고(또는 주어진 글), 상한을 넘으면 트리째 끝낸다. stdout은 sink로 바로 흘리거나 모으고, stderr는 꼬리 4,000자만.
/// </summary>
public static class GitRunner
{
    public static readonly IReadOnlyList<string> CommonConfig =
    [
        "-c", "core.fsmonitor=false", "-c", "core.safecrlf=false", "-c", "core.longpaths=true",
        "-c", "core.quotepath=false", "-c", "gc.auto=0", "-c", "color.ui=false",
    ];

    private const int StderrTail = 4000;

    /// <summary>스냅샷 범위 pathspec: ""면 저장소 전체(":/"), 아니면 ":(top,literal)범위" (* ? [ 를 글자로).</summary>
    public static string ScopePathspec(string scope) => scope.Length == 0 ? ":/" : ":(top,literal)" + scope.Replace('\\', '/');

    /// <summary>파일 하나를 가리키는 pathspec (저장소 최상위 기준, 글자 그대로).</summary>
    public static string LiteralPathspec(string relativePath) => ":(top,literal)" + relativePath;

    /// <param name="workDir">git을 돌릴 폴더 (실행 파일 정책의 기준 — 이 폴더 안의 git.exe는 고르지 않는다).</param>
    /// <param name="extraEnv">더할 환경 변수 (GIT_INDEX_FILE 등). 값이 null이면 지운다.</param>
    /// <param name="stdoutSink">주면 stdout을 여기로 바로 흘린다 (큰 diff · 파일 내용). 아니면 모아 Output으로.</param>
    /// <param name="stdin">주면 stdin에 쓰고 닫는다 (UTF-8). 아니면 바로 닫는다.</param>
    public static async Task<GitResult> RunAsync(string workDir, IReadOnlyList<string> args, IReadOnlyDictionary<string, string?>? extraEnv,
        Stream? stdoutSink, TimeSpan limit, CancellationToken ct, string? stdin = null)
    {
        var git = FindGit(workDir);
        if (git is null) return new GitResult(-1, [], "", false, NotFound: true);

        var psi = new ProcessStartInfo(git)
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            CreateNoWindow = true,
        };
        foreach (var a in CommonConfig) psi.ArgumentList.Add(a);
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var name in psi.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToList())
            psi.Environment.Remove(name);
        psi.Environment["LC_ALL"] = "C";
        psi.Environment["LANG"] = "C";
        foreach (var (k, v) in extraEnv ?? new Dictionary<string, string?>())
        {
            if (v is null) psi.Environment.Remove(k);
            else psi.Environment[k] = v;
        }

        using var process = new Process { StartInfo = psi };
        try { process.Start(); }
        catch (System.ComponentModel.Win32Exception) { return new GitResult(-1, [], "", false, NotFound: true); }

        using var limitCts = new CancellationTokenSource(limit);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limitCts.Token);
        using var kill = linked.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception) { /* 이미 끝남 */ }
        });

        var collected = stdoutSink is null ? new MemoryStream() : null;
        // 복사 실패(sink 디스크 가득 등)는 성공으로 돌려주지 않는다 — 잘린 diff · 파일 내용이 성공처럼 남지 않게.
        var stdout = Task.Run(async () =>
        {
            try { await process.StandardOutput.BaseStream.CopyToAsync(stdoutSink ?? collected!, CancellationToken.None); return (string?)null; }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { return ex.Message; }
        }, CancellationToken.None);
        var stderr = ReadTail(process.StandardError);
        try
        {
            if (stdin is not null) await process.StandardInput.WriteAsync(stdin.AsMemory(), linked.Token);
            process.StandardInput.Close();
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { /* 끝난 · 끝낸 프로세스 — 아래에서 본다 */ }

        var timedOut = false;
        try { await process.WaitForExitAsync(linked.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception) { }
            try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None); } catch (Exception) { }
            ct.ThrowIfCancellationRequested();
            timedOut = true;
        }
        string? copyError = null;
        var copied = false;
        try { copyError = await stdout.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None); copied = true; }
        catch (TimeoutException) { timedOut = true; }
        string tail;
        try { tail = await stderr.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None); } catch (TimeoutException) { tail = ""; }
        if (copyError is not null) tail = $"stdout 복사 실패: {copyError}\n{tail}";
        // 복사가 끝나지 않았으면 모은 버퍼를 읽지 않는다 (아직 쓰는 중).
        return new GitResult(timedOut || copyError is not null ? -1 : process.ExitCode, copied ? collected?.ToArray() ?? [] : [], tail, timedOut);
    }

    /// <summary>
    /// PATH의 절대 경로 폴더에서 git을 찾는다 — 실행 파일 정책(<see cref="ReviewExecutablePolicy"/>)으로 workDir 안 · 링크를 거친 git.exe는 고르지 않는다.
    /// </summary>
    public static string? FindGit(string workDir) =>
        ReviewExecutablePolicy.Git(workDir, ReviewExecutablePolicy.SearchPath(workDir, Environment.GetEnvironmentVariable("PATH")));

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
