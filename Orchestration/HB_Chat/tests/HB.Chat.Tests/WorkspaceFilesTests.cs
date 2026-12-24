using System.Diagnostics;
using System.Text;
using HB.Chat;

namespace HB.Chat.Tests;

/// <summary>대화 글 속 경로 → 작업 폴더의 실제 파일.</summary>
public sealed class WorkspaceFilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hbchat-files-" + Guid.NewGuid().ToString("N")[..12]);
    private string Ws => Path.Combine(_root, "ws");

    public void Dispose()
    {
        var link = Path.Combine(Ws, "link");
        if (Directory.Exists(link)) Directory.Delete(link); // junction만 뗀다
        ChatApp.DeleteFolder(_root);
    }

    private void Write(string rel, string text = "x")
    {
        var path = Path.GetFullPath(Path.Combine(Ws, rel));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static void Run(string exe, string cwd, params string[] args)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args) { WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    private async Task<string> FindAsync(string text, params string[]? listed)
    {
        var found = await WorkspaceFiles.FindAsync(Ws, [text], () => Task.FromResult<IReadOnlyList<string>?>(listed));
        return found.TryGetValue(text, out var f) ? f.Path + (f.Line is { } n ? $"@{n}" : "") : "-";
    }

    [Fact]
    public async Task Find_ExactPathsAndLines()
    {
        Write("src/a b.cs");
        Write("run.bat");
        Assert.Equal("src/a b.cs", await FindAsync("src/a b.cs"));
        Assert.Equal("src/a b.cs@12", await FindAsync(@"src\a b.cs:12"));
        Assert.Equal("src/a b.cs@12", await FindAsync("./src/a b.cs:12-20"));
        Assert.Equal("src/a b.cs@7", await FindAsync("src/a b.cs#L7"));
        Assert.Equal("src/a b.cs@3", await FindAsync(Path.Combine(Ws, "src", "a b.cs") + ":3:9"));
        Assert.Equal("run.bat", await FindAsync("run.bat"));
        Assert.Equal("-", await FindAsync("src"));
        Assert.Equal("-", await FindAsync("src/none.cs"));
        Assert.Equal("-", await FindAsync("run.bat:３")); // 전각 숫자는 줄 번호가 아니다 (예외도 아니다)
    }

    [Fact]
    public async Task Find_ShortName_OnlyWhenOneRealFile()
    {
        Write("src/One.cs");
        Write("src/Two.cs");
        Write("tests/Two.cs");
        string[] listed = ["src/One.cs", "old/One.cs", "src/Two.cs", "tests/Two.cs", "src/NotOne.cs", "../out.cs"]; // old/One.cs는 지운 파일
        Assert.Equal("src/One.cs@5", await FindAsync("one.cs:5", listed));
        Assert.Equal("-", await FindAsync("Two.cs", listed));
        Assert.Equal("tests/Two.cs", await FindAsync("tests/Two.cs", listed));
        Write("a/deep/dir/Three.cs");
        Assert.Equal("a/deep/dir/Three.cs", await FindAsync("dir/Three.cs", "a/deep/dir/Three.cs"));
        Assert.Equal("-", await FindAsync("ir/Three.cs", "a/deep/dir/Three.cs")); // 폴더 이름의 뒷부분만 맞는 것
        Assert.Equal("-", await FindAsync("One.cs", null)); // git이 답하지 않음
    }

    [Fact]
    public async Task Find_NeverLeavesWorkspaceOrShowsSecrets()
    {
        Write("a.txt");
        Write("../out/secret.txt");
        Write(".env");
        Write("sub/server.pem");
        Write(".git/config");
        Write(".ssh/config");
        Write("sub/.codex/auth.json");
        Write(".mcp.json.bak-20261020");
        Write(".claude/commands/mode.md");
        var outside = Path.Combine(_root, "out");
        Run("cmd.exe", Ws, "/c", "mklink", "/J", Path.Combine(Ws, "link"), outside);
        Assert.True(File.Exists(Path.Combine(Ws, "link", "secret.txt"))); // junction은 정말 만들어졌다
        foreach (var bad in new[] { "../out/secret.txt", "sub/../../out/secret.txt", "link/secret.txt", Path.Combine(outside, "secret.txt"), "/a.txt", "a.txt.", "a.txt ::$DATA", "a.txt::$DATA",
                     ".env", "sub/server.pem", ".git/config", ".GIT/config", ".ssh/config", "sub/.codex/auth.json", ".mcp.json.bak-20261020", "NUL.txt", @"\\?\" + Path.Combine(Ws, "a.txt"), new string('a', 5000) + ".txt" })
        {
            Assert.Equal("-", await FindAsync(bad, "link/secret.txt", "../out/secret.txt", ".env", "sub/server.pem"));
            Assert.Null(WorkspaceFiles.Open(Ws, bad));
        }
        Assert.Equal("-", await FindAsync("secret.txt", "link/secret.txt"));
        Assert.Equal("-", await FindAsync("server.pem", "sub/server.pem"));
        Assert.NotNull(WorkspaceFiles.Open(Ws, "a.txt"));
        Assert.NotNull(WorkspaceFiles.Open(Ws, ".claude/commands/mode.md")); // 규칙 문서는 연다
        Assert.Null(WorkspaceFiles.Open(null, "a.txt"));
    }

    [Fact]
    public void Read_TextEncodings_BinaryAndBig()
    {
        (string? Text, string? Why) Read(string name, byte[] bytes)
        {
            Write(name);
            File.WriteAllBytes(Path.Combine(Ws, name), bytes);
            return WorkspaceFiles.Read(new FileInfo(Path.Combine(Ws, name)));
        }
        Assert.Equal("가\n나", Read("utf8.txt", Encoding.UTF8.GetBytes("가\r\n나")).Text);
        Assert.Equal("가", Read("bom.txt", [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes("가")]).Text);
        Assert.Equal("가", Read("utf16.txt", [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("가")]).Text);
        Assert.Equal(Terminals.AnsiEncoding.GetString([0xB0, 0xA1]), Read("ansi.txt", [0xB0, 0xA1]).Text);
        Assert.Contains("글 파일이 아니라", Read("a.exe", [0x4D, 0x5A, 0, 1]).Why);
        Assert.Contains("1MB를 넘어", Read("big.txt", new byte[WorkspaceFiles.MaxBytes + 1]).Why);
        Assert.Equal("", Read("empty.txt", []).Text);
    }

    [Fact]
    public async Task GitFiles_TrackedAndNew_NotIgnored()
    {
        Write("sub/한글.cs");
        Write("new.cs");
        Write("skip.log");
        Write(".gitignore", "*.log\n");
        Run("git", Ws, "init", "-q");
        Run("git", Ws, "add", "sub");
        var git = new GitChanges();
        Assert.Equal([".gitignore", "new.cs", "sub/한글.cs"], (await git.FilesAsync(Ws))!.Order(StringComparer.Ordinal));
        Assert.Equal(["한글.cs"], (await git.FilesAsync(Path.Combine(Ws, "sub")))!); // 저장소 하위 폴더면 그 폴더 기준
        Assert.Null(await git.FilesAsync(_root));
    }

    /// <summary>파일 목록 · 변경 탭은 저절로 도니, 저장소 설정(core.fsmonitor)이 시키는 프로그램이 돌면 안 된다.</summary>
    [Theory]
    [InlineData(false), InlineData(true)]
    public async Task Git_DoesNotRunProgramFromRepoConfig(bool bareShape)
    {
        var marker = Path.Combine(_root, "ran.txt");
        Write("a.txt");
        Write("../hook.sh", $"#!/bin/sh\necho ran >> '{marker.Replace('\\', '/')}'\nexit 1\n");
        var hook = Path.Combine(_root, "hook.sh").Replace('\\', '/');
        if (bareShape) // .git이라는 이름 없이 저장소 모양만 갖춘 폴더
        {
            Directory.CreateDirectory(Path.Combine(Ws, "objects"));
            Directory.CreateDirectory(Path.Combine(Ws, "refs"));
            Write("HEAD", "ref: refs/heads/main\n");
            Write("config", $"[core]\n\trepositoryformatversion = 0\n\tbare = false\n\tworktree = .\n\tfsmonitor = {hook}\n");
        }
        else
        {
            Run("git", Ws, "init", "-q");
            Run("git", Ws, "config", "core.fsmonitor", hook);
        }
        Run("git", Ws, "ls-files", "-co");
        Assert.True(File.Exists(marker)); // 막지 않으면 정말 돈다
        File.Delete(marker);

        var files = await new GitChanges().FilesAsync(Ws);
        Assert.False(File.Exists(marker));
        if (bareShape) Assert.Null(files);
        else Assert.Equal(["a.txt"], files!);
    }
}
