using System.Text.Json;
using HB.Orchestration.Agents;
using HB.Orchestration.Agents.Providers;
using HB.Orchestration.Tests.Fakes;
using Microsoft.Extensions.AI;

namespace HB.Orchestration.Tests;

/// <summary>작업 폴더 (<see cref="ReviewWorkFolder"/>) · 작업 폴더 단계의 모드 실행 · 한도 소진 뒤 쉬기. 실제 CLI는 부르지 않는다.</summary>
public sealed class ReviewWorkFolderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hb-orch-cli-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    // ── 작업 폴더 ────────────────────────────────────────────────────────

    private string Src(string relative, string content)
    {
        var path = Path.Combine(_dir, "repo", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void Work_folder_has_whole_files_and_focus_list()
    {
        Src("src/A.cs", "line1\nline2\nline3\n");
        Src("src/B.cs", "b");                                                             // 마지막 줄에 줄바꿈이 없어도 센다
        var baseDir = Path.Combine(_dir, "review_in");

        var (folder, focus, error) = ReviewWorkFolder.Create(baseDir,
            [new ContextRange("src/A.cs", 2, 2), new ContextRange("src/A.cs", 3, 3), new ContextRange("src\\B.cs", 1, 1)],
            new ContextOptions(), Path.Combine(_dir, "repo"));

        Assert.Null(error);
        Assert.Equal("line1\nline2\nline3\n", File.ReadAllText(Path.Combine(folder!, "src", "A.cs")));  // 범위가 아니라 파일 전체
        Assert.Equal("b", File.ReadAllText(Path.Combine(folder!, "src", "B.cs")));
        Assert.Contains("- src/A.cs:2-2", focus);
        Assert.Contains("- src/A.cs:3-3", focus);
        Assert.Contains("- src/B.cs:1-1", focus);
        Assert.DoesNotContain("line2", focus);                                            // 본문은 프롬프트에 넣지 않는다
        Assert.Matches(@"- src/A\.cs · [0-9a-f]{12} · 3줄", focus);
        Assert.Matches(@"- src/B\.cs · [0-9a-f]{12} · 1줄", focus);
        Assert.Equal(2, Directory.EnumerateFiles(folder!, "*", SearchOption.AllDirectories).Count());

        ReviewWorkFolder.TryDelete(folder);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void Utf16_file_line_count_is_unknown()   // C7
    {
        var path = Path.Combine(_dir, "repo", "u16.ps1");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "function A {}\n갊\n", System.Text.Encoding.Unicode);   // '갊' U+AC0A — 하위 바이트 0x0A

        var (folder, focus, error) = ReviewWorkFolder.Create(Path.Combine(_dir, "review_in"), [new ContextRange("u16.ps1", 1, 1)], new ContextOptions(), Path.Combine(_dir, "repo"));

        Assert.Null(error);
        Assert.Matches(@"- u16\.ps1 · [0-9a-f]{12} · 줄 수 모름\(UTF-16\)", focus);
        ReviewWorkFolder.TryDelete(folder);
    }

    [Theory]
    [InlineData("../outside.cs")]
    [InlineData("missing.cs")]
    public void Bad_paths_fail_and_leave_no_folder(string path)
    {
        File.WriteAllText(Path.Combine(_dir, "outside.cs"), "x");
        Directory.CreateDirectory(Path.Combine(_dir, "repo"));
        var baseDir = Path.Combine(_dir, "review_in");

        var (folder, _, error) = ReviewWorkFolder.Create(baseDir, [new ContextRange(path, 1, 1)], new ContextOptions(), Path.Combine(_dir, "repo"));

        Assert.Null(folder);
        Assert.NotNull(error);
        Assert.Empty(Directory.Exists(baseDir) ? Directory.EnumerateDirectories(baseDir) : []);
    }

    [Fact]
    public void Context_is_required()
    {
        var (_, _, error) = ReviewWorkFolder.Create(Path.Combine(_dir, "review_in"), [], new ContextOptions(), _dir);
        Assert.Contains("context가 필요", error);
    }

    // ── ModeRunner 연결 ──────────────────────────────────────────────────

    private const string CliModes = """
        {
          "Roles": { "R": { "Prompt": "역할 R" } },
          "Modes": {
            "cli":   { "Steps": [ { "Role": "R", "Agent": "a1" } ] }
          }
        }
        """;

    [Fact]
    public async Task Mode_run_can_take_context_root_and_record_tool()   // 골든 리플레이
    {
        using var h = new ModeRunnerHarness(CliModes, providerType: CodexCliProvider.TypeName);
        var root = Path.Combine(_dir, "case", "files");
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(root, "src", "a.cs"), "class A { }\n");
        var copied = false;
        h.Client.Script = [_ =>
        {
            var folder = h.Client.Received[^1].Options?.AdditionalProperties?[CodexCliChatClient.WorkFolderKey] as string;
            copied = folder is not null && File.Exists(Path.Combine(folder, "src", "a.cs"));
            return ScriptedChatClient.Reply("## 지적\n- 문제 없음")(default);
        }];

        var result = await h.Runner.RunText("cli", "의도", null, null, [new ContextRange("src/a.cs", 1, 1)], null, ModeRunnerHarness.DefaultReason, null,
            CancellationToken.None, rootDir: root, tool: GoldenCli.Tool);

        Assert.Contains("문제 없음", result);
        Assert.True(copied);                                                                   // 현재 폴더가 아니라 rootDir 기준으로 복사
        Assert.Equal(GoldenCli.Tool, h.Records().Last().Tool);                                 // 대시보드 집계에서 run_mode와 구분
    }

    [Fact]
    public async Task Mode_run_passes_work_folder_and_focus_only_then_cleans_up()
    {
        using var h = new ModeRunnerHarness(CliModes, providerType: CodexCliProvider.TypeName);
        var name = $"cli_ctx_{Guid.NewGuid():N}.cs";
        var file = Path.Combine(Environment.CurrentDirectory, name);
        File.WriteAllText(file, "class Secret { int BodyOnlyInFolder; }\n");
        string? folderDuringCall = null;
        var existedDuringCall = false;
        h.Client.Script = [_ =>
        {
            folderDuringCall = h.Client.Received[^1].Options?.AdditionalProperties?[CodexCliChatClient.WorkFolderKey] as string;
            existedDuringCall = folderDuringCall is not null && File.Exists(Path.Combine(folderDuringCall, name));
            return ScriptedChatClient.Reply("## 지적\n- 문제 없음")(default);
        }];
        try
        {
            var result = await h.Runner.RunText("cli", "변경 의도", null, null, [new ContextRange(name, 1, 1)], null, ModeRunnerHarness.DefaultReason, null, CancellationToken.None);

            Assert.Contains("문제 없음", result);
            Assert.StartsWith("### 1.", result.Split('\n')[1]);                          // 첨부 여유 줄 없음 (첨부 본문을 보내지 않음 — sub_self 11b9c52eba C6)
            Assert.True(existedDuringCall);
            var received = h.Client.Received[^1];
            Assert.DoesNotContain(received.Messages, m => m.Role == ChatRole.System);   // 역할 프롬프트는 Instructions로만 (시스템 프롬프트 중복 없음 — 지휘자 K4)
            Assert.False(string.IsNullOrWhiteSpace(received.Options?.Instructions));
            var prompt = received.Messages.Last().Text;
            Assert.Contains($"- {name} · ", prompt);                                    // 파일 목록 + 해시 앞자리
            Assert.Contains($"- {name}:1-1", prompt);
            Assert.DoesNotContain("BodyOnlyInFolder", prompt);                       // 코드는 폴더에만
            Assert.False(Directory.Exists(folderDuringCall));                         // 실행 뒤 정리
            Assert.Equal([$"{name}:1-1"], h.Records().Single().Context);              // 기록에는 범위가 남는다
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task Max_override_reaches_cli_agent_and_is_recorded()
    {
        using var h = new ModeRunnerHarness(CliModes, providerType: CodexCliProvider.TypeName);
        var name = $"cli_max_{Guid.NewGuid():N}.cs";
        var file = Path.Combine(Environment.CurrentDirectory, name);
        File.WriteAllText(file, "class A { }\n");
        h.Client.Script = [ScriptedChatClient.Reply("## 지적\n- 문제 없음")];
        try
        {
            var result = await h.Runner.RunText("cli", "변경 의도", null, null, [new ContextRange(name, 1, 1)], null, ModeRunnerHarness.DefaultReason, null, CancellationToken.None,
                reasoningOverrides: ["*=max"]);

            Assert.Equal(AgentSettings.Max, h.Client.Received.Single().Options?.Reasoning?.Effort);
            Assert.Equal("max", h.Records().Single().ReasoningEffort);
            Assert.Contains("(추론 강도: *=max)", result);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData(new[] { "*=max", "a2=high" }, null)]                                  // 이름이 '*'보다 앞섬 — API 단계는 high
    [InlineData(new[] { "*=max" }, "'a2': 추론 강도 max는 codex-cli 에이전트만")]
    public async Task Max_override_is_checked_against_the_effort_each_step_gets(string[] overrides, string? error)
    {
        const string mixed = """
            {
              "Roles": { "R": { "Prompt": "역할 R" } },
              "Modes": { "mix": { "Steps": [ { "Role": "R", "Agent": "a1" }, { "Role": "R", "Agent": "a2" } ] } }
            }
            """;
        using var h = new ModeRunnerHarness(mixed, providerType: CodexCliProvider.TypeName, withFallbackAgent: true);
        var name = $"cli_mix_{Guid.NewGuid():N}.cs";
        var file = Path.Combine(Environment.CurrentDirectory, name);
        File.WriteAllText(file, "class A { }\n");
        h.Client.Script = [ScriptedChatClient.Reply("## 지적\n- 문제 없음")];
        try
        {
            var result = await h.Runner.RunText("mix", "변경 의도", null, null, [new ContextRange(name, 1, 1)], null, ModeRunnerHarness.DefaultReason, null, CancellationToken.None,
                reasoningOverrides: overrides);

            if (error is null)
            {
                Assert.Equal(AgentSettings.Max, h.Client.Received.Single().Options?.Reasoning?.Effort);
                Assert.Equal(ReasoningEffort.High, h.FallbackClient.Received.Single().Options?.Reasoning?.Effort);
            }
            else
            {
                Assert.Contains(error, result);
                Assert.Equal(0, h.Client.Calls);
            }
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Invocation_does_not_print_environment_values()
    {
        var invocation = new CliInvocation("codex", ["exec"], _dir, new Dictionary<string, string?> { ["EXAMPLE_KEY"] = "example-value-123" }, "프롬프트");

        Assert.DoesNotContain("example-value-123", invocation.ToString());
        Assert.Contains("EXAMPLE_KEY", invocation.ToString());                        // 이름은 보인다
    }

    [Fact]
    public async Task Failed_run_tokens_reach_the_call_record()
    {
        using var h = new ModeRunnerHarness(CliModes, providerType: CodexCliProvider.TypeName);
        var name = $"cli_fail_{Guid.NewGuid():N}.cs";
        File.WriteAllText(Path.Combine(Environment.CurrentDirectory, name), "x\n");
        h.Client.Script = [ScriptedChatClient.Throw(new CliException("[codex-cli] 실패", ErrorKind.Client, false, null,
            new CliSpent(51010, 50000, 1000, 9000, null, """{"total_cost_usd":2.1}""")))];
        try
        {
            await h.Runner.RunText("cli", "의도", null, null, [new ContextRange(name, 1, 1)], null, ModeRunnerHarness.DefaultReason, null, CancellationToken.None);

            var r = h.Records().Single();
            Assert.False(r.Success);
            Assert.Equal((51010L, 50000L, 1000L, 9000L), (r.InputTokens, r.CachedInputTokens, r.CacheWriteTokens, r.OutputTokens));
            Assert.Contains("total_cost_usd", r.UsageRaw);
        }
        finally
        {
            File.Delete(Path.Combine(Environment.CurrentDirectory, name));
        }
    }

    [Theory]
    [InlineData("@foo.cs", "@foo.cs")]          // 메인 루트의 '@'로 시작하는 파일 (예전: 범위 밖 예외)
    [InlineData("@lib/x.cs", "@lib/x.cs")]      // 등록 안 된 '@lib' 폴더 (예전: @lib/@lib/x.cs)
    public void At_paths_that_are_not_extra_roots_stay_as_they_are(string path, string inside)
    {
        Src(path, "x\n");

        var (folder, focus, error) = ReviewWorkFolder.Create(Path.Combine(_dir, "review_in"), [new ContextRange(path, 1, 1)], new ContextOptions(), Path.Combine(_dir, "repo"));

        Assert.Null(error);
        Assert.True(File.Exists(Path.Combine(folder!, inside)));
        Assert.Contains($"- {inside}:1-1", focus);
        ReviewWorkFolder.TryDelete(folder);
    }

    [Fact]
    public void Total_copy_size_is_capped_and_file_list_has_hashes()
    {
        Src("big1.bin.txt", new string('a', (int)(ReviewWorkFolder.MaxTotalBytes / 2) + 10));
        Src("big2.bin.txt", new string('b', (int)(ReviewWorkFolder.MaxTotalBytes / 2) + 10));
        Src("small.cs", "abc");
        var options = new ContextOptions { MaxFileBytes = 0 };
        var baseDir = Path.Combine(_dir, "review_in");

        var (_, _, error) = ReviewWorkFolder.Create(baseDir, [new ContextRange("big1.bin.txt", 1, 1), new ContextRange("big2.bin.txt", 1, 1)], options, Path.Combine(_dir, "repo"));
        Assert.Contains("합계", error);
        Assert.Empty(Directory.EnumerateDirectories(baseDir));

        var (folder, focus, ok) = ReviewWorkFolder.Create(baseDir, [new ContextRange("small.cs", 1, 1)], options, Path.Combine(_dir, "repo"));
        Assert.Null(ok);
        Assert.Contains("- small.cs · ba7816bf8f01", focus);                       // sha256("abc") 앞 12자
        ReviewWorkFolder.TryDelete(folder);
    }

    // ── 2차 설계: 크레딧 소진 대체 ────────────────────────────────────────

    private static HB.Orchestration.Shared.CallRecord Rec(DateTimeOffset at, string provider, bool success, string? kind = null) => new()
    {
        Id = Guid.NewGuid().ToString("N")[..12], Timestamp = at, Tool = "sub_self", Mode = "sub_self", Provider = provider,
        Model = "claude-opus-5-5", Prompt = "p", Success = success, ErrorKind = kind,
    };

    [Fact]
    public async Task Recent_quota_is_found_only_within_hold_and_after_last_success()
    {
        var log = Path.Combine(_dir, "calls.jsonl");
        var now = DateTimeOffset.Now;
        var hold = CliQuota.Hold;
        Assert.Equal(TimeSpan.FromHours(1), hold);

        await HB.Orchestration.Shared.CallLog.AppendAsync(Rec(now.AddHours(-3), "cli", true), log);
        Assert.Null(CliQuota.Recent(["cli"], log, hold, now));

        await HB.Orchestration.Shared.CallLog.AppendAsync(Rec(now.AddMinutes(-40), "cli", false, "Quota"), log);
        await HB.Orchestration.Shared.CallLog.AppendAsync(Rec(now.AddMinutes(-20), "cli", false, "Timeout"), log);   // 크레딧 상태를 알려 주지 않음 → 건너뜀
        await HB.Orchestration.Shared.CallLog.AppendAsync(Rec(now.AddMinutes(-10), "other", true), log);           // 다른 제공사
        Assert.NotNull(CliQuota.Recent(["cli"], log, hold, now));
        Assert.Null(CliQuota.Recent(["cli"], log, hold, now.AddMinutes(30)));                           // 1시간 지나면 다시 시도

        await HB.Orchestration.Shared.CallLog.AppendAsync(Rec(now.AddMinutes(-5), "cli", true), log);            // 충전 뒤 성공
        Assert.Null(CliQuota.Recent(["cli"], log, hold, now));
    }

    [Fact]
    public async Task Cli_mode_after_recent_quota_fails_fast_without_calling()
    {
        using var h = new ModeRunnerHarness(CliModes, providerType: CodexCliProvider.TypeName);
        await HB.Orchestration.Shared.CallLog.AppendAsync(Rec(DateTimeOffset.Now.AddMinutes(-5), "fake", false, "Quota"), h.LogPath);
        var name = $"cli_quota_{Guid.NewGuid():N}.cs";
        File.WriteAllText(Path.Combine(Environment.CurrentDirectory, name), "x\n");
        try
        {
            var result = await h.Runner.RunText("cli", "의도", null, null, [new ContextRange(name, 1, 1)], null, ModeRunnerHarness.DefaultReason, null, CancellationToken.None);

            Assert.StartsWith(AgentRunner.QuotaFailurePrefix, result);
            Assert.Contains("다른 에이전트로 대신하라", result);
            Assert.Equal(0, h.Client.Calls);
            Assert.Empty(Directory.Exists(ReviewWorkFolder.BaseFor(h.LogPath)) ? Directory.EnumerateDirectories(ReviewWorkFolder.BaseFor(h.LogPath)) : []);
        }
        finally
        {
            File.Delete(Path.Combine(Environment.CurrentDirectory, name));
        }
    }

    [Fact]
    public void Template_sub_review_has_all_kinds_on_the_cli_agent()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "HB.Orchestration.Mcp", "modes.json"));
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var mode = doc.RootElement.GetProperty("Modes").GetProperty("sub_main");
        var step = Assert.Single(mode.GetProperty("Steps").EnumerateArray());
        // Codex 구독만 — 한도 소진이면 대체 없이 실패 (API 호출을 쓰지 않는다)
        Assert.Equal(("SubSelf", "codex_cli_sol"), (step.GetProperty("Role").GetString(), step.GetProperty("Agent").GetString()));
        Assert.False(step.TryGetProperty("FallbackAgent", out _));
        foreach (var (kind, role) in new[] { ("self", "SubSelf"), ("perf", "SubPerf"), ("security", "SubSecurity"), ("direction", "SubDirection") })
        {
            Assert.Equal(role, mode.GetProperty("Kinds").GetProperty(kind).GetString());
            var prompt = doc.RootElement.GetProperty("Roles").GetProperty(role).GetProperty("Prompt").GetString()!;
            Assert.Contains("작업 폴더", prompt);
            Assert.DoesNotContain("subagent_in", prompt);                                 // 서브에이전트용 폴더 지시가 남지 않게
            Assert.Contains("## 지적", prompt);
        }
    }

    [Fact]
    public async Task Cli_mode_is_not_limited_by_unsent_excerpt_length()
    {
        const string modes = """
            { "Roles": { "R": { "Prompt": "역할 R" } },
              "Modes": { "cli": { "MaxInputChars": 2000, "Steps": [ { "Role": "R", "Agent": "a1" } ] } } }
            """;
        using var h = new ModeRunnerHarness(modes, providerType: CodexCliProvider.TypeName);
        var name = $"cli_big_{Guid.NewGuid():N}.cs";
        File.WriteAllText(Path.Combine(Environment.CurrentDirectory, name), string.Concat(Enumerable.Repeat("// 긴 줄로 첨부 본문이 상한을 넘게 한다\n", 400)));
        try
        {
            var result = await h.Runner.RunText("cli", "의도", null, null, [new ContextRange(name, 1, 400)], null, ModeRunnerHarness.DefaultReason, null, CancellationToken.None);

            Assert.DoesNotContain("[입력이 너무 깁니다]", result);
            Assert.DoesNotContain("[첨부 코드 오류]", result);
            Assert.Equal(1, h.Client.Calls);
        }
        finally
        {
            File.Delete(Path.Combine(Environment.CurrentDirectory, name));
        }
    }
}
