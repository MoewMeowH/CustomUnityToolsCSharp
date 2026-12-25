using System.Text.Json.Nodes;
using HB.Chat;
using HB.Orchestration.Shared;

namespace HB.Chat.Tests;

/// <summary>Codex 지휘자 방 부품: 편집 판정 · glob · 앱 단계 프로필 · MCP 변환 · 설정 모양 · 대화 기록 읽기.</summary>
public sealed class CodexPartsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-codexparts-" + Guid.NewGuid().ToString("N"));
    private readonly string _ws;

    public CodexPartsTests()
    {
        _ws = Path.Combine(_dir, "ws");
        Directory.CreateDirectory(_ws);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static CodexPolicy.EditGuards Guards(string? whyNoWrite = null, WorkspaceStore.AppWriteRoute route = WorkspaceStore.AppWriteRoute.Card) =>
        new(_ => whyNoWrite, _ => (route, route == WorkspaceStore.AppWriteRoute.Deny ? "막힌 곳" : null));

    [Theory]
    [InlineData(".claude/settings.json", "**/.claude/**", true)]
    [InlineData("a/b/.claude", "**/.claude/**", true)]
    [InlineData("x/.mcp.json", "**/.mcp*.json", true)]
    [InlineData(".mcp.local.json", "**/.mcp*.json", true)]
    [InlineData("src/run.PS1", "**/*.ps1", true)]
    [InlineData("Orchestration/HB_Chat/src/a.cs", "Orchestration/HB_Chat/**", true)]
    [InlineData("src/a.cs", "Orchestration/HB_Chat/**", false)]
    [InlineData("notes/claude.txt", "**/.claude/**", false)]
    [InlineData("a/b.txt", "a/?.txt", true)]
    [InlineData("a/bc.txt", "a/?.txt", false)]
    public void GlobMatch_GitignoreLike(string rel, string pattern, bool expected) =>
        Assert.Equal(expected, CodexPolicy.GlobMatch(rel, pattern));

    [Fact]
    public void JudgeEdit_ByLevelAndPlace()
    {
        string P(string rel) => Path.Combine(_ws, rel);
        var outside = Path.Combine(_dir, "outside", "a.txt");
        Assert.Equal(CodexPolicy.EditVerdict.Deny, CodexPolicy.JudgeEdit(PermissionLevel.Read, _ws, [P("a.txt")], Guards()).Verdict);
        Assert.Equal(CodexPolicy.EditVerdict.Deny, CodexPolicy.JudgeEdit(PermissionLevel.Command, _ws, [], Guards()).Verdict);
        // 명령 단계: 작업 폴더 안은 카드 없이 · 보호 경로 · git 폴더는 거절 · 상대 경로는 작업 폴더 기준
        Assert.Equal(CodexPolicy.EditVerdict.Allow, CodexPolicy.JudgeEdit(PermissionLevel.Command, _ws, [P("src/a.cs"), "b.txt"], Guards()).Verdict);
        Assert.Equal(CodexPolicy.EditVerdict.Deny, CodexPolicy.JudgeEdit(PermissionLevel.Command, _ws, [P("a.txt"), P("CLAUDE.md")], Guards()).Verdict);
        Assert.Equal(CodexPolicy.EditVerdict.Deny, CodexPolicy.JudgeEdit(PermissionLevel.Command, _ws, [P(".git/config")], Guards()).Verdict);
        Assert.Equal(CodexPolicy.EditVerdict.Deny, CodexPolicy.JudgeEdit(PermissionLevel.Command, _ws, [P("sub/.mcp.json")], Guards()).Verdict);
        Assert.Equal(CodexPolicy.EditVerdict.Deny, CodexPolicy.JudgeEdit(PermissionLevel.Command, _ws, ["../ws/../ws/.claude/x"], Guards()).Verdict);
        // 밖: 명령 단계는 쓰기 카드 길
        Assert.Equal(CodexPolicy.EditVerdict.Card, CodexPolicy.JudgeEdit(PermissionLevel.Command, _ws, [outside], Guards()).Verdict);
        Assert.Equal(CodexPolicy.EditVerdict.Deny, CodexPolicy.JudgeEdit(PermissionLevel.Command, _ws, [outside], Guards(whyNoWrite: "보호 폴더")).Verdict);
        // 앱 단계: 작업 폴더의 지시 파일 · 스크립트는 고칠 수 있다 · .claude는 아님 · 밖은 앱 쓰기 길
        Assert.Equal(CodexPolicy.EditVerdict.Allow, CodexPolicy.JudgeEdit(PermissionLevel.App, _ws, [P("CLAUDE.md"), P("run.ps1")], Guards()).Verdict);
        Assert.Equal(CodexPolicy.EditVerdict.Deny, CodexPolicy.JudgeEdit(PermissionLevel.App, _ws, [P(".claude/settings.json")], Guards()).Verdict);
        Assert.Equal(CodexPolicy.EditVerdict.Card, CodexPolicy.JudgeEdit(PermissionLevel.App, _ws, [outside], Guards()).Verdict);
        Assert.Equal(CodexPolicy.EditVerdict.Allow, CodexPolicy.JudgeEdit(PermissionLevel.App, _ws, [outside], Guards(route: WorkspaceStore.AppWriteRoute.AllowFolder)).Verdict);
        Assert.Equal(CodexPolicy.EditVerdict.Deny, CodexPolicy.JudgeEdit(PermissionLevel.App, _ws, [P("a.txt"), outside], Guards(route: WorkspaceStore.AppWriteRoute.Deny)).Verdict);
    }

    [Fact]
    public void AppProfile_ListsExistingProtectedPaths_SkipsBigFolders_RefusesOverBudget()
    {
        Directory.CreateDirectory(Path.Combine(_ws, ".claude"));
        Directory.CreateDirectory(Path.Combine(_ws, "sub", ".claude"));
        File.WriteAllText(Path.Combine(_ws, "sub", ".mcp.json"), "{}");
        Directory.CreateDirectory(Path.Combine(_ws, "node_modules", ".claude"));
        File.WriteAllText(Path.Combine(_ws, "a.txt"), "");
        var (profile, refusal) = CodexPolicy.AppProfile(_ws);
        Assert.Null(refusal);
        Assert.Equal(":workspace", (string?)profile!["extends"]);
        var roots = profile["filesystem"]![":workspace_roots"]!.AsObject();
        Assert.Equal("write", (string?)roots["."]);
        Assert.Equal("read", (string?)roots[".claude"]);
        Assert.Equal("read", (string?)roots["sub/.claude"]);
        Assert.Equal("read", (string?)roots["sub/.mcp.json"]);
        Assert.False(roots.ContainsKey("node_modules/.claude"));
        Assert.Equal(4, roots.Count);

        var (none, tooBig) = CodexPolicy.AppProfile(_ws, new CodexPolicy.ScanBudget(MaxVisits: 2));
        Assert.Null(none);
        Assert.Contains("명령 단계로", tooBig);
    }

    [Fact]
    public void Convert_StdioEnv_ExpandsPassesInheritedByName_RefusesReserved_DropsAppVariables()
    {
        var inherited = new Dictionary<string, string> { ["HOME_DIR"] = "C:/h", ["SAME"] = "v", ["PATH"] = "C:/bin" };
        string? Get(string k) => inherited.TryGetValue(k, out var v) ? v : null;
        var entry = JsonNode.Parse("""
            {"command":"node","args":["${HOME_DIR}/s.js","${MISSING:-def}"],
             "env":{"SAME":"v","TOKEN":"abc","PATH":"C:/bin","HB_AGY_X":"1","HB_WORK_Y":"2","EMPTY":""}}
            """)!.AsObject();
        var (def, env, why) = CodexMcp.Convert(entry, Get);
        Assert.Null(why);
        Assert.Equal("node", (string?)def["command"]);
        Assert.Equal(["C:/h/s.js", "def"], def["args"]!.AsArray().Select(a => (string?)a));
        Assert.Equal(["SAME", "TOKEN", "PATH"], def["env_vars"]!.AsArray().Select(a => (string?)a));
        Assert.Empty(def["env"]!.AsObject());
        Assert.Equal("abc", Assert.Single(env).Value); // 다른 값만 app-server 환경으로
        // 예약 이름을 다른 값으로 바꿔야 하면 붙이지 않는다
        var bad = JsonNode.Parse("""{"command":"node","env":{"CODEX_HOME":"C:/elsewhere"}}""")!.AsObject();
        Assert.Contains("CODEX_HOME", CodexMcp.Convert(bad, Get).Why);
        // http
        var http = JsonNode.Parse("""{"type":"http","url":"http://x/${HOME_DIR}","headers":{"A":"${SAME}"}}""")!.AsObject();
        var (h, _, hWhy) = CodexMcp.Convert(http, Get);
        Assert.Null(hWhy);
        Assert.Equal("http://x/C:/h", (string?)h["url"]);
        Assert.Equal("v", (string?)h["http_headers"]!["A"]);
        Assert.NotNull(CodexMcp.Convert(JsonNode.Parse("""{"type":"sse","url":"x"}""")!.AsObject(), Get).Why);
    }

    [Fact]
    public void Build_HidesToolsByLevel_SkipsEnvClash()
    {
        string? None(string _) => null;
        var read = CodexMcp.Build(PermissionLevel.Read, ("http://127.0.0.1:5000/", "tok"), agy: true, null, [], None);
        var hb = read.Servers[TerminalMcp.Server]!;
        Assert.Equal("http://127.0.0.1:5000" + TerminalMcp.Path, (string?)hb["url"]);
        Assert.Equal("tok", (string?)hb["http_headers"]![TerminalMcp.TokenHeader]);
        var hidden = hb["disabled_tools"]!.AsArray().Select(t => (string?)t).ToList();
        Assert.Contains("room_open", hidden);
        Assert.Contains("terminal_start", hidden);
        Assert.Contains("agy_run", hidden);
        Assert.Equal("prompt", (string?)hb["default_tools_approval_mode"]);
        Assert.False((bool?)hb["required"]);

        var command = CodexMcp.Build(PermissionLevel.Command, ("http://h", "t"), agy: false,
            ("hb-orchestration", JsonNode.Parse("""{"command":"dotnet","env":{"K":"1"}}""")!.AsObject()),
            [("other", JsonNode.Parse("""{"command":"x","env":{"K":"2"}}""")!.AsObject()), ("third", JsonNode.Parse("""{"command":"y","env":{"K":"1"}}""")!.AsObject())], None);
        var commandHidden = command.Servers[TerminalMcp.Server]!["disabled_tools"]!.AsArray().Select(t => (string?)t).ToList();
        Assert.Equal(["agy_run", "room_link", "room_open", "room_report", "room_send", "room_subs"], commandHidden.Order());
        Assert.Equal("hb-orchestration", command.Orchestration);
        Assert.False(command.Servers.ContainsKey("other")); // K를 다른 값으로
        Assert.True(command.Servers.ContainsKey("third"));
        Assert.Contains(command.Warnings, w => w.StartsWith("other:"));
        Assert.Equal("1", command.Env["K"]);
        Assert.Contains("K", command.EnvNames);
    }

    [Fact]
    public void Shape_DisablesTheirs_OverwritesSameName_RenamesOnLeftover_RefusesProfile()
    {
        string? None(string _) => null;
        var set = CodexMcp.Build(PermissionLevel.Command, null, false,
            ("hb-orchestration", JsonNode.Parse("""{"command":"dotnet","env":{"K":"1"}}""")!.AsObject()), [], None);
        var effective = JsonNode.Parse("""
            {"mcp_servers":{"hb-orchestration":{"command":"old","env_vars":["OLD"],"startup_timeout_sec":5},"aimem":{"command":"m","env":{"S":"secret"}}},
             "shell_environment_policy":{"exclude":["MINE"]}}
            """)!.AsObject();
        var (config, shaped, refusal) = CodexMcp.Shape(effective, set, PermissionLevel.Command, null);
        Assert.Null(refusal);
        var servers = config!["mcp_servers"]!.AsObject();
        // 빈 값으로 지울 수 없는 키(startup_timeout_sec)가 남아 이름을 바꿔 붙인다
        Assert.True(servers.ContainsKey("hb-orchestration-hb"));
        Assert.False((bool?)servers["hb-orchestration"]!["enabled"]);
        Assert.False((bool?)servers["aimem"]!["enabled"]);
        Assert.DoesNotContain("secret", config.ToJsonString());
        Assert.Equal("hb-orchestration-hb", shaped!.Orchestration);
        Assert.Equal("hb-orchestration", shaped.OriginalOf("hb-orchestration-hb"));
        Assert.Equal(["hb-orchestration-hb"], shaped.Servers.Select(p => p.Key));
        Assert.Equal(["MINE", "K"], config["shell_environment_policy"]!["exclude"]!.AsArray().Select(x => (string?)x));
        Assert.Null(config["default_permissions"]);

        // 지울 수 있는 키만 남으면 같은 이름을 덮고 남는 키는 빈 값
        var plain = JsonNode.Parse("""{"mcp_servers":{"hb-orchestration":{"command":"old","env_vars":["OLD"],"enabled":false}}}""")!.AsObject();
        var (c2, s2, _) = CodexMcp.Shape(plain, set, PermissionLevel.App, new JsonObject { ["extends"] = ":workspace" });
        var orch = c2!["mcp_servers"]!["hb-orchestration"]!;
        Assert.Equal("dotnet", (string?)orch["command"]);
        Assert.Equal(["K"], orch["env_vars"]!.AsArray().Select(x => (string?)x));
        Assert.True((bool?)orch["enabled"]);
        Assert.Equal("hb-orchestration", s2!.Orchestration);
        Assert.Equal(CodexPolicy.AppProfileName, (string?)c2["default_permissions"]);
        Assert.Equal(":workspace", (string?)c2["permissions"]![CodexPolicy.AppProfileName]!["extends"]);

        Assert.NotNull(CodexMcp.Shape(JsonNode.Parse("""{"profile":"w"}""")!.AsObject(), set, PermissionLevel.Command, null).Refusal);
        Assert.NotNull(CodexMcp.Shape(JsonNode.Parse("""{"default_permissions":"x"}""")!.AsObject(), set, PermissionLevel.Command, null).Refusal);
        Assert.NotNull(CodexMcp.Shape([], set, PermissionLevel.App, null).Refusal); // 앱 단계에 프로필 없음
    }

    [Fact]
    public void JudgeEdit_CodexInstructionsAndConfig_Protected()
    {
        string P(string rel) => Path.Combine(_ws, rel);
        // 명령 단계: Codex 지휘자 지시 · 프로젝트 설정 · 스킬은 거절 (EditDenied — Claude 명령 방과 같음)
        foreach (var rel in new[] { "AGENTS.md", "sub/AGENTS.override.md", ".codex/config.toml", ".agents/skills/x/SKILL.md" })
            Assert.Equal(CodexPolicy.EditVerdict.Deny, CodexPolicy.JudgeEdit(PermissionLevel.Command, _ws, [P(rel)], Guards()).Verdict);
        // 앱 단계: 설정 · 스킬은 거절, 지시 파일은 CLAUDE.md처럼 고칠 수 있다
        Assert.Equal(CodexPolicy.EditVerdict.Deny, CodexPolicy.JudgeEdit(PermissionLevel.App, _ws, [P(".codex/config.toml")], Guards()).Verdict);
        Assert.Equal(CodexPolicy.EditVerdict.Deny, CodexPolicy.JudgeEdit(PermissionLevel.App, _ws, [P(".agents/skills/x/SKILL.md")], Guards()).Verdict);
        Assert.Equal(CodexPolicy.EditVerdict.Allow, CodexPolicy.JudgeEdit(PermissionLevel.App, _ws, [P("AGENTS.md")], Guards()).Verdict);
    }

    [Fact]
    public void AppProfile_RootClaudeAlwaysReadOnly()
    {
        var (profile, refusal) = CodexPolicy.AppProfile(_ws); // .claude가 없는 작업 폴더
        Assert.Null(refusal);
        var roots = profile!["filesystem"]![":workspace_roots"]!.AsObject();
        Assert.Equal("read", (string?)roots[".claude"]);
        Assert.Equal(2, roots.Count);
    }

    [Fact]
    public void Build_EnvClash_CountsInheritedPassThrough()
    {
        string? Inherited(string k) => k == "K" ? "old" : null;
        var changes = JsonNode.Parse("""{"command":"a","env":{"K":"new"}}""")!.AsObject();
        var keeps = JsonNode.Parse("""{"command":"b","env":{"K":"old"}}""")!.AsObject(); // 물려받은 값 그대로 — 이름만 넘긴다
        // 바꾸는 서버가 먼저면 물려받기만 하는 서버를 뺀다 (app-server 환경은 new라 그 서버도 new를 받는다)
        var first = CodexMcp.Build(PermissionLevel.Command, null, false, null, [("a", changes), ("b", keeps)], Inherited);
        Assert.True(first.Servers.ContainsKey("a"));
        Assert.False(first.Servers.ContainsKey("b"));
        Assert.Contains(first.Warnings, w => w.StartsWith("b:"));
        // 차례가 반대여도
        var second = CodexMcp.Build(PermissionLevel.Command, null, false, null, [("b", keeps.DeepClone().AsObject()), ("a", changes.DeepClone().AsObject())], Inherited);
        Assert.True(second.Servers.ContainsKey("b"));
        Assert.False(second.Servers.ContainsKey("a"));
        Assert.False(second.Env.ContainsKey("K"));
    }

    [Fact]
    public void Shape_RefusesSameNamePermissionProfileAtApp_AndOddShapes()
    {
        string? None(string _) => null;
        var set = CodexMcp.Build(PermissionLevel.Command, null, false, null, [], None);
        var profile = new JsonObject { ["extends"] = ":workspace" };
        var theirs = JsonNode.Parse("""{"permissions":{"hb":{"filesystem":{"C:/":"write"}}}}""")!.AsObject();
        Assert.Contains("permissions.hb", CodexMcp.Shape(theirs, set, PermissionLevel.App, profile).Refusal);
        Assert.Null(CodexMcp.Shape(theirs, set, PermissionLevel.Command, null).Refusal); // 앱 단계가 아니면 쓰이지 않는다
        Assert.Null(CodexMcp.Shape(JsonNode.Parse("""{"permissions":{"other":{}}}""")!.AsObject(), set, PermissionLevel.App, profile).Refusal);
        // 모양이 다른 값은 예외 대신 거절
        Assert.NotNull(CodexMcp.Shape(JsonNode.Parse("""{"profile":5}""")!.AsObject(), set, PermissionLevel.Command, null).Refusal);
        Assert.NotNull(CodexMcp.Shape(JsonNode.Parse("""{"shell_environment_policy":"x"}""")!.AsObject(), set, PermissionLevel.Command, null).Refusal);
        Assert.NotNull(CodexMcp.Shape(JsonNode.Parse("""{"mcp_servers":[]}""")!.AsObject(), set, PermissionLevel.Command, null).Refusal);
        Assert.Null(CodexMcp.Shape(JsonNode.Parse("""{"profile":"","shell_environment_policy":{"exclude":[1,"A"]}}""")!.AsObject(), set, PermissionLevel.Command, null).Refusal);
    }

    [Theory]
    [InlineData("a\nfailed to start\n", "failed to start")]
    [InlineData("a\nOPENAI_API_KEY=sk-123\n", "(stderr 마지막 줄은 값이 들어 있을 수 있어 가림)")]
    [InlineData("a\nheader \"Bearer x\"\n", "(stderr 마지막 줄은 값이 들어 있을 수 있어 가림)")]
    public void LastLine_MasksLinesThatMayHoldValues(string tail, string expected) =>
        Assert.Equal(expected, CodexConductor.LastLine(tail));

    /// <summary>앞 줄이 쓰다 끊겼으면 새 줄에서 시작한다 — 이어 붙이면 다음 말까지 못 읽는다.</summary>
    [Fact]
    public void ChatLog_AppendAfterCutLine_StartsNewLine()
    {
        var log = new CodexChatLog(() => Path.Combine(_dir, "data"));
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(log.Append(session, CodexChatLog.User, "하나"));
        File.AppendAllText(log.PathOf(session), "{\"v\":1,\"kind\":\"assistant\",\"text\":\"쓰다");
        Assert.Null(log.Append(session, CodexChatLog.User, "둘"));
        Assert.Null(log.Append(session, CodexChatLog.Assistant, "셋"));
        var (chat, _) = CodexChatLog.ReadMore(log.PathOf(session), null);
        Assert.Equal(["하나", "둘", "셋"], chat.Entries.Select(e => e.Text));
        Assert.Equal(1, chat.UnknownLines);
        Assert.Equal(4, File.ReadAllLines(log.PathOf(session)).Length); // 빈 줄을 끼우지 않는다
    }

    [Fact]
    public void ChatLog_ReadsIncrementally_AttachesTools_KeepsUnfinishedLine()
    {
        var data = Path.Combine(_dir, "data");
        var log = new CodexChatLog(() => data);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(log.Append(session, CodexChatLog.User, "안녕"));
        Assert.Null(log.Append(session, CodexChatLog.Tools, tools: ["PowerShell"], targets: ["git status"]));
        Assert.Null(log.Append(session, CodexChatLog.Assistant, "생각 중", narration: true));
        var path = log.PathOf(session);
        var (chat, resume) = CodexChatLog.ReadMore(path, null);
        Assert.Equal(2, chat.Entries.Count);
        Assert.Equal(["PowerShell"], chat.Entries[1].Tools);
        Assert.True(chat.Entries[1].Narration);

        // 덜 쓴 줄은 다음에 — 이어 읽기는 붙은 줄만
        Assert.Null(log.Append(session, CodexChatLog.Tools, tools: ["Edit"], targets: ["a.txt"]));
        File.AppendAllText(path, "{\"v\":1,\"kind\":\"user\",\"text\":\"덜");
        (chat, resume) = CodexChatLog.ReadMore(path, resume);
        Assert.Equal(2, chat.Entries.Count);
        File.AppendAllText(path, " 씀\"}\n");
        Assert.Null(log.Append(session, CodexChatLog.Partial, "조각"));
        Assert.Null(log.Append(session, CodexChatLog.Note, "실행 오류: x"));
        File.AppendAllText(path, "not json\n");
        (chat, _) = CodexChatLog.ReadMore(path, resume);
        // 사용자 말이 오기 전 남은 도구 묶음은 빈 지휘자 말로
        Assert.Equal(ChatSpeaker.Conductor, chat.Entries[2].Speaker);
        Assert.Equal("", chat.Entries[2].Text);
        Assert.Equal(["Edit"], chat.Entries[2].Tools);
        Assert.Equal("덜 씀", chat.Entries[3].Text);
        Assert.Equal("조각\n\n(중지됨)", chat.Entries[4].Text);
        Assert.Equal(ChatSpeaker.System, chat.Entries[5].Speaker);
        Assert.Equal(1, chat.UnknownLines);

        Assert.Throws<ArgumentException>(() => log.PathOf("../evil"));
        log.Delete(session);
        Assert.False(File.Exists(path));
    }
}
