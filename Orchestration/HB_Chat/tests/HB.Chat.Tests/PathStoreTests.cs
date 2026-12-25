using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using HB.Chat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HB.Chat.Tests;

/// <summary>화면에서 고른 경로: 설정 파일이 먼저 · 되돌리기 · 깨진 파일과 틀린 값 · 실행 파일 검사.</summary>
public sealed class PathStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "hbchat-paths-" + Guid.NewGuid().ToString("N")[..12])).FullName;
    private string PathsFile => Path.Combine(_dir, "paths.json");

    /// <summary>--version에 판 번호로 답하는 진짜 실행 파일.</summary>
    internal static readonly string Dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet.exe"));

    public void Dispose() => ChatApp.DeleteFolder(_dir);

    private string Exe(string name)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, "");
        return path;
    }

    [Fact]
    public void PathSet_ConfigFirst_ThenPicked_ThenAuto()
    {
        var (mine, picked) = (Exe("mine.exe"), Exe("picked.exe"));
        var o = new ChatOptions { AppPaths = new PathStore(PathsFile) };
        var auto = (o.ResolveClaude(), o.ResolveCodex(), o.ResolveUnityCli(), o.ResolveAgy(), o.WorktreeFolder, o.AgyRelayFolder);
        foreach (var key in new[] { PathStore.Claude, PathStore.Codex, PathStore.Unity, PathStore.Agy }) Assert.Null(o.AppPaths.Set(key, picked));
        foreach (var key in new[] { PathStore.Worktrees, PathStore.AgyRelay }) Assert.Null(o.AppPaths.Set(key, _dir));
        Assert.Equal((picked, picked, picked, picked, _dir, _dir), (o.ResolveClaude(), o.ResolveCodex(), o.ResolveUnityCli(), o.ResolveAgy(), o.WorktreeFolder, o.AgyRelayFolder));
        Assert.Equal(picked, new PathStore(PathsFile).Get(PathStore.Codex)); // 다시 켜도

        (o.ClaudePath, o.CodexPath, o.UnityCliPath, o.AgyPath, o.WorktreeRoot, o.AgyRelayDir) = (mine, mine, mine, mine, @"C:\mine", @"C:\mine");
        Assert.Equal((mine, mine, mine, mine, @"C:\mine", @"C:\mine"), (o.ResolveClaude(), o.ResolveCodex(), o.ResolveUnityCli(), o.ResolveAgy(), o.WorktreeFolder, o.AgyRelayFolder));

        (o.ClaudePath, o.CodexPath, o.UnityCliPath, o.AgyPath, o.WorktreeRoot, o.AgyRelayDir) = (" ", null, null, null, null, null);
        foreach (var key in new[] { PathStore.Claude, PathStore.Codex, PathStore.Unity, PathStore.Agy, PathStore.Worktrees, PathStore.AgyRelay }) Assert.Null(o.AppPaths.Set(key, null));
        Assert.Equal(auto, (o.ResolveClaude(), o.ResolveCodex(), o.ResolveUnityCli(), o.ResolveAgy(), o.WorktreeFolder, o.AgyRelayFolder));
    }

    /// <summary>고른 파일이 사라지면 다른 것을 조용히 띄우지 않고, 고칠 자리를 말한다.</summary>
    [Fact]
    public void PickedFileGone_FailsInsteadOfFallingBack()
    {
        var picked = Exe("picked.exe");
        var o = new ChatOptions { AppPaths = new PathStore(PathsFile) };
        foreach (var (tool, _) in CliTools.Tools) Assert.Null(o.AppPaths.Set(tool, picked));
        File.Delete(picked);
        Assert.Equal((picked, null, null), (o.ResolveClaude(), o.ResolveUnityCli(), o.ResolveAgy()));
        var paths = CliTools.Paths.From(o);
        foreach (var (tool, _) in CliTools.Tools)
        {
            Assert.Null(paths.Exe(tool));
            Assert.False(CliTools.Installs(tool, paths));
            Assert.Equal("설정 → 연결 → 경로의 파일이 없습니다 — 경로를 고치거나 비우세요.", CliTools.UpdateCommand(tool, paths).WhyNot);
        }
    }

    [Fact]
    public void BrokenFile_UsesAuto_AndIsNotOverwritten()
    {
        File.WriteAllText(PathsFile, "{ 깨짐");
        var store = new PathStore(PathsFile);
        Assert.NotNull(store.LoadError);
        Assert.Null(store.Get(PathStore.Codex));
        Assert.NotNull(store.Set(PathStore.Codex, Exe("a.exe")));
        Assert.Equal("{ 깨짐", File.ReadAllText(PathsFile));
    }

    [Fact]
    public void WrongValueInFile_IsSkippedWithReason_AndKept()
    {
        File.WriteAllText(PathsFile, """{"version":1,"paths":{"codex":"tools/codex.exe","agy":"C:\\agy\\agy.cmd","worktrees":"trees","unity":"C:\\u\\unity.exe"}}""");
        var store = new PathStore(PathsFile);
        Assert.All([PathStore.Codex, PathStore.Agy, PathStore.Worktrees], key =>
        {
            Assert.Null(store.Get(key));
            Assert.Contains("쓰지 않습니다", store.Problem(key));
        });
        Assert.Equal((@"C:\u\unity.exe", null), (store.Get(PathStore.Unity), store.Problem(PathStore.Unity)));
        Assert.Null(store.Set(PathStore.Publish, @"C:\p"));
        Assert.Contains("agy.cmd", File.ReadAllText(PathsFile)); // 다른 것을 바꿔도 사라지지 않는다
        Assert.Null(store.Set(PathStore.Agy, null));
        Assert.Null(store.Problem(PathStore.Agy));
    }

    [Fact]
    public void WhyNotExe_OnlyLocalExeFiles()
    {
        var exe = Exe("도구 (1).EXE");
        Assert.Null(PathStore.WhyNotExe($" {exe.Replace('\\', '/')} ", out var full));
        Assert.Equal(exe, full);
        Exe("a.cmd");
        foreach (var (path, word) in new[]
                 {
                     (Path.Combine(_dir, "a.cmd"), ".exe"), (exe + ":x.exe", ".exe"), (null, ".exe"), (_dir, ".exe"),
                     (Path.Combine(_dir, "없음.exe"), "없는 파일"), (Path.Combine(_dir, "없음", "a.exe"), "없는 폴더"),
                     ("a.exe", "드라이브 문자"), (@"\\localhost\c$\a.exe", "드라이브 문자"), (@"\\?\" + exe, "드라이브 문자"),
                 })
            Assert.Contains(word, PathStore.WhyNotExe(path, out _));
        Assert.Contains(".exe", PathStore.WhyNotExe(Directory.CreateDirectory(Path.Combine(_dir, "폴더.exe")).FullName + "\\", out _));
        Assert.Contains("없는 파일", PathStore.WhyNotExe(Path.Combine(_dir, "폴더.exe"), out _));
    }
}

/// <summary>경로 고르기를 실제 앱으로: 확인 · --version · 설정 파일에 적힌 것 · 되돌리기.</summary>
public sealed class PathApiTests(ChatApp app) : IClassFixture<ChatApp>, IDisposable
{
    private readonly HttpClient _client = new() { BaseAddress = app.BaseAddress };

    public void Dispose() => _client.Dispose();

    private ChatOptions Options => app.Services.GetRequiredService<IOptions<ChatOptions>>().Value;

    private async Task<(HttpStatusCode Status, string Text)> SetAsync(string key, string path, bool confirm = true)
    {
        var token = (string)JsonNode.Parse(await _client.GetStringAsync("/v2/token"))!["token"]!;
        using var req = new HttpRequestMessage(HttpMethod.Post, "/Settings?handler=SetPath")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["key"] = key, ["path"] = path, ["confirm"] = confirm ? "true" : "false", ["__RequestVerificationToken"] = token }),
        };
        req.Headers.Add("Origin", app.BaseAddress.GetLeftPart(UriPartial.Authority));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var res = await _client.SendAsync(req);
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    private async Task<JsonNode> RowAsync(string key) =>
        JsonNode.Parse(await _client.GetStringAsync("/Settings?handler=ConnectJson"))!["paths"]!.AsArray().Single(p => (string)p!["key"]! == key)!;

    [Fact]
    public async Task SetPath_Exe_NeedsConfirmAndVersion_ThenResets()
    {
        var before = Options.ResolveUnityCli();
        async Task RefusedAsync(string word, string key, string path, bool confirm = true)
        {
            var (status, text) = await SetAsync(key, path, confirm);
            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.Contains(word, text);
        }
        await RefusedAsync("체크", "unity", PathStoreTests.Dotnet, confirm: false);
        await RefusedAsync(".exe", "unity", Path.Combine(app.Dir, "ws"));
        await RefusedAsync("--version", "unity", Path.Combine(Environment.SystemDirectory, "where.exe")); // 돌기는 하지만 판을 답하지 않는다
        await RefusedAsync("Chat:ClaudePath", "claude", PathStoreTests.Dotnet); // 설정 파일에 적힌 것
        await RefusedAsync("Chat:WorktreeRoot", "worktrees", app.Dir);
        await RefusedAsync("deny", "agyRelay", Directory.CreateDirectory(app.Dir + "-relay").FullName); // 사용자 프로필 안
        Directory.Delete(app.Dir + "-relay");
        await RefusedAsync("알 수 없는", "data", app.Dir);
        Assert.Equal(before, Options.ResolveUnityCli());
        Assert.Equal(("auto", "file"), ((string)(await RowAsync("unity"))["from"]!, (string)(await RowAsync("claude"))["from"]!));

        var (saved, note) = await SetAsync("unity", PathStoreTests.Dotnet);
        Assert.Equal(HttpStatusCode.OK, saved);
        Assert.Contains("판", (string)JsonNode.Parse(note)!["text"]!);
        Assert.Equal(PathStoreTests.Dotnet, Options.ResolveUnityCli(), ignoreCase: true); // 다시 켜지 않고
        var row = await RowAsync("unity");
        Assert.Equal(("screen", null), ((string)row["from"]!, (string?)row["why"]));

        Assert.Equal(HttpStatusCode.OK, (await SetAsync("unity", "")).Status);
        Assert.Equal(before, Options.ResolveUnityCli());
        Assert.Equal("auto", (string)(await RowAsync("unity"))["from"]!);
    }

    /// <summary>워크트리 폴더는 디스크의 최종 이름으로 저장하고(편집 금지 규칙과 비교하는 경로), agy 중계 폴더와 겹치면 받지 않는다.</summary>
    [Fact]
    public async Task SetPath_Worktrees_SavesFinalName_NotOverRelay()
    {
        var folder = Directory.CreateDirectory(app.Dir + "-Trees2").FullName;
        var inside = Directory.CreateDirectory(Path.Combine(folder, "안")).FullName;
        var (root, relay) = (Options.WorktreeRoot, Options.AgyRelayDir);
        Options.WorktreeRoot = null;
        try
        {
            foreach (var over in new[] { folder, inside, Path.Combine(inside, "더 안") })
            {
                Options.AgyRelayDir = over;
                var (status, text) = await SetAsync("worktrees", inside);
                Assert.Equal(HttpStatusCode.BadRequest, status);
                Assert.Contains("중계", text);
            }
            Options.AgyRelayDir = relay;
            Assert.Equal(HttpStatusCode.OK, (await SetAsync("worktrees", folder.ToUpperInvariant())).Status);
            Assert.Equal(folder, Options.AppPaths!.Get(PathStore.Worktrees));
        }
        finally
        {
            Options.AppPaths!.Set(PathStore.Worktrees, null);
            (Options.WorktreeRoot, Options.AgyRelayDir) = (root, relay);
            ChatApp.DeleteFolder(folder);
        }
    }
}
