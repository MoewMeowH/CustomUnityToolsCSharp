using System.Text.Json;
using System.Text.Json.Nodes;
using HB.Chat;

namespace HB.Chat.Tests;

/// <summary>같은 도구 · 같은 오류 연속 실패 세기 (CodePet test/chat-repeat-failure.test.js 경우를 옮김 + 범위 · 거절 · 턴).</summary>
public sealed class RepeatFailuresTests
{
    private static string Key(string json) => RepeatFailures.Fingerprint(JsonDocument.Parse(json).RootElement);

    private static readonly string Nope = Key("""{"command":"nope"}""");

    /// <summary>호출 하나 + 결과 하나.</summary>
    private static RepeatHit? Fail(RepeatFailures r, string id, string error = "not found", string? key = null, string? scope = null, int? exit = null)
    {
        r.Called(scope, id, "Bash", "nope", key ?? Nope);
        return r.Result(id, true, error, exit);
    }

    [Fact]
    public void ThirdSameFailure_AlertsOnce()
    {
        var r = new RepeatFailures();
        Assert.Null(Fail(r, "1"));
        Assert.Null(Fail(r, "2"));
        Assert.Equal(new RepeatHit(null, "Bash", "nope"), Fail(r, "3"));
        Assert.Null(Fail(r, "4"));
        Assert.Null(Fail(r, "5"));
    }

    [Fact]
    public void SuccessBetween_Resets()
    {
        var r = new RepeatFailures();
        Fail(r, "1");
        Fail(r, "2");
        r.Called(null, "ok", "Read", "a.txt", Key("""{"file_path":"a"}"""));
        Assert.Null(r.Result("ok", false, "contents"));
        Assert.Null(Fail(r, "3"));
        Assert.Null(Fail(r, "4"));
        Assert.NotNull(Fail(r, "5"));
    }

    [Fact]
    public void DifferentInputOrError_Resets()
    {
        var r = new RepeatFailures();
        Fail(r, "1");
        Fail(r, "2");
        Assert.Null(Fail(r, "3", key: Key("""{"command":"other"}""")));
        Fail(r, "4");
        Assert.Null(Fail(r, "5", error: "permission denied"));
        Assert.Null(Fail(r, "6"));
    }

    [Fact]
    public void SameResultTwice_CountsOnce_UnknownCallIgnored()
    {
        var r = new RepeatFailures();
        Fail(r, "1");
        Assert.Null(r.Result("1", true, "not found"));
        Assert.Null(r.Result("1", true, "not found"));
        Assert.Null(r.Result("ghost", true, "not found")); // 호출을 못 본 결과
        Fail(r, "2");
        Assert.NotNull(Fail(r, "3"));
    }

    [Fact]
    public void EmptyError_IsUncountable_AndResets_ButExitCodeCounts()
    {
        var r = new RepeatFailures();
        Fail(r, "1");
        Fail(r, "2");
        Assert.Null(Fail(r, "3", error: "  "));
        Fail(r, "4");
        Fail(r, "5");
        Assert.NotNull(Fail(r, "6"));

        var codes = new RepeatFailures();
        Fail(codes, "a", error: "", exit: 2);
        Fail(codes, "b", error: "", exit: 2);
        Assert.NotNull(Fail(codes, "c", error: "", exit: 2)); // 오류 글이 없어도 종료 코드가 있으면 센다
    }

    [Fact]
    public void TimestampsAndDurations_AreNormalized()
    {
        Assert.Equal("failed at <time> after <duration> x", RepeatFailures.Normalize("failed at 2026-12-14T13:28:53.562Z  after 12ms\n x"));
        var r = new RepeatFailures();
        Fail(r, "1", error: "timeout after 1.5s at 2026-12-14 10:00:00");
        Fail(r, "2", error: "timeout after 30s at 2026-12-14 10:00:09");
        Assert.NotNull(Fail(r, "3", error: "timeout  after 7 s at 2026-12-14T10:01:00+09:00"));
    }

    [Fact]
    public void Fingerprint_IgnoresKeyOrder()
    {
        Assert.Equal(Key("""{"a":1,"b":{"y":[1,2],"x":"s"}}"""), Key("""{"b":{"x":"s","y":[1,2]},"a":1}"""));
        Assert.NotEqual(Key("""{"a":[1,2]}"""), Key("""{"a":[2,1]}"""));
    }

    [Fact]
    public void Scopes_CountSeparately_AndDoNotBreakEachOther()
    {
        var r = new RepeatFailures();
        Fail(r, "m1");
        Fail(r, "s1", scope: "agent1");
        Fail(r, "m2");
        Fail(r, "s2", scope: "agent1");
        Assert.Equal(new RepeatHit(null, "Bash", "nope"), Fail(r, "m3"));
        Assert.Equal(new RepeatHit("agent1", "Bash", "nope"), Fail(r, "s3", scope: "agent1"));

        // 빈 id 서브에이전트도 메인과 섞이지 않는다
        var empty = new RepeatFailures();
        Fail(empty, "m1");
        Fail(empty, "s1", scope: "");
        Fail(empty, "m2");
        Assert.Equal(new RepeatHit(null, "Bash", "nope"), Fail(empty, "m3"));
    }

    [Fact]
    public void DeniedCall_IsSkipped_WithoutReset()
    {
        var r = new RepeatFailures();
        Fail(r, "1");
        Fail(r, "2");
        r.Called(null, "d", "Bash", "rm x", Key("""{"command":"rm x"}"""));
        r.Skip("d");
        Assert.Null(r.Result("d", true, "denied"));
        Assert.NotNull(Fail(r, "3"));
    }

    [Fact]
    public void Reset_ClearsStreakAndAlert()
    {
        var r = new RepeatFailures();
        Fail(r, "1");
        Fail(r, "2");
        Assert.NotNull(Fail(r, "3"));
        r.Reset();
        Fail(r, "4");
        Fail(r, "5");
        Assert.NotNull(Fail(r, "6")); // 새 턴에는 다시 알린다
    }

    /// <summary>Codex app-server 항목 (codex 0.177.4 형식): 실패 상태 · 0 아닌 종료 코드 · 종료 코드 없음 + failed, declined는 건너뜀.</summary>
    [Fact]
    public void CodexItems_CommandAndMcp()
    {
        static JsonObject Cmd(string id, string status, int? exit, string output = "boom") => new()
        {
            ["type"] = "commandExecution", ["id"] = id, ["command"] = "dotnet test", ["status"] = status, ["exitCode"] = exit, ["aggregatedOutput"] = output,
        };
        var r = new RepeatFailures();
        Assert.Null(r.CodexItem(Cmd("1", "completed", 1), "Shell", "dotnet test"));
        Assert.Null(r.CodexItem(Cmd("d", "declined", null), "Shell", "dotnet test")); // 거절 — 끊지 않음
        Assert.Null(r.CodexItem(Cmd("2", "failed", 1), "Shell", "dotnet test"));
        Assert.Equal(new RepeatHit(null, "Shell", "dotnet test"), r.CodexItem(Cmd("3", "failed", 1), "Shell", "dotnet test"));

        var ok = new RepeatFailures();
        ok.CodexItem(Cmd("1", "failed", 1), "Shell", null);
        ok.CodexItem(Cmd("2", "completed", 0, "fine"), "Shell", null); // 성공이 끼면 비움
        ok.CodexItem(Cmd("3", "failed", 1), "Shell", null);
        Assert.Null(ok.CodexItem(Cmd("4", "failed", 1), "Shell", null));

        static JsonObject Mcp(string id) => new()
        {
            ["type"] = "mcpToolCall", ["id"] = id, ["server"] = "s", ["tool"] = "t", ["status"] = "failed",
            ["arguments"] = new JsonObject { ["b"] = 1, ["a"] = 2 }, ["error"] = new JsonObject { ["message"] = "bad 5ms" },
        };
        var mcp = new RepeatFailures();
        mcp.CodexItem(Mcp("1"), "mcp__s__t", null);
        mcp.Declined("s", "t", new JsonObject { ["a"] = 2, ["b"] = 1 }); // 앱이 거절한 같은 호출 — 실패로 끝나도 세지도 끊지도 않음
        Assert.Null(mcp.CodexItem(Mcp("d"), "mcp__s__t", null));
        mcp.CodexItem(Mcp("2"), "mcp__s__t", null);
        Assert.NotNull(mcp.CodexItem(Mcp("3"), "mcp__s__t", null));

        // 파일 고침 성공은 연속을 끊는다, 실패로 끝난 파일 고침은 끊지 않는다
        static JsonObject Patch(string status) => new() { ["type"] = "fileChange", ["id"] = "p" + status, ["status"] = status };
        var patch = new RepeatFailures();
        patch.CodexItem(Cmd("1", "failed", 1), "Shell", null);
        patch.CodexItem(Cmd("2", "failed", 1), "Shell", null);
        Assert.Null(patch.CodexItem(Patch("failed"), "Edit", null));
        Assert.NotNull(patch.CodexItem(Cmd("3", "failed", 1), "Shell", null));
        var fixedIt = new RepeatFailures();
        fixedIt.CodexItem(Cmd("1", "failed", 1), "Shell", null);
        fixedIt.CodexItem(Cmd("2", "failed", 1), "Shell", null);
        Assert.Null(fixedIt.CodexItem(Patch("completed"), "Edit", null));
        Assert.Null(fixedIt.CodexItem(Cmd("3", "failed", 1), "Shell", null));
    }

    /// <summary>tool_result is_error · 글(문자열 / text 조각) · 서브에이전트 결과 · 입력 지문.</summary>
    [Fact]
    public void Parser_ReadsResultsAndInputKey()
    {
        var main = Assert.IsType<ToolImagesEvent>(StreamParser.Parse(
            """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"a","is_error":true,"content":"Exit code 1"},{"type":"tool_result","tool_use_id":"b","content":[{"type":"text","text":"x"},{"type":"text","text":"y"}]}]}}"""));
        Assert.Equal([new ToolResult("a", true, "Exit code 1"), new ToolResult("b", false, null)], main.Results); // 성공 결과 글은 읽지 않는다

        // 이모지 가운데서 잘린 글(짝 없는 서로게이트): 글만 버리고 결과 id는 남는다
        var cut = Assert.IsType<ToolImagesEvent>(StreamParser.Parse(
            """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"a","content":"x\ud83d"},{"type":"tool_result","tool_use_id":"b","is_error":true,"content":"x\ud83d"}]}}"""));
        Assert.Equal([new ToolResult("a", false, null), new ToolResult("b", true, null)], cut.Results);

        var sub = Assert.IsType<SubagentResultsEvent>(StreamParser.Parse(
            """{"type":"user","parent_tool_use_id":"toolu_p","message":{"content":[{"type":"tool_result","tool_use_id":"s","is_error":true,"content":"no"}]}}"""));
        Assert.Equal(("toolu_p", new ToolResult("s", true, "no")), (sub.ParentId, Assert.Single(sub.Results)));
        // 빈 parent id도 서브에이전트 줄 (메인 그림 · 결과 이벤트가 아니다)
        Assert.Equal("", Assert.IsType<SubagentResultsEvent>(StreamParser.Parse(
            """{"type":"user","parent_tool_use_id":"","message":{"content":[{"type":"tool_result","tool_use_id":"s","content":"ok"}]}}""")).ParentId);

        static string? KeyOf(string name, string input) => Assert.IsType<UsageEvent>(StreamParser.Parse(
            $$$"""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t","name":"{{{name}}}","input":{{{input}}}}]}}""")).Tools[0].InputKey;
        Assert.NotNull(KeyOf("Bash", """{"command":"ls"}"""));
        // 셸 도구는 description이 달라도 같은 호출 (사용자 결정), 그 밖 도구는 입력 전체
        Assert.Equal(KeyOf("Bash", """{"command":"ls","description":"d"}"""), KeyOf("Bash", """{"description":"retry","command":"ls"}"""));
        Assert.Equal(KeyOf("PowerShell", """{"command":"ls","description":"d"}"""), KeyOf("PowerShell", """{"command":"ls"}"""));
        Assert.NotEqual(KeyOf("Bash", """{"command":"ls","timeout":1}"""), KeyOf("Bash", """{"command":"ls","timeout":2}"""));
        Assert.NotEqual(KeyOf("Grep", """{"pattern":"a","description":"x"}"""), KeyOf("Grep", """{"pattern":"a","description":"y"}"""));
    }

    [Fact]
    public void DeniedToolUseId_OnlyForDeny()
    {
        Assert.Equal("toolu_9", PermissionDecision.DeniedToolUseId(PermissionDecision.Deny("no"), """{"tool_name":"Bash","tool_use_id":"toolu_9"}"""));
        Assert.Null(PermissionDecision.DeniedToolUseId(PermissionDecision.Allow("{}"), """{"tool_name":"Bash","tool_use_id":"toolu_9"}"""));
        Assert.Null(PermissionDecision.DeniedToolUseId(PermissionDecision.Deny("no"), """{"tool_name":"Bash"}"""));
        Assert.Equal("toolu_9", PermissionDecision.ToolUseIdOf("""{"tool_use_id":"toolu_9"}"""));
        Assert.Null(PermissionDecision.ToolUseIdOf("not json"));
    }
}
