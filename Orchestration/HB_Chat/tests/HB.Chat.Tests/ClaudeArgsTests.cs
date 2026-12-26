using HB.Chat;

namespace HB.Chat.Tests;

/// <summary>권한 단계 → claude 인자 (+ 0번 실측 B · C).</summary>
public sealed class ClaudeArgsTests
{
    private const string Sid = "15eb061e-7153-4c14-83ba-083385ed6945";
    private static readonly string[] Models = ["opus", "haiku"];

    private static RunSpec Spec(PermissionLevel level, bool resume = false, string? mcp = "C:/data/mcp.json", string model = "opus") =>
        new(level, model, Sid, resume, mcp, "hb-orchestration", "규칙");

    private static string Joined(IReadOnlyList<string> args) => string.Join(" | ", args);

    [Fact]
    public void Effort_AddedAfterModel_OnlyKnownLevels()
    {
        // Claude 앱 기능 B: 추론 강도 — 목록 값은 --effort, 없으면 넣지 않음, 모르는 값은 실행 전에 막음
        var args = ClaudeArgs.Build(Spec(PermissionLevel.Read) with { Effort = "high" }, Models);
        Assert.Contains("--model | opus | --effort | high | --session-id", Joined(args));
        Assert.DoesNotContain("--effort", ClaudeArgs.Build(Spec(PermissionLevel.Read), Models));
        Assert.Throws<ArgumentException>(() => ClaudeArgs.Build(Spec(PermissionLevel.Read) with { Effort = "ultra" }, Models));
        Assert.Throws<ArgumentException>(() => ClaudeArgs.Build(Spec(PermissionLevel.Read) with { Effort = "high --dangerously" }, Models));
    }

    [Theory]
    [InlineData(PermissionLevel.Read)]
    [InlineData(PermissionLevel.Command)]
    [InlineData(PermissionLevel.App)]
    public void AutoCompactWindow_AddedAtEveryLevel_ZeroOmits_TooSmallThrows(PermissionLevel level)
    {
        Assert.Contains("--autocompact | 233000 | ", Joined(ClaudeArgs.Build(Spec(level) with { AutoCompactWindow = 233_000 }, Models)));
        Assert.Contains("--autocompact | 100000 | ", Joined(ClaudeArgs.Build(Spec(level, resume: true) with { AutoCompactWindow = 100_000 }, Models)));
        Assert.DoesNotContain("--autocompact", ClaudeArgs.Build(Spec(level), Models));
        Assert.Throws<ArgumentException>(() => ClaudeArgs.Build(Spec(level) with { AutoCompactWindow = 99_999 }, Models));
        Assert.Throws<ArgumentException>(() => ClaudeArgs.Build(Spec(level) with { AutoCompactWindow = -1 }, Models));
    }

    [Fact]
    public void RunEnvironment_KeepsWorkingDir_AtEveryLevel()
    {
        foreach (var level in Enum.GetValues<PermissionLevel>())
        {
            Assert.Equal("1", ClaudeArgs.RunEnvironment(level, null)["CLAUDE_BASH_MAINTAIN_PROJECT_WORKING_DIR"]);
            Assert.Equal("1", ClaudeArgs.RunEnvironment(level, "medium")["CLAUDE_BASH_MAINTAIN_PROJECT_WORKING_DIR"]);
            Assert.Equal("true", ClaudeArgs.RunEnvironment(level, null)[ClaudeArgs.FileCheckpointVariable]); // 없으면 답을 되돌릴 때 파일을 못 돌린다
        }
    }

    [Fact]
    public void RunEnvironment_SubagentEffort_OnlyAgentLevels_KnownValues()
    {
        // claude 2.1.316 CLAUDE_CODE_SUBAGENT_EFFORT: 서브에이전트를 쓰는 단계(읽기 · 앱)만, 빈 값은 넣지 않음, 모르는 값은 실행 전에 막음
        Assert.Equal("medium", ClaudeArgs.RunEnvironment(PermissionLevel.Read, "medium")[ClaudeArgs.SubagentEffortVariable]);
        Assert.Equal("low", ClaudeArgs.RunEnvironment(PermissionLevel.App, " low ")[ClaudeArgs.SubagentEffortVariable]);
        Assert.DoesNotContain(ClaudeArgs.SubagentEffortVariable, ClaudeArgs.RunEnvironment(PermissionLevel.Command, "medium"));
        Assert.DoesNotContain(ClaudeArgs.SubagentEffortVariable, ClaudeArgs.RunEnvironment(PermissionLevel.App, ""));
        Assert.DoesNotContain(ClaudeArgs.SubagentEffortVariable, ClaudeArgs.RunEnvironment(PermissionLevel.App, null));
        Assert.Throws<ArgumentException>(() => ClaudeArgs.RunEnvironment(PermissionLevel.App, "ultra"));
        Assert.DoesNotContain(ClaudeArgs.SubagentEffortVariable, ClaudeArgs.RunEnvironment(PermissionLevel.Command, "ultra")); // 서브에이전트가 없는 단계는 값을 보지 않는다
    }

    [Fact]
    public void Plan_PermissionModePlan_AndExitPlanModeTool_CommandOnly()
    {
        // Claude 앱 기능 C (2.1.312 실측): 계획 모드 + 승인 도구 ExitPlanMode
        var command = Joined(ClaudeArgs.Build(Spec(PermissionLevel.Command) with { Plan = true }, Models));
        Assert.Contains("TaskUpdate,WebSearch,WebFetch,ExitPlanMode | --permission-mode | plan", command);
        // 서브에이전트는 읽기 방만 — 명령 방은 정의의 acceptEdits가 명령 카드를 건너뛰었다 (/self-review security 42f9d47dc4 C1)
        Assert.DoesNotContain(",Agent", Joined(ClaudeArgs.Build(Spec(PermissionLevel.Command), Models)));
        Assert.DoesNotContain(",Agent", command);
        Assert.Equal((true, false, true), (ClaudeArgs.AllowsAgents(PermissionLevel.Read), ClaudeArgs.AllowsAgents(PermissionLevel.Command), ClaudeArgs.AllowsAgents(PermissionLevel.App)));
        Assert.DoesNotContain("ExitPlanMode", Joined(ClaudeArgs.Build(Spec(PermissionLevel.Command), Models))); // 끄면 없음
        Assert.Throws<ArgumentException>(() => ClaudeArgs.Build(Spec(PermissionLevel.Read) with { Plan = true }, Models));
        Assert.Equal(("default", (string?)null, "auto"), (ClaudeArgs.PlanMode(PermissionLevel.Command), ClaudeArgs.PlanMode(PermissionLevel.Read), ClaudeArgs.PlanMode(PermissionLevel.App)));
    }

    [Fact]
    public void PlanRequest_ParsesPlanText_AllowAnswerSetsMode()
    {
        var plan = ApprovalRequest.Parse("""{"tool_name":"ExitPlanMode","input":{"plan":"# 계획\n1. 고치기","planFilePath":"C:\\p.md"},"permission_suggestions":null}""")!;
        Assert.True(plan.IsPlan);
        Assert.Equal("# 계획\n1. 고치기", plan.Summary);
        var big = ApprovalRequest.Parse("{\"tool_name\":\"ExitPlanMode\",\"input\":{\"plan\":\"" + new string('x', ApprovalRequest.MaxSummaryChars + 5) + "\"}}")!;
        Assert.True(big.Truncated);
        Assert.False(big.DenyOnly); // 계획은 잘려도 허용 가능 (명령 실행이 아님)

        // 보이지 않는 키는 이름을 카드에, 허용 입력에서는 뺀다 (/self-review security d3dd55b237 C1)
        var withExtra = ApprovalRequest.Parse("""{"tool_name":"ExitPlanMode","input":{"plan":"p","planFilePath":"f","allowedPrompts":[{"tool":"Bash"}]}}""")!;
        Assert.Equal("allowedPrompts", withExtra.Extra);
        Assert.Equal("""{"plan":"p","planFilePath":"f"}""", ApprovalRequest.PlanInput("""{"plan":"p","planFilePath":"f","allowedPrompts":[{"tool":"Bash"}],"x":1}"""));
        Assert.Equal("{}", ApprovalRequest.PlanInput("not json"));

        using var doc = System.Text.Json.JsonDocument.Parse(PermissionDecision.AllowPlan("""{"plan":"p"}""", "default"));
        var r = doc.RootElement;
        Assert.Equal("allow", r.GetProperty("behavior").GetString());
        Assert.Equal("p", r.GetProperty("updatedInput").GetProperty("plan").GetString());
        var perm = r.GetProperty("updatedPermissions")[0];
        Assert.Equal(("setMode", "default", "session"), (perm.GetProperty("type").GetString(), perm.GetProperty("mode").GetString(), perm.GetProperty("destination").GetString()));
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("  ", null, null)]
    [InlineData("max", "max", null)]
    [InlineData(" low ", "low", null)]
    [InlineData("HIGH", null, "알 수 없는 추론 강도예요.")] // 대소문자도 CLI 값 그대로만
    [InlineData("auto", null, "알 수 없는 추론 강도예요.")]
    public void RoomEffort_Clean(string? input, string? value, string? error) => Assert.Equal((value, error), RoomEffort.Clean(input));

    [Fact]
    public void Fork_FirstRunResumesSourceIntoThisSession()
    {
        // 갈래 방 첫 실행 (2-2 c, 0번 실측: fork-session + session-id → 그 ID로 갈라짐)
        const string source = "2ac92fd3-e819-408f-a834-c33490b7c038";
        var args = ClaudeArgs.Build(Spec(PermissionLevel.Read) with { ForkFrom = source }, Models);
        Assert.Contains("--resume | " + source + " | --fork-session | --session-id | " + Sid, Joined(args));
        Assert.Single(args, a => a == "--session-id");

        // 이어 쓰기(resume)면 갈래 인자를 쓰지 않는다
        var resumed = ClaudeArgs.Build(Spec(PermissionLevel.Read, resume: true) with { ForkFrom = source }, Models);
        Assert.DoesNotContain("--fork-session", resumed);
        Assert.Contains("--resume | " + Sid, Joined(resumed));

        Assert.Throws<ArgumentException>(() => ClaudeArgs.Build(Spec(PermissionLevel.Read) with { ForkFrom = "not-a-uuid" }, Models));
        Assert.Throws<ArgumentException>(() => ClaudeArgs.Build(Spec(PermissionLevel.Read) with { ForkFrom = Sid }, Models));
    }

    [Fact]
    public void Read_HasReadToolsAndOnlyTheOneMcpServer()
    {
        var args = ClaudeArgs.Build(Spec(PermissionLevel.Read), Models);
        // AskUserQuestion: 질문 카드 (3차 a — stdio 호스트에서만 도구 목록에 들어온다)
        Assert.Contains("--tools | Read,Grep,Glob,AskUserQuestion,TaskCreate,TaskGet,TaskList,TaskUpdate,WebSearch,WebFetch,Agent | --strict-mcp-config | --mcp-config | C:/data/mcp.json | --allowedTools | mcp__hb-orchestration", Joined(args));
        Assert.DoesNotContain("--permission-mode", args);
        Assert.Equal("stdio", args[args.ToList().IndexOf("--permission-prompt-tool") + 1]);
    }

    [Fact]
    public void AskRunMode_AllowsOtherServerToolsButNotRunMode()
    {
        // 외부 요청 전에 묻기: 서버 전체 대신 도구 넷만 미리 허용 — run_mode는 앱에 물어 카드가 뜬다
        var args = ClaudeArgs.Build(Spec(PermissionLevel.Read) with { AskRunMode = true }, Models);
        Assert.Contains("--allowedTools | mcp__hb-orchestration__list_modes | mcp__hb-orchestration__save_result | mcp__hb-orchestration__record_verdicts | " +
                        "mcp__hb-orchestration__server_info", Joined(args));
        Assert.DoesNotContain("mcp__hb-orchestration", args);
        Assert.DoesNotContain(args, a => a.Contains("run_mode", StringComparison.Ordinal));
    }

    [Fact]
    public void Command_DeniesSettingsScriptsAndInstructionFiles()
    {
        // 편집 금지 경로는 --disallowedTools 바로 뒤에 Edit(…)으로 이어지고, 다음 인자는 다른 플래그다 (가변 인자가 끝나는 곳).
        var args = ClaudeArgs.Build(Spec(PermissionLevel.Command), Models).ToList();
        var at = args.IndexOf("--disallowedTools");
        Assert.True(at > 0);
        var rules = args.Skip(at + 1).TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();
        Assert.Equal(ClaudeArgs.EditDenied.Select(p => $"Edit({p})"), rules);
        foreach (var must in new[] { "Edit(Orchestration/HB_Chat/**)", "Edit(**/appsettings*.json)", "Edit(**/CLAUDE.md)", "Edit(**/AGENTS*.md)", "Edit(**/*.bat)", "Edit(Orchestration/Publish_Output/**)" })
            Assert.Contains(must, rules);

        // 읽기 단계에는 편집 도구가 없어 금지 규칙도 없다.
        Assert.DoesNotContain("--disallowedTools", ClaudeArgs.Build(Spec(PermissionLevel.Read), Models));
    }

    /// <summary>Chrome 쓰기 (결정 "앱 단계만"): 켠 앱 방만 --chrome, 그 밖은 모두 --no-chrome (사용자 설정 기본값이 켜져 있어도).</summary>
    [Fact]
    public void Chrome_OnlyAppLevel_OthersNoChrome()
    {
        Assert.Contains("--chrome", ClaudeArgs.Build(Spec(PermissionLevel.App) with { Chrome = true }, Models));
        Assert.DoesNotContain("--no-chrome", ClaudeArgs.Build(Spec(PermissionLevel.App) with { Chrome = true }, Models));
        foreach (var spec in new[] { Spec(PermissionLevel.App), Spec(PermissionLevel.Read) with { Chrome = true }, Spec(PermissionLevel.Command) with { Chrome = true } })
        {
            var args = ClaudeArgs.Build(spec, Models);
            Assert.Contains("--no-chrome", args);
            Assert.DoesNotContain("--chrome", args);
        }
    }

    /// <summary>다른 세션과 대화 (결정 "앱 단계만" · "보낼 때마다 카드"): 켠 앱 방만 ListAgents · SendMessage, SendMessage는 ask 규칙.</summary>
    [Fact]
    public void Peers_OnlyAppLevel_SendMessageAsked()
    {
        var on = ClaudeArgs.Build(Spec(PermissionLevel.App) with { Peers = true }, Models).ToList();
        var tools = on[on.IndexOf("--tools") + 1].Split(',');
        Assert.Contains("ListAgents", tools);
        Assert.Contains("SendMessage", tools);
        Assert.Contains("\"SendMessage\"", on[on.IndexOf("--settings") + 1]);
        var off = ClaudeArgs.Build(Spec(PermissionLevel.App), Models).ToList();
        Assert.DoesNotContain("SendMessage", off[off.IndexOf("--tools") + 1]);
        Assert.DoesNotContain("SendMessage", off[off.IndexOf("--settings") + 1]);
        foreach (var level in new[] { PermissionLevel.Read, PermissionLevel.Command })
            Assert.DoesNotContain(ClaudeArgs.Build(Spec(level) with { Peers = true }, Models), a => a.Contains("SendMessage", StringComparison.Ordinal));
    }

    /// <summary>받기 끄기 (결정 4): 다른 세션과 대화를 켠 앱 방만 받고, 그 밖은 crossSessionInbound refuse — 앱 단계는 --settings 하나 안에.</summary>
    [Fact]
    public void Inbound_RefusedUnlessAppPeers()
    {
        foreach (var level in new[] { PermissionLevel.Read, PermissionLevel.Command })
        {
            var args = ClaudeArgs.Build(Spec(level) with { Peers = true }, Models).ToList();
            Assert.Equal(ClaudeArgs.InboundRefuse, args[args.IndexOf("--settings") + 1]);
        }
        var appOff = ClaudeArgs.Build(Spec(PermissionLevel.App), Models).ToList();
        Assert.Single(appOff, a => a == "--settings");
        Assert.Contains("\"crossSessionInbound\":\"refuse\"", appOff[appOff.IndexOf("--settings") + 1]);
        var appOn = ClaudeArgs.Build(Spec(PermissionLevel.App) with { Peers = true }, Models).ToList();
        Assert.DoesNotContain("crossSessionInbound", appOn[appOn.IndexOf("--settings") + 1]);
    }

    /// <summary>Chrome 주소 도구 (security C1): Chrome을 켠 앱 방은 navigate · browser_batch를 ask 규칙으로 앱에 보낸다 (앱이 주소만 검사).</summary>
    [Fact]
    public void Chrome_AddressToolsAsked()
    {
        var on = ClaudeArgs.Build(Spec(PermissionLevel.App) with { Chrome = true }, Models).ToList();
        var settings = on[on.IndexOf("--settings") + 1];
        Assert.Contains(ClaudeArgs.ChromeNavigateTool, settings);
        Assert.Contains(ClaudeArgs.ChromeBatchTool, settings);
        Assert.DoesNotContain("claude-in-chrome", ClaudeArgs.AppSettings(Spec(PermissionLevel.App)));
    }

    /// <summary>방 규칙: Chrome · 다른 세션 안내는 켠 실행에만, 기본 브라우저가 있으면 그 deviceId로 select_browser.</summary>
    [Fact]
    public void Rules_ChromeAndPeers_OnlyWhenOn()
    {
        var off = RoomRules.For(PermissionLevel.App);
        Assert.DoesNotContain("claude-in-chrome", off);
        Assert.DoesNotContain("SendMessage", off);
        var chrome = RoomRules.For(PermissionLevel.App, chrome: true);
        Assert.Contains("mcp__claude-in-chrome__", chrome);
        Assert.Contains("list_connected_browsers", chrome);
        Assert.Contains("deviceId 7b91b95c-78b3-4fa0-9d98-d6614c4c470d", RoomRules.For(PermissionLevel.App, chrome: true, chromeBrowser: "7b91b95c-78b3-4fa0-9d98-d6614c4c470d"));
        var peers = RoomRules.For(PermissionLevel.App, peers: true);
        Assert.Contains("SendMessage", peers);
        Assert.Contains("ListAgents", peers);
        Assert.Contains(RoomRules.PeerMessageRule, peers); // 받는 방만
        Assert.DoesNotContain(RoomRules.PeerMessageRule, off);
    }

    /// <summary>앱 단계: auto로 돌되 카드를 남길 도구는 ask 규칙으로 호스트에 보내고, 훅 · MCP 설정만 편집을 막는다.</summary>
    [Fact]
    public void App_AutoMode_KeepsCardsByAskRules_AndGuardsHooks()
    {
        var args = ClaudeArgs.Build(Spec(PermissionLevel.App) with { ExtraMcpServers = ["unity"], ProtectedWorkspaces = [@"F:\AI\Other"] }, Models).ToList();
        Assert.Equal("auto", args[args.IndexOf("--permission-mode") + 1]);
        var tools = args[args.IndexOf("--tools") + 1].Split(',');
        Assert.Contains("Bash", tools);
        Assert.Contains("Skill", tools);
        Assert.Contains("Agent", tools);

        var ask = args[args.IndexOf("--settings") + 1];
        foreach (var tool in new[] { "mcp__hb-orchestration__run_mode", "mcp__hb-chat__terminal_start", "mcp__hb-chat__browser_open", "WebFetch", "\"mcp__unity\"" })
            Assert.Contains(tool, ask);

        var denied = args.Skip(args.IndexOf("--disallowedTools") + 1).TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();
        foreach (var rule in new[] { "Edit(**/.claude/**)", "Edit(**/.mcp*.json)", "Edit(~/.claude/settings*.json)", "Edit(~/.claude.json)", "Edit(//f/AI/Other/.claude/**)", "Edit(//f/AI/Other/.mcp*.json)" })
            Assert.Contains(rule, denied);
        Assert.DoesNotContain(denied, r => r.Contains("HB_Chat", StringComparison.Ordinal) || r.Contains("CLAUDE.md", StringComparison.Ordinal) && !r.Contains("~/", StringComparison.Ordinal));
        Assert.DoesNotContain("Edit(~/.claude/**)", denied); // 메모리는 쓸 수 있어야 한다

        // run_mode가 카드로 가야 한다 — 서버 전체를 미리 허용하지 않는다
        var allowed = args.Skip(args.IndexOf("--allowedTools") + 1).TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();
        Assert.DoesNotContain("mcp__hb-orchestration", allowed);
        Assert.DoesNotContain(allowed, a => a.Contains("run_mode", StringComparison.Ordinal));

        Assert.Contains("--permission-mode | plan", Joined(ClaudeArgs.Build(Spec(PermissionLevel.App) with { Plan = true }, Models)));
        var command = ClaudeArgs.Build(Spec(PermissionLevel.Command), Models).ToList();
        Assert.Equal(ClaudeArgs.InboundRefuse, command[command.IndexOf("--settings") + 1]); // 명령 단계 --settings는 받기 끄기뿐 (ask 규칙 없음)
    }

    [Fact]
    public void Resume_UsesResumeAndKeepsRoomRules()
    {
        // 방 규칙은 매 말 넣는다 — 안 넣으면 대화가 압축된 뒤 규칙이 빠진다 (/self-review 0a3b1d5155 C2).
        var args = ClaudeArgs.Build(Spec(PermissionLevel.Read, resume: true), Models);
        Assert.Contains("--resume | " + Sid, Joined(args));
        Assert.DoesNotContain("--session-id", args);
        Assert.Contains("--append-system-prompt | 규칙", Joined(args));
    }

    [Fact]
    public void RejectsModelOutsideList() =>
        Assert.Throws<ArgumentException>(() => ClaudeArgs.Build(Spec(PermissionLevel.Read, model: "sonnet"), Models));

    [Fact]
    public void RejectsUnsafeModelEvenIfListed()
    {
        const string model = "opus --dangerously-skip-permissions";
        Assert.Throws<ArgumentException>(() => ClaudeArgs.Build(Spec(PermissionLevel.Read, model: model), [.. Models, model]));
    }

    [Fact]
    public void RejectsNonUuidSession() =>
        Assert.Throws<ArgumentException>(() => ClaudeArgs.Build(Spec(PermissionLevel.Read) with { SessionId = "../x" }, Models));

    [Fact]
    public void ReadAndCommandNeedMcpConfig()
    {
        Assert.Throws<ArgumentException>(() => ClaudeArgs.Build(Spec(PermissionLevel.Read, mcp: null), Models));
        Assert.Throws<ArgumentException>(() => ClaudeArgs.Build(Spec(PermissionLevel.Command, mcp: " "), Models));
    }

    [Fact]
    public void DangerousTextAnywhereThrows() =>
        Assert.Throws<InvalidOperationException>(() =>
            ClaudeArgs.Build(Spec(PermissionLevel.Read, mcp: "C:/bypass/mcp.json"), Models));
}
