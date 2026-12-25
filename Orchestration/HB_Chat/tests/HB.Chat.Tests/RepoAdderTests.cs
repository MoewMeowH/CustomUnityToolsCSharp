using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using HB.Chat;
using Microsoft.Extensions.Options;

namespace HB.Chat.Tests;

/// <summary>진짜 Sync-ProjectFiles.ps1 · add_hooks.py에 작은 규칙 원본(판 둘)을 붙인 HB_Orchestration 폴더 — 진짜 원본 · 대상 목록은 건드리지 않는다.</summary>
public sealed class OrchestrationCopy : IDisposable
{
    public string Root { get; }
    public string Folder => Path.Combine(Root, "HB_Orchestration");
    public string PublishDll => Path.Combine(Root, "Publish_Output", RepoAdder.McpDllName);

    /// <summary>원본 첫 판에만 있던 것 — 지금 판에서는 내용이 바뀌었거나(CLAUDE.md · hook.py) 지워졌다(gone.md).</summary>
    public const string OldClaude = "# 규칙 1\n", OldHook = "print('hook 1')\n", OldGone = "# 지운 명령\n";

    public static readonly string[] Rules =
        ["CLAUDE.md", "AGENTS.md", "REVIEW_GUIDELINES.md", "PROJECT.md", "MISTAKES.md", ".claude/commands/go.md", ".claude/scripts/hook.py"];

    public OrchestrationCopy() : this(Path.Combine(Path.GetTempPath(), "hbchat-orch-" + Guid.NewGuid().ToString("N")[..8])) { }

    internal OrchestrationCopy(string root)
    {
        Root = root;
        var tools = Directory.CreateDirectory(Path.Combine(Folder, "tools")).FullName;
        foreach (var name in new[] { "Sync-ProjectFiles.ps1", "add_hooks.py" }) File.Copy(Path.Combine(Real(), "tools", name), Path.Combine(tools, name));
        foreach (var rule in Rules) Write(rule, "# " + rule + "\n");
        Write("CLAUDE.md", OldClaude);
        Write(".claude/commands/gone.md", OldGone);
        Write(".claude/scripts/hook.py", OldHook);
        TestGit.Init(Folder);
        Commit();
        Write("CLAUDE.md", "# 규칙 2\n");
        Write(".claude/scripts/hook.py", "print('hook 2')\n");
        File.Delete(Path.Combine(Folder, "project-files", ".claude", "commands", "gone.md"));
        Write(".claude/settings.example.json", """{"permissions":{"allow":["Bash(git status:*)"]},"hooks":{"PreToolUse":[{"matcher":"Bash","hooks":[{"type":"command","command":"python -I .claude/scripts/hook.py || exit 2"}]}]}}""");
        File.Copy(Path.Combine(Real(), "project-files", ".mcp.example.json"), Path.Combine(Folder, "project-files", ".mcp.example.json"));
        Commit();
        Directory.CreateDirectory(Path.GetDirectoryName(PublishDll)!);
        File.WriteAllText(PublishDll, "");
    }

    private void Write(string name, string text)
    {
        var path = Path.Combine(Folder, "project-files", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private void Commit()
    {
        TestGit.Run(Folder, "-c", "core.autocrlf=false", "add", "-A");
        TestGit.Run(Folder, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "판");
    }

    private static string Real([CallerFilePath] string file = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", "..", "..", "HB_Orchestration"));

    public void Dispose() => TestGit.Delete(Root);
}

/// <summary>저장소 추가 (<see cref="RepoAdder"/>) — 임시 폴더의 저장소에 진짜 스크립트로.</summary>
public sealed class RepoAdderTests : IClassFixture<OrchestrationCopy>, IDisposable
{
    private readonly OrchestrationCopy _orch;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-add-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _targets;
    private readonly ChatOptions _options;
    private readonly RoomStore _rooms;

    public RepoAdderTests(OrchestrationCopy orch)
    {
        _orch = orch;
        Directory.CreateDirectory(_dir);
        _targets = Path.Combine(_dir, "targets.txt");
        _options = new ChatOptions { DataDir = Path.Combine(_dir, "data") };
        _options.AppWorkspaces = new WorkspaceStore(Path.Combine(_dir, "data", "workspaces.json"), _options.Workspaces, [Path.Combine(_dir, "data")]);
        _options.AppPaths = new PathStore(Path.Combine(_dir, "data", "paths.json"));
        _rooms = new RoomStore(Path.Combine(_dir, "data", "rooms.json"));
    }

    public void Dispose() => TestGit.Delete(_dir);

    private RepoAdder Adder(CliTools.Runner? run = null) => new(Options.Create(_options), _rooms, _orch.Folder, _targets, run);

    private string Repo(string name, params (string File, string Text)[] files)
    {
        var folder = TestGit.Init(Path.Combine(_dir, "repos", name));
        foreach (var (file, text) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, file))!);
            File.WriteAllText(Path.Combine(folder, file), text);
        }
        return folder;
    }

    private static string[] Files(string folder) =>
        [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/')).Where(f => !f.StartsWith(".git/")).Order(StringComparer.Ordinal)];

    private static string Steps(RepoAddedJson added) => string.Join(' ', added.Steps.Select(s => $"{s.Step}:{s.State}"));

    /// <summary>미리 보고 바로 더한다.</summary>
    private static async Task<RepoAddedJson> AddAsync(RepoAdder adder, string folder, string name, bool rules = true, bool hooks = false)
    {
        var (added, error) = await adder.AddAsync(folder, name, rules, hooks, (await adder.PreviewAsync(folder, name, rules)).Seen);
        Assert.Null(error);
        return added!;
    }

    /// <summary>빈 저장소: 미리 본 것이 그대로 생기고, 다시 하면 모두 건너뛴다.</summary>
    [Fact]
    public async Task EmptyRepo_AddsEverything_AgainSkips()
    {
        File.WriteAllText(_targets, "# 대상\nF:\\딴 곳"); // 끝에 줄바꿈 없음
        var folder = Repo("새 저장소 (1)");
        var adder = Adder();
        var preview = await adder.PreviewAsync(folder, "새 것", rules: true);
        Assert.Null(preview.Stop);
        Assert.Equal(OrchestrationCopy.Rules.Order(StringComparer.Ordinal), preview.New.Order(StringComparer.Ordinal));
        Assert.Equal(("new", "new", _orch.PublishDll.Replace('\\', '/')), (preview.Settings, preview.Mcp, preview.McpDll));
        Assert.Equal([".mcp.json", ".claude/push_guard.local.txt", ".claude/share_guard.local.txt", "subagent_in/", "review_tmp/", "docs/image/"], preview.Ignore);
        Assert.True(preview is { NoPushGuard: true, Target: false, Workspace: null, NeedPublish: false });
        Assert.Empty(Files(folder)); // 보기만

        var (added, _) = await adder.AddAsync(folder, "새 것", true, false, preview.Seen);
        Assert.Equal("rules:done settings:done mcp:done target:done workspace:done", Steps(added!));
        Assert.True(added!.Ok);
        Assert.Equal(OrchestrationCopy.Rules.Concat([".claude/settings.json", ".mcp.json"]).Order(StringComparer.Ordinal), Files(folder));
        Assert.Equal(File.ReadAllBytes(Path.Combine(_orch.Folder, "project-files", ".claude", "settings.example.json")), File.ReadAllBytes(Path.Combine(folder, ".claude", "settings.json")));
        Assert.Equal(preview.McpDll, (string?)JsonNode.Parse(File.ReadAllText(Path.Combine(folder, ".mcp.json")))!["mcpServers"]!["hb-orchestration"]!["args"]![0]);
        Assert.Equal($"# 대상\nF:\\딴 곳\n{folder}\n", File.ReadAllText(_targets));
        Assert.Equal(folder, _options.AppWorkspaces!.PathOf("새 것"));

        File.WriteAllText(Path.Combine(folder, ".gitignore"), ".mcp.json\nreview_tmp/\n.claude/*.local.txt\n");
        var again = await adder.PreviewAsync(folder, "다른 이름", rules: true);
        Assert.True(again is { Stop: null, Settings: "same", Mcp: "same", Target: true, Workspace: "새 것" } && again.New.Count + again.Old.Count == 0);
        Assert.Equal(["subagent_in/", "docs/image/"], again.Ignore);
        Assert.Equal("rules:skip settings:skip mcp:skip target:skip workspace:skip", Steps(await AddAsync(adder, folder, "다른 이름")));
        Assert.NotNull((await adder.PreviewAsync(folder, "다른 이름", rules: false)).Stop); // 작업 폴더만이면 할 것이 없다
    }

    /// <summary>프로젝트에서 고친 파일이 있으면 그 이름을 말하며 멈추고, 아무것도 바뀌지 않는다.</summary>
    [Fact]
    public async Task OwnFile_Stops_NothingChanges()
    {
        var folder = Repo("own", ("CLAUDE.md", "# 내 규칙\n"));
        var adder = Adder();
        var preview = await adder.PreviewAsync(folder, "own", rules: true);
        Assert.NotNull(preview.Stop);
        Assert.Equal(["CLAUDE.md"], preview.Differ);
        var (added, _) = await adder.AddAsync(folder, "own", true, false, preview.Seen);
        Assert.False(added!.Ok);
        Assert.Empty(added.Steps);
        Assert.Equal(["CLAUDE.md"], Files(folder));
        Assert.False(File.Exists(_targets));
        Assert.Empty(_options.AppWorkspaces!.All());
    }

    /// <summary>원본의 옛 판 · 원본에서 지운 파일은 다른 파일이 아니라 맞출 것이다.</summary>
    [Fact]
    public async Task OldVersions_AreUpdatedAndRemoved()
    {
        var folder = Repo("old", ("CLAUDE.md", OrchestrationCopy.OldClaude), (".claude/commands/gone.md", OrchestrationCopy.OldGone));
        var adder = Adder();
        var preview = await adder.PreviewAsync(folder, "old", rules: true);
        Assert.Equal(["CLAUDE.md"], preview.Old);
        Assert.Equal([".claude/commands/gone.md"], preview.Removed);
        Assert.True((await AddAsync(adder, folder, "old")).Ok);
        Assert.Equal("# 규칙 2\n", File.ReadAllText(Path.Combine(folder, "CLAUDE.md")));
        Assert.False(File.Exists(Path.Combine(folder, ".claude", "commands", "gone.md")));
    }

    /// <summary>있는 settings.json · .mcp.json은 그대로 두고 빠진 것만 알린다. 켰을 때만 훅을 더하고, 있던 훅과 백업이 남는다.</summary>
    [Fact]
    public async Task ExistingSettings_KeptUnlessAsked()
    {
        const string settings = """{"hooks":{"Stop":[{"hooks":[{"type":"command","command":"echo mine"}]}]}}""", mcp = """{"mcpServers":{"mine":{"command":"x"}}}""";
        var folder = Repo("mine", (".claude/settings.json", settings), (".mcp.json", mcp));
        var adder = Adder();
        var preview = await adder.PreviewAsync(folder, "mine", rules: true);
        Assert.Equal(("gaps", "none", (string?)null), (preview.Settings, preview.Mcp, preview.McpDll));
        Assert.Equal(["빠진 훅 PreToolUse hook.py (Bash)", "빠진 허용 Bash(git status:*)"], preview.Gaps);
        Assert.True(preview.HasHooks);
        Assert.Equal("rules:done settings:skip mcp:skip target:done workspace:done", Steps(await AddAsync(adder, folder, "mine")));
        Assert.Equal(settings, File.ReadAllText(Path.Combine(folder, ".claude", "settings.json")));

        Assert.Equal("rules:skip settings:done mcp:skip target:skip workspace:skip", Steps(await AddAsync(adder, folder, "mine", hooks: true)));
        var merged = File.ReadAllText(Path.Combine(folder, ".claude", "settings.json"));
        Assert.Contains("echo mine", merged);
        Assert.Contains("hook.py", merged);
        Assert.Equal(settings, File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(folder, ".claude"), "settings.json.bak-*"))));
        Assert.Equal(mcp, File.ReadAllText(Path.Combine(folder, ".mcp.json")));
    }

    /// <summary>미리 본 뒤 달라졌으면 아무것도 하지 않고 새 미리 보기를 돌려준다. 더하는 동안 다른 추가는 거절한다.</summary>
    [Fact]
    public async Task ChangedSincePreview_DoesNothing_OneAtATime()
    {
        var folder = Repo("moved");
        var adder = Adder();
        var seen = (await adder.PreviewAsync(folder, "moved", rules: true)).Seen;
        File.WriteAllText(Path.Combine(folder, ".mcp.json"), "{}");
        var first = adder.AddAsync(folder, "moved", true, false, seen);
        Assert.Equal(RepoAdder.BusyError, (await adder.AddAsync(folder, "moved", true, false, seen)).Error);
        var changed = (await first).Added!;
        Assert.Equal("none", changed.Changed!.Mcp);
        Assert.Empty(changed.Steps);
        Assert.Equal([".mcp.json"], Files(folder));
        Assert.True((await adder.AddAsync(folder, "moved", true, false, changed.Changed.Seen)).Added!.Ok);
    }

    /// <summary>복사가 중간에 끊기면 훅을 등록하지 않고 멈추고, 다시 하면 이어진다.</summary>
    [Fact]
    public async Task CopyFails_NoHooks_ThenResumes()
    {
        var folder = Repo("half", (".claude/scripts/hook.py", OrchestrationCopy.OldHook));
        var adder = Adder();
        var seen = (await adder.PreviewAsync(folder, "half", rules: true)).Seen;
        using (File.Open(Path.Combine(folder, ".claude", "scripts", "hook.py"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var (stopped, _) = await adder.AddAsync(folder, "half", true, false, seen);
            Assert.False(stopped!.Ok);
            Assert.Equal("rules:stop", Steps(stopped));
            Assert.Contains("[오류]", stopped.Steps[0].Note);
        }
        Assert.True(File.Exists(Path.Combine(folder, "CLAUDE.md"))); // 앞의 것은 복사됐다
        Assert.False(File.Exists(Path.Combine(folder, ".claude", "settings.json")));
        Assert.Empty(_options.AppWorkspaces!.All());
        Assert.Equal("rules:done settings:done mcp:done target:done workspace:done", Steps(await AddAsync(adder, folder, "half")));
    }

    /// <summary>작업 폴더만: 파일을 만들지도, 스크립트를 부르지도 않는다. 쓸 수 없는 이름 · 폴더는 미리 보기에서 멈춘다.</summary>
    [Fact]
    public async Task WorkspaceOnly_TouchesNothing()
    {
        var folder = Repo("only");
        var adder = Adder((_, _, _) => throw new InvalidOperationException("부르지 않아야 한다"));
        Assert.Equal("workspace:done", Steps(await AddAsync(adder, folder, "only", rules: false)));
        Assert.Empty(Files(folder));
        Assert.False(File.Exists(_targets));
        Assert.NotNull((await adder.PreviewAsync(Repo("other"), "only", rules: false)).Stop); // 이미 있는 이름
        Assert.NotNull((await adder.PreviewAsync(Path.Combine(_dir, "data"), "data", rules: true)).Stop); // 지키는 폴더
        Assert.NotNull((await adder.PreviewAsync(null, null, rules: true)).Stop);
    }

    /// <summary>비교 스크립트를 돌리지 못해도 종료 코드는 1이다(실행 정책 · 백신) — 바꿀 것이 없는 것으로 읽지 않고 멈춘다. 복사가 됐다고 해도 훅 스크립트가 없으면 등록하지 않는다.</summary>
    [Fact]
    public async Task ScriptDidNotRun_Stops_NoHooksWithoutScripts()
    {
        var folder = Repo("blocked");
        CliTools.Runner Fake(string compare) => (c, t, ct) => !c.FileName.EndsWith("powershell.exe", StringComparison.OrdinalIgnoreCase) ? CliTools.RunProcessAsync(c, t, ct)
            : Task.FromResult<(int?, string)>(c.Args.Contains("-Apply") ? (0, "") : (1, compare));
        var adder = Adder(Fake("이 시스템에서 스크립트를 실행할 수 없습니다.\n"));
        var preview = await adder.PreviewAsync(folder, "blocked", rules: true);
        Assert.Contains("비교하지 못했습니다: 이 시스템에서", preview.Stop);
        Assert.False((await adder.AddAsync(folder, "blocked", true, false, preview.Seen)).Added!.Ok);

        var stopped = await AddAsync(Adder(Fake("##SYNC|pending|missing|CLAUDE.md\n")), folder, "blocked");
        Assert.Equal("rules:done settings:stop", Steps(stopped));
        Assert.Contains("hook.py", stopped.Steps[1].Note);
        Assert.Empty(Files(folder));
        Assert.Empty(_options.AppWorkspaces!.All());
    }

    /// <summary>쓸 파일 자리가 링크면 저장소 밖에 쓰게 되므로 멈춘다.</summary>
    [Fact]
    public async Task LinkedFile_Stops()
    {
        var folder = Repo("linked-file");
        var outside = Directory.CreateDirectory(Path.Combine(_dir, "outside-file")).FullName;
        await CliTools.RunProcessAsync(new("cmd.exe", ["/c", "mklink", "/J", Path.Combine(folder, ".mcp.json"), outside]), TimeSpan.FromSeconds(20), default); // 파일 심볼릭 링크는 관리자 권한이 필요해 정션으로
        var stop = (await Adder().PreviewAsync(folder, "linked-file", rules: true)).Stop;
        Assert.Contains("링크", stop);
        Assert.Contains(".mcp.json", stop);
        Directory.Delete(Path.Combine(folder, ".mcp.json")); // 정션만
    }

    /// <summary>키가 겹친 .mcp.json은 못 읽는 것으로, git 저장소가 아니거나 git이 실패한 폴더는 그렇다고 말한다 — .gitignore를 보지 못했으므로.</summary>
    [Fact]
    public async Task BrokenMcpAndGit_AreSaid()
    {
        var twice = Repo("twice", (".mcp.json", """{"mcpServers":{},"mcpServers":{}}"""));
        var preview = await Adder().PreviewAsync(twice, "twice", rules: true);
        Assert.Equal((null, "unreadable", "ok"), (preview.Stop, preview.Mcp, preview.Git));
        var plain = Directory.CreateDirectory(Path.Combine(_dir, "repos", "plain")).FullName;
        preview = await Adder().PreviewAsync(plain, "plain", rules: true);
        Assert.Equal((null, "none"), (preview.Stop, preview.Git));
        Assert.Empty(preview.Ignore);
        Directory.CreateDirectory(Path.Combine(plain, ".git"));
        Assert.Equal("unknown", (await Adder().PreviewAsync(plain, "plain", rules: true)).Git);
    }

    /// <summary>규칙 폴더가 링크면 저장소 밖에 쓰게 되므로 멈춘다.</summary>
    [Fact]
    public async Task LinkedRuleFolder_Stops()
    {
        var folder = Repo("linked");
        var outside = Directory.CreateDirectory(Path.Combine(_dir, "outside")).FullName;
        await CliTools.RunProcessAsync(new("cmd.exe", ["/c", "mklink", "/J", Path.Combine(folder, ".claude"), outside]), TimeSpan.FromSeconds(20), default);
        Assert.Contains("링크", (await Adder().PreviewAsync(folder, "linked", rules: true)).Stop);
        Directory.Delete(Path.Combine(folder, ".claude")); // 정션만
    }

    /// <summary>publish 폴더를 모르면 골라야 하고, 고르면 저장돼 다음부터 채워진다.</summary>
    [Fact]
    public async Task PublishFolder_AskedOnceThenKept()
    {
        var folder = Repo("dll");
        var mine = Directory.CreateDirectory(Path.Combine(_dir, "mine")).FullName;
        Assert.NotNull(RepoAdder.WhyNotPublish(mine));
        Assert.Null(_options.AppPaths!.Set(PathStore.Publish, mine));
        var adder = Adder();
        var missing = await adder.PreviewAsync(folder, "dll", rules: true);
        Assert.True(missing.NeedPublish);
        Assert.Empty((await adder.AddAsync(folder, "dll", true, false, missing.Seen)).Added!.Steps);
        File.WriteAllText(Path.Combine(mine, RepoAdder.McpDllName), "");
        Assert.Null(RepoAdder.WhyNotPublish(mine));
        Assert.Equal(mine.Replace('\\', '/') + "/" + RepoAdder.McpDllName, (await adder.PreviewAsync(folder, "dll", rules: true)).McpDll);
    }

    /// <summary>아래 저장소 찾기: 찾은 저장소 안 · 워크트리 · 받아 온 패키지 · 너무 깊은 곳은 빼고, 이름이 겹치면 숫자를 붙인다.</summary>
    [Fact]
    public void Find_SkipsInsideWorktreesAndPackages()
    {
        string Git(string path, bool file = false)
        {
            var folder = Directory.CreateDirectory(Path.Combine(_dir, "tree", path)).FullName;
            if (file) File.WriteAllText(Path.Combine(folder, ".git"), "gitdir: x");
            else Directory.CreateDirectory(Path.Combine(folder, ".git"));
            return folder;
        }
        var a = Git("a");
        Git("a/inner");
        var same = Git("group/a");
        Git("wt", file: true);
        Git("wt/inside");
        Git("web/node_modules/pkg");
        var edge = Git("1/2/3/edge");
        Git("1/2/3/4/deep");
        Assert.Null(_options.AppWorkspaces!.Add("등록", same, []));
        File.WriteAllText(_targets, "tree/a\n"); // 목록 파일 기준 상대 경로
        var (found, error) = Adder().Find(Path.Combine(_dir, "tree"), below: true);
        Assert.Null(error);
        Assert.Equal([a, same, edge], found!.Repos.Select(r => r.Path));
        Assert.Equal(["a", "a 2", "edge"], found.Repos.Select(r => r.Name));
        Assert.Equal([null, "등록", null], found.Repos.Select(r => r.Workspace));
        Assert.Equal([true, false, false], found.Repos.Select(r => r.Target));
        Assert.Null(found.NoRules);
        Assert.Equal([a], Adder().Find(a, below: true).Repos!.Repos.Select(r => r.Path)); // 고른 폴더가 저장소면 그것만
        var plain = Adder().Find(Path.Combine(_dir, "data"), below: false).Repos!.Repos; // git이 아니어도 그대로
        Assert.NotNull(Assert.Single(plain).Why);
        Assert.NotNull(Adder().Find(Path.Combine(_dir, "없음"), below: true).Error);
    }

    /// <summary>찾는 사이 지워졌거나 열지 못하는 폴더는 그 아래만 건너뛴다. 여기서는 끝이 점인 이름 — 목록에는 나오지만 그 경로로 열면 없는 폴더다.</summary>
    [Fact]
    public void Find_SkipsFolderItCannotOpen()
    {
        var tree = Directory.CreateDirectory(Path.Combine(_dir, "broken-tree")).FullName;
        Directory.CreateDirectory(Path.Combine(tree, "z", ".git"));
        var bad = @"\\?\" + Path.Combine(tree, "bad.");
        Directory.CreateDirectory(bad);
        try
        {
            var (found, error) = Adder().Find(tree, below: true);
            Assert.Null(error);
            Assert.Equal([Path.Combine(tree, "z")], found!.Repos.Select(r => r.Path));
        }
        finally { Directory.Delete(bad); }
    }

    [Fact]
    public void Paths_KeepUnknownKeys_BrokenFileIsNotOverwritten()
    {
        var file = Path.Combine(_dir, "p.json");
        File.WriteAllText(file, """{"version":1,"paths":{"나중":"C:\\x"}}""");
        var store = new PathStore(file);
        Assert.Null(store.Set(PathStore.Publish, @"C:\pub"));
        store = new PathStore(file);
        Assert.Equal((@"C:\pub", @"C:\x"), (store.Get(PathStore.Publish), store.Get("나중")));
        Assert.Null(store.Set(PathStore.Publish, null));
        Assert.Null(new PathStore(file).Get(PathStore.Publish));

        File.WriteAllText(file, "{ 깨짐");
        store = new PathStore(file);
        Assert.Null(store.Get("나중"));
        Assert.NotNull(store.Set(PathStore.Publish, @"C:\pub"));
        Assert.Equal("{ 깨짐", File.ReadAllText(file));
    }
}
