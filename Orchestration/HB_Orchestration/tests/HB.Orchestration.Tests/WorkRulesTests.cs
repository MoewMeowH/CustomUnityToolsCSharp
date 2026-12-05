using System.Text.Json.Nodes;
using HB.Orchestration.Agents.Work;
using HB.Orchestration.Shared;
using HB.Orchestration.Tests.Fakes;

namespace HB.Orchestration.Tests;

/// <summary>작업 모드 서버 정의 검사(3) · 경로 규칙(4).</summary>
public sealed class WorkRulesTests
{
    private static JsonObject Servers(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void Validate_accepts_stdio_servers_in_order()
    {
        var (servers, error) = WorkServerRules.Validate(Servers("""
            { "b": { "command": "C:\\tools\\srv.exe", "args": ["-x", "y"], "env": { "API_KEY": "v" }, "type": "stdio", "startup_timeout_sec": 30 },
              "a": { "command": "npx" } }
            """));
        Assert.Null(error);
        Assert.NotNull(servers);
        Assert.Equal(["b", "a"], servers.Select(s => s.Name));
        Assert.Equal(["-x", "y"], servers[0].Args);
        Assert.Equal("v", servers[0].Env["API_KEY"]);
        Assert.Equal(30, servers[0].StartupTimeoutSec);
        Assert.Empty(servers[1].Env);
    }

    [Theory]
    [InlineData("""{ "s": { "url": "http://x" } }""", "url")]
    [InlineData("""{ "s": { "command": "a", "cwd": "x" } }""", "모르는 키")]
    [InlineData("""{ "s": { "command": "a", "args": ["${HOME}"] } }""", "자리표시자")]
    [InlineData("""{ "s": { "command": "${X}" } }""", "자리표시자")]
    [InlineData("""{ "s": { "command": "a", "env": { "K": "${K:-}" } } }""", "자리표시자")]
    [InlineData("""{ "s": { "command": "tools\\srv.exe" } }""", "상대 경로")]
    [InlineData("""{ "s": { "command": "./srv" } }""", "상대 경로")]
    [InlineData("""{ "s": { "command": "C:srv.exe" } }""", "상대 경로")]
    [InlineData("""{ "s": { "command": "\\srv.exe" } }""", "상대 경로")]
    [InlineData("""{ "s": { "command": "a", "env": { "K": "1" } }, "t": { "command": "b", "env": { "k": "2" } } }""", "같이 있습니다")]
    [InlineData("""{ "s": { "command": "a", "env": { "PATH": "x" } } }""", "쓸 수 없습니다")]
    [InlineData("""{ "s": { "command": "a", "env": { "temp": "x" } } }""", "쓸 수 없습니다")]
    [InlineData("""{ "s": { "command": "a", "env": { "HB_WORK_ROOT": "x" } } }""", "쓸 수 없습니다")]
    [InlineData("""{ "s": { "command": "a", "env": { "codex_home2": "x" } } }""", "쓸 수 없습니다")]
    [InlineData("""{ "s": { "command": "a", "env": { "OPENAI_API_KEY": "x" } } }""", "쓸 수 없습니다")]
    [InlineData("""{ "s": { "command": "a", "env": { "NODE_OPTIONS": "x" } } }""", "쓸 수 없습니다")]
    [InlineData("""{ "s": { "command": "a", "env": { "A*": "x" } } }""", "env 이름")]
    [InlineData("""{ "s": { "command": "a", "env": { "A=B": "x" } } }""", "env 이름")]
    [InlineData("""{ "s": { "command": "a", "env": { "1A": "x" } } }""", "env 이름")]
    [InlineData("""{ "unity": { "command": "a" } }""", "붙이지 않습니다")]
    [InlineData("""{ "HB-Orchestration": { "command": "a" } }""", "붙이지 않습니다")]
    [InlineData("""{ "hb-chat": { "command": "a" } }""", "붙이지 않습니다")]
    [InlineData("""{ "bad name": { "command": "a" } }""", "서버 이름")]
    [InlineData("""{ "s": { "command": "a", "type": "http" } }""", "stdio")]
    [InlineData("""{ "s": { "command": "a", "startup_timeout_sec": 0 } }""", "1~300")]
    [InlineData("""{ "s": { "command": "a", "startup_timeout_sec": 301 } }""", "1~300")]
    [InlineData("""{ "s": { "command": "a", "startup_timeout_sec": "10" } }""", "1~300")]
    [InlineData("""{ "s": { "args": ["x"] } }""", "command")]
    [InlineData("""{ "s": { "command": "a", "args": "x" } }""", "args")]
    [InlineData("""{ "s": { "command": "a", "env": { "K": 1 } } }""", "문자열")]
    public void Validate_rejects(string json, string expected)
    {
        var (servers, error) = WorkServerRules.Validate(Servers(json));
        Assert.Null(servers);
        Assert.Contains(expected, error);
    }

    [Fact]
    public void ResolveWorkdir_accepts_relative_and_rejects_escapes()
    {
        using var repo = new GitRepo(init: false);
        Directory.CreateDirectory(repo.Path("sub/inner"));
        var sibling = repo.Root + "2";
        Directory.CreateDirectory(sibling);
        try
        {
            var root = WorkPaths.RealPath(repo.Root);
            Assert.Equal(root, WorkPaths.ResolveWorkdir(root, null).Full);
            Assert.Equal(root, WorkPaths.ResolveWorkdir(root, ".").Full);
            Assert.Equal(root, WorkPaths.ResolveWorkdir(root, "./").Full);
            Assert.Equal(System.IO.Path.Combine(root, "sub", "inner"), WorkPaths.ResolveWorkdir(root, "sub/inner").Full);
            Assert.Equal(System.IO.Path.Combine(root, "sub", "inner"), WorkPaths.ResolveWorkdir(root, "sub\\inner\\").Full);

            Assert.NotNull(WorkPaths.ResolveWorkdir(root, sibling).Error);                       // 절대
            Assert.NotNull(WorkPaths.ResolveWorkdir(root, "C:foo").Error);                        // 드라이브 상대
            Assert.NotNull(WorkPaths.ResolveWorkdir(root, "\\foo").Error);                        // 루트 상대
            Assert.NotNull(WorkPaths.ResolveWorkdir(root, "/").Error);                            // 정규형이 ""(방 루트)가 되는 루트
            Assert.NotNull(WorkPaths.ResolveWorkdir(root, " \\ ").Error);
            Assert.NotNull(WorkPaths.ResolveWorkdir(root, "sub/../sub").Error);                   // ..
            Assert.NotNull(WorkPaths.ResolveWorkdir(root, "../" + System.IO.Path.GetFileName(sibling)).Error); // 접두사만 같은 형제
            Assert.NotNull(WorkPaths.ResolveWorkdir(root, "missing").Error);                      // 없는 폴더

            GitRepo.Junction(repo.Path("out"), sibling);                                          // 밖을 가리키는 정션
            Assert.Contains("밖", WorkPaths.ResolveWorkdir(root, "out").Error);
        }
        finally { GitRepo.DeleteTree(sibling); }
    }

    [Fact]
    public void RealPath_resolves_junction_root_and_boundaries()
    {
        using var repo = new GitRepo(init: false);
        Directory.CreateDirectory(repo.Path("real/x"));
        GitRepo.Junction(repo.Path("link"), repo.Path("real"));
        var real = WorkPaths.RealPath(repo.Path("real"));
        Assert.Equal(real, WorkPaths.RealPath(repo.Path("link")));
        Assert.Equal(System.IO.Path.Combine(real, "x"), WorkPaths.ResolveWorkdir(WorkPaths.RealPath(repo.Path("link")), "x").Full);

        Assert.True(WorkPaths.IsSameOrUnder(@"C:\a\repo", @"C:\A\Repo\x"));
        Assert.True(WorkPaths.IsSameOrUnder(@"C:\a\repo", @"c:\a\repo"));
        Assert.False(WorkPaths.IsSameOrUnder(@"C:\a\repo", @"C:\a\repo2"));
        Assert.True(WorkPaths.IsSameOrUnder(@"C:\", @"C:\a"));
        Assert.Equal("link", WorkPaths.ReparseAncestor(repo.Root, "link/x/file.txt"));
        Assert.Null(WorkPaths.ReparseAncestor(repo.Root, "real/x/file.txt"));
        Assert.Null(WorkPaths.ReparseAncestor(repo.Root, "link"));   // 대상 자신은 보지 않는다
    }

    [Fact]
    public void TargetKey_ignores_case()
    {
        Assert.Equal(WorkPaths.TargetKey(@"C:\A\Repo"), WorkPaths.TargetKey(@"c:\a\repo"));
        Assert.Equal(16, WorkPaths.TargetKey(@"C:\x").Length);
        Assert.Equal("", WorkPaths.NormalizeWorkdir(null));
        Assert.Equal("", WorkPaths.NormalizeWorkdir("."));
        Assert.Equal("a/b", WorkPaths.NormalizeWorkdir(@".\a\b\"));
    }
}
