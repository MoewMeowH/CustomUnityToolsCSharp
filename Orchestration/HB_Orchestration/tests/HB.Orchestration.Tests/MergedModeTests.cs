using HB.Orchestration.Agents;
using HB.Orchestration.Shared;
using HB.Orchestration.Tests.Fakes;

namespace HB.Orchestration.Tests;

/// <summary>한 모드로 합친 리뷰 · 검토형 모드: 종류(kind) · 둘째 검토자(second) · 합치기 전 이름.</summary>
public sealed class MergedModeTests
{
    internal const string Modes = """
        {
          "Roles": {
            "Reviewer":     { "Prompt": "결함 역할", "Output": "findings" },
            "PerfReviewer": { "Prompt": "성능 역할", "Output": "findings" },
            "SubSelf":      { "Prompt": "검토 역할" },
            "SubPerf":      { "Prompt": "검토 성능 역할" }
          },
          "Modes": {
            "review_main": {
              "Flow": "Concurrent",
              "Kinds": { "code": "Reviewer", "perf": "PerfReviewer" },
              "Steps": [ { "Role": "Reviewer", "Agent": "a1" }, { "Role": "Reviewer", "Agent": "a2", "Second": true } ]
            },
            "sub_main": {
              "RequireContext": true,
              "Kinds": { "self": "SubSelf", "perf": "SubPerf" },
              "Steps": [ { "Role": "SubSelf", "Agent": "a1" } ]
            },
            "plain": { "Steps": [ { "Role": "Reviewer", "Agent": "a1" } ] }
          }
        }
        """;

    private const string NeedsInfo = """{"findings":[],"needsInfo":[{"what":"호출부","path":"a.cs","symbol":null,"why":"순서"}]}""";
    private const string NoFindings = """{"findings":[],"needsInfo":[]}""";

    private static ModeRunnerHarness Harness(string? modes = null) => new(modes ?? Modes, withFallbackAgent: true);

    private static Task<string> Run(ModeRunnerHarness h, string mode, string? kind = null, bool second = false,
        IReadOnlyList<string>? agents = null, IReadOnlyList<ContextRange>? context = null) =>
        h.Runner.RunText(mode, "요청", null, agents, context, null, ModeRunnerHarness.DefaultReason, null, CancellationToken.None, kind: kind, second: second);

    private static string RunId(string result) => result.Split('\n')[0]["runId: ".Length..].Trim();

    [Theory]
    [InlineData(null, false, "Reviewer")]
    [InlineData(" ", false, "Reviewer")]
    [InlineData("code", false, "Reviewer")]
    [InlineData("PERF", false, "PerfReviewer")]
    [InlineData(null, true, "Reviewer")]
    [InlineData("perf", true, "PerfReviewer")]
    public async Task Kind_picks_the_role_and_second_adds_the_other_reviewer(string? kind, bool second, string role)
    {
        using var h = Harness();

        var result = await Run(h, "review_main", kind, second);

        Assert.StartsWith("runId: ", result);
        Assert.DoesNotContain("합쳐져", result);
        Assert.Equal((1, second ? 1 : 0), (h.Client.Calls, h.FallbackClient.Calls));
        Assert.All(h.Records(), r => Assert.Equal(("review_main", role), (r.Mode, r.Role)));
        Assert.Equal(second ? ["a1", "a2"] : ["a1"], h.Records().Select(r => r.Agent!).Order());
    }

    [Theory]
    [InlineData("plain", "perf", false, "종류(kind)를 받지 않는")]
    [InlineData("plain", null, true, "둘째 검토자(second)가 없는")]
    [InlineData("review_main", "speed", false, "쓸 수 있는 종류: code · perf")]
    [InlineData("sub_main", null, true, "둘째 검토자(second)가 없는")]
    [InlineData("perf_high", "perf", false, "review_main (kind=perf, second=true)")]
    [InlineData("review_high", null, true, "review_main (second=true)")]
    public async Task Arguments_the_mode_does_not_take_are_rejected_before_any_call(string mode, string? kind, bool second, string message)
    {
        using var h = Harness();

        var result = await Run(h, mode, kind, second);

        Assert.StartsWith($"[모드 '{mode}']", result);
        Assert.Contains(message, result);
        Assert.Equal((0, 0), (h.Client.Calls, h.FallbackClient.Calls));
        Assert.Empty(h.Records());
    }

    [Theory]
    [InlineData("review_high", "Reviewer", 2)]
    [InlineData("perf_main", "PerfReviewer", 1)]
    [InlineData("PERF_HIGH", "PerfReviewer", 2)]
    public async Task Name_from_before_the_merge_runs_the_same_reviewers_and_says_the_new_call(string old, string role, int steps)
    {
        using var h = Harness();

        var result = await Run(h, old);

        Assert.Contains($"('{old}'은(는) {ModeNames.Merged[old].HowToCall}로 합쳐져 그대로 실행했습니다.", result);
        Assert.Equal(steps, h.Records().Count);
        Assert.All(h.Records(), r => Assert.Equal(("review_main", role), (r.Mode, r.Role)));
    }

    [Fact]
    public async Task Name_from_before_the_merge_still_in_modes_json_runs_as_written()
    {
        using var h = Harness("""
            { "Roles": { "Old": { "Prompt": "옛 역할" }, "New": { "Prompt": "새 역할" } },
              "Modes": { "perf_main": { "Steps": [ { "Role": "Old", "Agent": "a1" } ] },
                         "review_main": { "Kinds": { "perf": "New" }, "Steps": [ { "Role": "New", "Agent": "a1" } ] } } }
            """);

        var result = await Run(h, "perf_main");

        Assert.DoesNotContain("합쳐져", result);
        Assert.Equal(("perf_main", "Old"), (Assert.Single(h.Records()).Mode, h.Records()[0].Role));
    }

    [Theory]
    [InlineData("perf_main", """{ "Steps": [ { "Role": "R", "Agent": "a1" } ] }""")]                                      // 종류를 받지 않는 판
    [InlineData("perf_main", """{ "Kinds": { "code": "R" }, "Steps": [ { "Role": "R", "Agent": "a1" } ] }""")]            // 그 종류가 없는 판
    [InlineData("review_high", """{ "Steps": [ { "Role": "R", "Agent": "a1" } ] }""")]                                    // 둘째 검토자가 없는 판
    public async Task Name_from_before_the_merge_points_at_the_old_modes_json_instead_of_arguments_the_caller_never_gave(string old, string reviewMain)
    {
        using var h = Harness($$"""{ "Roles": { "R": { "Prompt": "역할" } }, "Modes": { "review_main": {{reviewMain}} } }""");

        var result = await Run(h, old);

        Assert.StartsWith($"[모드 '{old}']", result);
        Assert.Contains("HB_Orchestration.bat modes", result);
        Assert.DoesNotContain("없이 다시 호출", result);
        Assert.Equal(0, h.Client.Calls);
    }

    [Theory]
    [InlineData("Concurrent", """{ "Role": "R", "Agent": "a2", "Second": true }, { "Role": "R", "Agent": "a1" }""")]
    [InlineData("Sequential", """{ "Role": "R", "Agent": "a1" }, { "Role": "R", "Agent": "a2", "Second": true }, { "Role": "R", "Agent": "a1" }""")]
    [InlineData("Concurrent", """{ "Role": "R", "Agent": "a1", "Second": true }""")]
    public async Task Second_step_before_an_ordinary_step_is_a_config_error(string flow, string steps)
    {
        using var h = Harness($$"""{ "Roles": { "R": { "Prompt": "역할" } }, "Modes": { "m": { "Flow": "{{flow}}", "Steps": [ {{steps}} ] } } }""");

        foreach (var second in new[] { false, true })
            Assert.Contains("Second", await Run(h, "m", second: second));
        Assert.Contains("(설정 오류: ", h.Runner.Listing.Describe());
        Assert.Equal((0, 0), (h.Client.Calls, h.FallbackClient.Calls));
    }

    [Theory]
    [InlineData("panel", "지금은 review_main (second=true)입니다")]   // 이름이 바뀐 뒤 다시 합쳐짐
    [InlineData("parallel", "사용 가능: review_main")]               // 이름이 바뀐 뒤 없어짐
    public async Task Older_names_are_explained_with_what_exists_now(string old, string message)
    {
        using var h = Harness();

        var result = await Run(h, old);

        Assert.StartsWith($"[알 수 없는 모드 '{old}']", result);
        Assert.Contains(message, result);
        Assert.DoesNotContain("parallel_main", result);
        Assert.Equal(0, h.Client.Calls);
    }

    [Fact]
    public async Task Star_swap_counts_only_the_steps_that_run()
    {
        using var h = Harness();

        Assert.StartsWith("runId: ", await Run(h, "review_main", agents: ["*=a2"]));
        Assert.Equal((0, 1), (h.Client.Calls, h.FallbackClient.Calls));

        // 둘째 검토자까지 돌면 서로 다른 두 에이전트를 비교하는 실행이라 '*'로 하나로 만들지 않는다
        Assert.Contains("'*=…'은 단계마다 다른 에이전트(2개)", await Run(h, "review_main", second: true, agents: ["*=a2"]));
        Assert.Equal((0, 1), (h.Client.Calls, h.FallbackClient.Calls));
    }

    [Theory]
    [InlineData("perf", false, 1)]
    [InlineData("perf", true, 2)]
    public async Task Follow_up_asks_the_same_role_again_without_kind_or_second(string kind, bool second, int step)
    {
        using var h = Harness();
        h.Client.Script = [ScriptedChatClient.Reply(NeedsInfo), ScriptedChatClient.Reply(NoFindings)];
        h.FallbackClient.Script = [ScriptedChatClient.Reply(NeedsInfo), ScriptedChatClient.Reply(NoFindings)];
        var runId = RunId(await Run(h, "review_main", kind, second));

        var result = await h.Runner.FollowUp.RunAsync("review_main", new FollowUpRequest(runId, step, [$"{step}-N1"]), "보충", null, null, "자료 보충", CancellationToken.None);

        Assert.StartsWith($"runId: {runId}", result);
        var asked = h.Records().Single(r => r.FollowUpOf is not null);
        Assert.Equal(("review_main", "PerfReviewer", step == 1 ? "a1" : "a2", step), (asked.Mode, asked.Role, asked.Agent, asked.FollowUpOf));
    }

    [Theory]
    [InlineData("perf_high")]
    [InlineData("review_main")]
    public async Task Follow_up_continues_a_run_recorded_under_the_old_name(string calledAs)
    {
        using var h = Harness();
        h.Client.Script = [ScriptedChatClient.Reply(NeedsInfo), ScriptedChatClient.Reply(NoFindings)];
        var runId = RunId(await Run(h, "review_main", "perf"));
        File.WriteAllText(h.LogPath, File.ReadAllText(h.LogPath).Replace("review_main", "perf_high"));
        Assert.Equal("perf_high", Assert.Single(h.Records()).Mode);

        var result = await h.Runner.FollowUp.RunAsync(calledAs, new FollowUpRequest(runId, 1, ["1-N1"]), "보충", null, null, "자료 보충", CancellationToken.None);

        Assert.StartsWith($"runId: {runId}", result);
        Assert.Equal("PerfReviewer", h.Records().Single(r => r.FollowUpOf is not null).Role);
    }

    [Theory]
    [InlineData("sub_main", true)]
    [InlineData("sub_perf", true)]
    [InlineData("plain", false)]
    public async Task Read_files_list_is_checked_where_context_is_required(string mode, bool checks)
    {
        using var h = Harness();
        h.Client.Script = [ScriptedChatClient.Reply("## 지적\n- 없음\n\n## 읽은 파일\n- C:/Windows/x.cs\n")];
        var name = $"merged_{Guid.NewGuid():N}.cs";
        File.WriteAllText(Path.Combine(Environment.CurrentDirectory, name), "x\n");
        try
        {
            var result = await Run(h, mode, context: [new ContextRange(name, 1, 1)]);

            Assert.Equal(checks, result.Contains("작업 폴더 기준 상대 경로가 아닌 줄 1개"));
        }
        finally
        {
            File.Delete(Path.Combine(Environment.CurrentDirectory, name));
        }
    }

    [Fact]
    public void Listing_shows_kinds_and_the_second_reviewer()
    {
        using var h = Harness();

        var line = h.Runner.Listing.Describe().Split('\n').Single(l => l.Contains("review_main"));

        Assert.Contains("[kind: code · perf]", line);
        Assert.Contains("(second=true일 때만)", line);
    }

    [Fact]
    public void Template_resolves_every_merged_name_and_every_kind()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "HB.Orchestration.Mcp", "modes.json"));
        using var h = Harness(File.ReadAllText(path));
        var expected = new Dictionary<string, (string Mode, string Role, int Steps)>
        {
            ["review_high"] = ("review_main", "Reviewer", 2), ["perf_main"] = ("review_main", "PerfReviewer", 1), ["perf_high"] = ("review_main", "PerfReviewer", 2),
            ["sub_self"] = ("sub_main", "SubSelf", 1), ["sub_perf"] = ("sub_main", "SubPerf", 1),
            ["sub_security"] = ("sub_main", "SubSecurity", 1), ["sub_direction"] = ("sub_main", "SubDirection", 1),
        };
        Assert.Equal(expected.Keys.Order(), ModeNames.Merged.Keys.Order());
        foreach (var (old, want) in expected)
        {
            var (found, error) = h.Planner.Find(old);
            Assert.Null(error);
            Assert.Equal((want.Mode, want.Steps), (found!.Name, found.Mode.Steps.Count));
            Assert.All(found.Mode.Steps, s => Assert.Equal(want.Role, s.Role));
        }

        var file = h.Planner.Find("review_main").Found!.Loaded.File;
        foreach (var (name, mode) in file.Modes)
        {
            foreach (var kind in mode.Kinds?.Keys.ToList() ?? [])
            {
                var (found, error) = h.Planner.Find(name, kind);
                Assert.Null(error);
                Assert.All(found!.Mode.Steps, s => Assert.True(s.Role == "Reviewer" || file.Roles.ContainsKey(s.Role), $"{name} {kind}: {s.Role}"));
            }
            // 둘째 검토자는 끝에 — 앞에 있으면 부르지 않을 때 뒤 단계 번호가 밀린다
            Assert.Equal(mode.Steps.OrderBy(s => s.Second).Select(s => s.Agent), mode.Steps.Select(s => s.Agent));
        }
    }
}
