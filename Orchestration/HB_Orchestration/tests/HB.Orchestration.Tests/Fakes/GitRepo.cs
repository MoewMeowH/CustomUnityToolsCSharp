using System.Diagnostics;

namespace HB.Orchestration.Tests.Fakes;

/// <summary>작업 모드 시험용 임시 git 저장소 (사용자 전역 · 시스템 설정을 읽지 않는다). Dispose에서 지운다.</summary>
public sealed class GitRepo : IDisposable
{
    public string Root { get; }

    public GitRepo(string prefix = "hb-work-test-", bool init = true)
    {
        Root = Directory.CreateTempSubdirectory(prefix).FullName;
        if (!init) return;
        Git("init", "-q");
        // 작업 모드의 git은 사용자 전역 설정을 그대로 읽는다 — 이 PC의 전역 core.autocrlf가 시험 결과를 바꾸지 않게 저장소에 고정한다.
        Git("config", "core.autocrlf", "false");
    }

    public string Path(string relative) => System.IO.Path.Combine(Root, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));

    public void Put(string relative, string body)
    {
        var full = Path(relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, body);
    }

    public void PutBytes(string relative, byte[] body)
    {
        var full = Path(relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, body);
    }

    public string Read(string relative) => File.ReadAllText(Path(relative));

    public void Commit(string message = "fixture")
    {
        Git("add", "-A");
        Git("-c", "commit.gpgSign=false", "commit", "-qm", message);
    }

    public string Git(params string[] args) => GitIn(Root, args);

    public static string GitIn(string dir, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["GIT_AUTHOR_NAME"] = start.Environment["GIT_COMMITTER_NAME"] = "Test";
        start.Environment["GIT_AUTHOR_EMAIL"] = start.Environment["GIT_COMMITTER_EMAIL"] = "test@example.invalid";
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30_000)) { process.Kill(true); throw new TimeoutException(); }
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {error.GetAwaiter().GetResult()}");
        return output.GetAwaiter().GetResult().Trim();
    }

    /// <summary>정션 (관리자 권한 없이 만들 수 있다).</summary>
    public static void Junction(string link, string target)
    {
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "/c", "mklink", "/J", link, target }) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        p.WaitForExit(10_000);
        Assert.True(p.ExitCode == 0, p.StandardError.ReadToEnd());
    }

    public void Dispose() => DeleteTree(Root);

    public static void DeleteTree(string root)
    {
        if (!Directory.Exists(root)) return;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                         .Where(d => (File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0).ToList())
                Directory.Delete(dir); // 정션은 링크만 지운다 (대상은 그대로)
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                File.SetAttributes(path, FileAttributes.Normal);
            Directory.Delete(root, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* 시험 정리 실패는 무시 */ }
    }
}
