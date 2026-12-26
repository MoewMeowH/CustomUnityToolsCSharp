using System.Diagnostics;
using System.Text;
using HB.Orchestration.Agents;
using HB.Orchestration.Agents.Providers;
using HB.Orchestration.Agents.Work;
using HB.Orchestration.Shared;
using Microsoft.Extensions.AI;

namespace HB.Orchestration.Tests;

/// <summary>작업 실행 인자(1) · 환경(2) · 이벤트 수집(10) · 시간 초과 · 자손(11) · Work↔작업 묶음 불일치(18).</summary>
public sealed class WorkCodexTests
{
    private static readonly CodexCliSettings Settings = new(@"C:\codex\codex.exe", "gpt-6.1-sol", TimeSpan.FromSeconds(780), Work: true);

    private static WorkExecSpec Spec(params WorkServer[] servers) => new(@"C:\room\sub", servers, new CodexEventCollector());

    private static WorkServer Server(string name, Dictionary<string, string>? env = null, int? startup = null) =>
        new(name, @"C:\tools\srv.exe", ["--root", "a \"b\""], env ?? [], startup);

    [Fact]
    public void Work_arguments_open_shell_in_sandbox_and_attach_servers_without_values()
    {
        var spec = Spec(Server("probe", new() { ["API_TOKEN"] = "secret-value" }, 30), Server("plain"));
        var args = CodexArguments.Work(Settings, ReasoningEffort.High, "역할 프롬프트", spec);
        var line = string.Join(" ", args);
        Assert.Equal("workspace-write", args[args.IndexOf("-s") + 1]);
        Assert.Equal(@"C:\room\sub", args[args.IndexOf("-C") + 1]);
        Assert.Contains("sandbox_workspace_write.network_access=false", args);
        Assert.Contains("project_doc_max_bytes=0", args); // 방의 AGENTS.md(지휘자 규칙 사본 등)를 읽지 않게
        Assert.DoesNotContain("exclude_tmpdir_env_var", line);
        Assert.DoesNotContain("exclude_slash_tmp", line);
        Assert.DoesNotContain("features.shell_tool=false", line);
        Assert.DoesNotContain("hb_evidence", line);
        Assert.DoesNotContain("read-only", line);
        Assert.Contains("mcp_servers.probe.command=\"C:\\\\tools\\\\srv.exe\"", args);
        Assert.Contains("mcp_servers.probe.args=[\"--root\",\"a \\\"b\\\"\"]", args);
        Assert.Contains("mcp_servers.probe.required=true", args);
        Assert.Contains("mcp_servers.probe.default_tools_approval_mode=\"approve\"", args);
        Assert.Contains("mcp_servers.probe.startup_timeout_sec=30", args);
        Assert.Contains("mcp_servers.probe.env_vars=[\"API_TOKEN\"]", args);
        Assert.Contains("mcp_servers.plain.required=true", args);
        Assert.DoesNotContain("mcp_servers.plain.env_vars", line);
        Assert.Contains("shell_environment_policy.exclude=[\"API_TOKEN\"]", args);
        Assert.DoesNotContain("secret-value", line);
        Assert.Contains("--ephemeral", args);
        Assert.Contains("--ignore-user-config", args);
        Assert.Contains("--no-subagents", args);
        Assert.Contains("skills.include_instructions=false", args);
        Assert.Contains("skills.bundled.enabled=false", args);
        Assert.DoesNotContain("skills.config", line);
        Assert.Contains("skills.config=[{name=\"pdf\",enabled=false}]", CodexArguments.Work(Settings, null, "", Spec(), skillRules: ["{name=\"pdf\",enabled=false}"]));
        Assert.Contains("--skip-git-repo-check", args);
        Assert.Equal("-", args[^1]);

        var none = CodexArguments.Work(Settings, null, "", Spec());
        Assert.DoesNotContain(none, a => a.StartsWith("mcp_servers.", StringComparison.Ordinal) || a.StartsWith("shell_environment_policy", StringComparison.Ordinal));
    }

    [Fact]
    public void Work_environment_is_allow_list_plus_server_values()
    {
        var spec = Spec(Server("probe", new() { ["API_TOKEN"] = "v1" }), Server("other", new() { ["OTHER_KEY"] = "v2" }));
        var env = CodexArguments.WorkEnvironment(spec, ["PATH", "AWS_SECRET_ACCESS_KEY", "OPENAI_API_KEY", "TEMP"]);
        Assert.Null(env["AWS_SECRET_ACCESS_KEY"]);
        Assert.Null(env["OPENAI_API_KEY"]);
        Assert.False(env.ContainsKey("PATH"));          // 지우지 않음 = 그대로
        Assert.Equal("v1", env["API_TOKEN"]);
        Assert.Equal("v2", env["OTHER_KEY"]);
    }

    [Fact]
    public async Task Long_command_line_is_refused_before_start_and_spec_must_match_agent()
    {
        var started = false;
        var client = new CodexCliChatClient(Settings, (_, _, _) => throw new InvalidOperationException(), null,
            (_, _, _, _) => { started = true; return Task.FromResult(new CliProcessResult(0, "", "")); });
        var spec = new WorkExecSpec(Path.GetTempPath(), [], new CodexEventCollector());
        var options = new ChatOptions { Instructions = new string('가', 31_000), AdditionalProperties = new() { [CodexCliChatClient.WorkSpecKey] = spec } };
        var tooLong = await Assert.ThrowsAsync<CliException>(() => client.GetResponseAsync([new ChatMessage(ChatRole.User, "x")], options));
        Assert.Contains("명령줄", tooLong.Message);
        Assert.False(started);

        var noSpec = await Assert.ThrowsAsync<CliException>(() => client.GetResponseAsync([new ChatMessage(ChatRole.User, "x")],
            new ChatOptions { AdditionalProperties = new() { [CodexCliChatClient.WorkFolderKey] = Path.GetTempPath() } }));
        Assert.Contains("작업 에이전트(Work)", noSpec.Message);

        var plain = new CodexCliChatClient(Settings with { Work = false }, (_, _, _) => throw new InvalidOperationException());
        var specOnPlain = await Assert.ThrowsAsync<CliException>(() => plain.GetResponseAsync([new ChatMessage(ChatRole.User, "x")],
            new ChatOptions { AdditionalProperties = new() { [CodexCliChatClient.WorkSpecKey] = spec } }));
        Assert.Contains("Work=true", specOnPlain.Message);
    }

    [Fact]
    public async Task Work_response_comes_from_collector()
    {
        var client = new CodexCliChatClient(Settings, (_, _, _) => throw new InvalidOperationException(), null, (inv, events, _, _) =>
        {
            Assert.Equal("프롬프트", inv.Stdin);
            Assert.Contains($"skills.config=[{Path.GetTempPath()}]", inv.Arguments); // 작업 폴더의 스킬까지 찾는다
            events.OnLine("""{"type":"item.completed","item":{"type":"agent_message","text":"## 한 일\n고침"}}""");
            events.OnLine("""{"type":"turn.completed","usage":{"input_tokens":10,"cached_input_tokens":2,"output_tokens":3}}""");
            events.ProcessTreeEnded = true;
            return Task.FromResult(new CliProcessResult(0, "", ""));
        }, workdir => [workdir!]);
        var spec = new WorkExecSpec(Path.GetTempPath(), [], new CodexEventCollector());
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "프롬프트")],
            new ChatOptions { AdditionalProperties = new() { [CodexCliChatClient.WorkSpecKey] = spec } });
        Assert.Equal("## 한 일\n고침", response.Text);
        Assert.Equal(10, response.Usage!.InputTokenCount);
    }

    [Fact]
    public async Task Collector_keeps_answer_usage_and_caps_records_through_huge_lines()
    {
        var sb = new StringBuilder();
        sb.Append("{\"type\":\"thread.started\",\"thread_id\":\"t1\"}\n");
        sb.Append("{\"type\":\"item.completed\",\"item\":{\"type\":\"command_execution\",\"command\":\"x\",\"aggregated_output\":\"").Append('a', 10 * 1024 * 1024).Append("\",\"exit_code\":0}}\n");
        for (var i = 0; i < 3000; i++)
            sb.Append("{\"type\":\"item.completed\",\"item\":{\"type\":\"command_execution\",\"command\":\"cmd ").Append(i).Append("\",\"exit_code\":").Append(i % 2).Append("}}\n");
        for (var i = 0; i < 100; i++)
            sb.Append("{\"type\":\"item.completed\",\"item\":{\"type\":\"mcp_tool_call\",\"server\":\"probe\",\"tool\":\"write\",\"status\":\"completed\"}}\n");
        sb.Append("{\"type\":\"item.completed\",\"item\":{\"type\":\"file_change\",\"changes\":[{\"path\":\"a.cs\",\"kind\":\"update\"},{\"path\":\"b.cs\",\"kind\":\"add\"}]}}\n");
        sb.Append("{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"done\"}}\n");
        sb.Append("{\"type\":\"turn.completed\",\"usage\":{\"input_tokens\":5}}\n");
        sb.Append("{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_mes");   // 잘린 마지막 줄
        var events = new CodexEventCollector();
        using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(sb.ToString())));
        await CodexCliProcess.PumpLines(reader, events);
        var calls = events.Snapshot();
        Assert.Equal("t1", calls.ThreadId);
        Assert.Equal("done", calls.Answer);
        Assert.NotNull(calls.Usage);
        Assert.Equal(1, calls.OversizedLines);                 // 10MB 줄은 버림
        Assert.Equal(3001, calls.CommandCount);                // 버린 줄도 앞부분으로 개수에 넣는다
        Assert.Equal(1500, calls.CommandFailures);
        Assert.Equal(CodexEventCollector.MaxRecordedCommands, calls.Commands.Count);
        Assert.Equal(new WorkCommand("x", null, "기록 줄이 커서 결과를 버림"), calls.Commands[0]);
        Assert.Equal(100, calls.McpCallCount);
        Assert.Equal(CodexEventCollector.MaxRecordedMcpCalls, calls.McpCalls.Count);
        Assert.Equal(2, calls.FileChangeCount);
        Assert.Equal(1, calls.UnparsedLines);
        Assert.True(calls.Truncated);
    }

    /// <summary>가짜 codex: powershell이 이벤트를 찍고 손자를 띄운 뒤 (멈추거나 끝난다).</summary>
    private static CliInvocation FakeCodex(string tail) => new("powershell.exe",
        ["-NoProfile", "-Command",
         "Write-Output '{\"type\":\"thread.started\",\"thread_id\":\"fake\"}'; " +
         "Start-Process powershell -ArgumentList '-NoProfile','-Command','Start-Sleep 120' -WindowStyle Hidden; " +
         "Write-Output '{\"type\":\"item.completed\",\"item\":{\"type\":\"command_execution\",\"command\":\"Start-Process\",\"exit_code\":0}}'; " + tail],
        Path.GetTempPath(), new Dictionary<string, string?>(), "");

    [Fact]
    public async Task Timeout_terminates_descendants_and_keeps_partial_records()
    {
        var events = new CodexEventCollector();
        var watch = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<CliException>(() => CodexCliProcess.RunWorkAsync(FakeCodex("Start-Sleep 120"), events, TimeSpan.FromSeconds(6), CancellationToken.None));
        Assert.Equal(ErrorKind.Timeout, ex.Kind);
        Assert.True(events.ProcessTreeEnded);
        Assert.Equal("fake", events.Snapshot().ThreadId);
        Assert.Equal(1, events.Snapshot().CommandCount);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(40));
    }

    [Fact]
    public async Task Normal_exit_terminates_left_grandchild()
    {
        var events = new CodexEventCollector();
        var result = await CodexCliProcess.RunWorkAsync(FakeCodex("exit 0"), events, TimeSpan.FromSeconds(60), CancellationToken.None);
        Assert.Equal(0, result.ExitCode);
        Assert.True(events.ProcessTreeEnded);
    }

    [Fact]
    public async Task Cancel_still_checks_tree()
    {
        var events = new CodexEventCollector();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CodexCliProcess.RunWorkAsync(FakeCodex("Start-Sleep 120"), events, TimeSpan.FromSeconds(60), cts.Token));
        Assert.True(events.ProcessTreeEnded);
    }
}
