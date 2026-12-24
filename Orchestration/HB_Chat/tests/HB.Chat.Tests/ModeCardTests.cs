using System.Text.Json.Nodes;
using HB.Chat;

namespace HB.Chat.Tests;

/// <summary>모델 선택창: 모드 목록 읽기 · 카드 처음 값 · 허가 입력 다시 쓰기 · 요청 창 머리 줄.</summary>
public sealed class ModeCardTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-modes-" + Guid.NewGuid().ToString("N"));
    private string Ws => Path.Combine(_dir, "ws");
    private string Srv => Path.Combine(_dir, "srv");

    public ModeCardTests()
    {
        Directory.CreateDirectory(Ws);
        WriteServer(Srv);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>가짜 MCP 서버 폴더 (dll · appsettings.json · modes.json)와 그것을 가리키는 작업 폴더 .mcp.json.</summary>
    public static void WriteServer(string srv, string? modesPath = null, string? ws = null)
    {
        Directory.CreateDirectory(srv);
        File.WriteAllText(Path.Combine(srv, "HB.Orchestration.Mcp.dll"), "");
        File.WriteAllText(Path.Combine(srv, "appsettings.json"), $$"""
            {
              // 주석도 읽는다
              "Orchestration": {
                "ModesPath": {{(modesPath is null ? "\"\"" : System.Text.Json.JsonSerializer.Serialize(modesPath))}},
                "Agents": [
                  { "Name": "gpt_main_sol", "Provider": "openai", "Model": "gpt-6.1-sol" },
                  { "Name": "gemini_main_flash", "Provider": "gemini", "Model": "gemini-3.8-flash", "ReasoningEffort": "High" },
                  { "Name": "codex_cli_sol", "Provider": "codex", "Model": "gpt-6.1-sol", "ReasoningEffort": "medium" },
                  { "Name": "off_agent", "Provider": "openai", "Model": "x", "Enabled": false },
                ]
              }
            }
            """);
        File.WriteAllText(Path.Combine(srv, "modes.json"), """
            {
              "Roles": {},
              "Modes": {
                "design_main": { "Description": "반박 + 논리", "Steps": [ { "Role": "Rebuttal", "Agent": "gpt_main_sol" }, { "Role": "LogicCheck", "Agent": "gemini_main_flash" } ] },
                "design_high": { "Description": "토론", "Flow": "Debate", "Steps": [ { "Role": "Rebuttal", "Agent": "gpt_main_sol" }, { "Role": "Proponent", "Agent": "gemini_main_flash" }, { "Role": "Judge", "Agent": "gpt_main_sol" } ] },
                "review_main": { "Description": "리뷰", "RequireOwnReview": true, "Steps": [ { "Role": "Reviewer", "Agent": "codex_cli_sol", "FallbackAgent": "gpt_main_sol" } ] }
              }
            }
            """);
        if (ws is not null)
            File.WriteAllText(Path.Combine(ws, ".mcp.json"), new JsonObject
            {
                ["mcpServers"] = new JsonObject { ["hb-orchestration"] = new JsonObject { ["command"] = "dotnet", ["args"] = new JsonArray(Path.Combine(srv, "HB.Orchestration.Mcp.dll")) } },
            }.ToJsonString());
    }

    private ModeList Read()
    {
        WriteServer(Srv, ws: Ws);
        return ModeCatalog.Read(Ws, "hb-orchestration");
    }

    [Fact]
    public void Catalog_ReadsModesAndEnabledAgents_FromServerFolder()
    {
        var list = Read();
        Assert.Null(list.Error);
        Assert.Equal(["design_main", "design_high", "review_main"], list.Modes.Select(m => m.Name));
        Assert.Equal(["gpt_main_sol", "gemini_main_flash", "codex_cli_sol"], list.Agents.Select(a => a.Name)); // 꺼진 에이전트는 빠진다
        Assert.Equal("high", list.Agent("gemini_main_flash")!.Reasoning); // 강도는 소문자로
        Assert.Null(list.Agent("gpt_main_sol")!.Reasoning);
        var review = list.Find("REVIEW_MAIN")!;
        Assert.True(review.OwnReview);
        Assert.Equal(new ModeStep("Reviewer", "codex_cli_sol"), review.Steps.Single()); // 옛 파일의 FallbackAgent 칸은 읽지 않고 넘어간다
        Assert.Equal("Debate", list.Find("design_high")!.Flow);
    }

    [Fact]
    public void Catalog_ProjectFileAndConfiguredPath_FollowServerOrder()
    {
        Read();
        // 작업 폴더 hb-modes.json이 서버 폴더 modes.json보다 앞
        File.WriteAllText(Path.Combine(Ws, "hb-modes.json"), """{"Modes":{"only_here":{"Steps":[{"Role":"R","Agent":"gpt_main_sol"}]}}}""");
        Assert.Equal(["only_here"], ModeCatalog.Read(Ws, "hb-orchestration").Modes.Select(m => m.Name));
        // 설정 ModesPath(서버 폴더 기준)가 가장 앞 — 지정한 파일이 없으면 다른 파일로 넘어가지 않고 오류
        File.WriteAllText(Path.Combine(Srv, "custom.json"), """{"Modes":{"custom":{"Steps":[]}}}""");
        WriteServer(Srv, modesPath: "custom.json");
        Assert.Equal(["custom"], ModeCatalog.Read(Ws, "hb-orchestration").Modes.Select(m => m.Name));
        WriteServer(Srv, modesPath: "missing.json");
        var missing = ModeCatalog.Read(Ws, "hb-orchestration");
        Assert.Empty(missing.Modes);
        Assert.Contains("missing.json", missing.Error);
    }

    [Fact]
    public void Catalog_NoMcpEntryOrNoDll_ReturnsEmptyWithError()
    {
        Assert.Contains(".mcp.json", ModeCatalog.Read(Ws, "hb-orchestration").Error);
        File.WriteAllText(Path.Combine(Ws, ".mcp.json"), """{"mcpServers":{"hb-orchestration":{"command":"dotnet","args":["run","--project","x"]}}}""");
        var list = ModeCatalog.Read(Ws, "hb-orchestration");
        Assert.Empty(list.Modes);
        Assert.Contains("dll", list.Error);
        File.WriteAllText(Path.Combine(Ws, ".mcp.json"), "{ broken");
        Assert.Contains("읽지 못했습니다", ModeCatalog.Read(Ws, "hb-orchestration").Error);
    }

    [Fact]
    public void Catalog_ChangedModesFile_IsReadAgain()
    {
        Read();
        Assert.Equal(3, ModeCatalog.Read(Ws, "hb-orchestration").Modes.Count);
        File.WriteAllText(Path.Combine(Srv, "modes.json"), """{"Modes":{"one":{"Steps":[]},"two":{"Steps":[]},"three":{"Steps":[]},"four":{"Steps":[]}}}""");
        Assert.Equal(4, ModeCatalog.Read(Ws, "hb-orchestration").Modes.Count); // 크기가 달라 캐시를 쓰지 않는다
    }

    [Fact]
    public void Build_GroupsRowsByAgent_AndStartsFromConductorValues()
    {
        var list = Read();
        var card = ModeCard.Build("""{"mode":"design_high","input":"x","reason":"why","agents":["gemini_main_flash=codex_cli_sol"],"reasoning":["*=low","codex_cli_sol=high"]}""", list, null)!;
        Assert.Equal("design_high", card.Mode);
        Assert.Equal("why", card.Reason);
        Assert.Equal(2, card.Rows.Count); // gpt_main_sol을 두 역할이 같이 쓴다 — 에이전트 단위
        Assert.Equal(["Rebuttal", "Judge"], card.Rows[0].Roles);
        Assert.Equal(("gpt_main_sol", "low"), (card.Rows[0].Pick, card.Rows[0].Effort));
        Assert.Equal(("codex_cli_sol", "high"), (card.Rows[1].Pick, card.Rows[1].Effort)); // 강도는 교체 뒤 이름 기준
        Assert.False(card.Prefilled);
    }

    [Fact]
    public void Build_PickForSameMode_OverridesConductorValues_OtherModeIgnored()
    {
        var list = Read();
        var pick = new ModePick("design_main", new Dictionary<string, ModeRowPick> { ["gpt_main_sol"] = new("codex_cli_sol", "xhigh") });
        var card = ModeCard.Build("""{"mode":"design_main","input":"x","agents":["gpt_main_sol=gemini_main_flash"]}""", list, pick)!;
        Assert.True(card.Prefilled);
        Assert.Equal(("codex_cli_sol", "xhigh"), (card.Rows[0].Pick, card.Rows[0].Effort));
        var other = ModeCard.Build("""{"mode":"review_main","input":"x"}""", list, pick)!;
        Assert.False(other.Prefilled);
        Assert.Equal("codex_cli_sol", other.Rows.Single().Pick);
    }

    [Fact]
    public void Build_UnknownModeOrFollowUp_HasNoRows_ApplyKeepsInput()
    {
        var list = Read();
        var unknown = ModeCard.Build("""{"mode":"nope","input":"x"}""", list, null)!;
        Assert.Empty(unknown.Rows);
        Assert.Contains("nope", unknown.Error);
        var follow = ModeCard.Build("""{"mode":"design_main","input":"x","followUp":{"step":1}}""", list, null)!;
        Assert.True(follow.FollowUp);
        Assert.Empty(follow.Rows);
        Assert.Null(follow.Error);
        const string input = """{"mode":"design_main","input":"x","followUp":{"step":1}}""";
        Assert.Equal(input, follow.Apply(input, null));
        Assert.NotNull(follow.Check(new Dictionary<string, ModeRowPick> { ["gpt_main_sol"] = new("gpt_main_sol", null) }));
        Assert.Null(ModeCard.Build("[1]", list, null));
    }

    [Fact]
    public void Build_LongInput_ShowsHeadAndFiles()
    {
        var list = Read();
        var text = new string('가', ModeCard.InputHeadChars + 10);
        var json = new JsonObject
        {
            ["mode"] = "design_main", ["input"] = text, ["images"] = new JsonArray("a.png"),
            ["context"] = new JsonArray(new JsonObject { ["path"] = "src/A.cs", ["startLine"] = 1, ["endLine"] = 9 }),
            ["files"] = new JsonArray("src/A.cs", "docs/b.md"),
        }.ToJsonString();
        var card = ModeCard.Build(json, list, null)!;
        Assert.True(card.InputCut);
        Assert.Equal(ModeCard.InputHeadChars + 1, card.InputHead.Length);
        Assert.Equal(["src/A.cs:1-9", "docs/b.md"], card.Files); // context에 있는 파일은 files에서 겹쳐 보이지 않는다
        Assert.Equal(1, card.Images);
    }

    [Fact]
    public void Apply_RewritesOnlyAgentsAndReasoning()
    {
        var list = Read();
        const string input = """{"mode":"design_high","input":"keep me","context":[{"path":"a.cs","startLine":1,"endLine":2}],"reason":"r","agents":["*=gemini_main_flash"],"reasoning":["*=low"]}""";
        var card = ModeCard.Build(input, list, null)!;
        var picks = new Dictionary<string, ModeRowPick>
        {
            ["gpt_main_sol"] = new("codex_cli_sol", "high"),
            ["gemini_main_flash"] = new("gemini_main_flash", null),
        };
        Assert.Null(card.Check(picks));
        var o = JsonNode.Parse(card.Apply(input, picks))!.AsObject();
        Assert.Equal("keep me", (string?)o["input"]);
        Assert.Equal("r", (string?)o["reason"]);
        Assert.Equal("a.cs", (string?)o["context"]![0]!["path"]);
        Assert.Equal(["gpt_main_sol=codex_cli_sol"], o["agents"]!.AsArray().Select(n => (string)n!));
        Assert.Equal(["codex_cli_sol=high"], o["reasoning"]!.AsArray().Select(n => (string)n!));

        // 모두 원래대로면 두 키가 빠진다 (지휘자가 넣은 '*'도 카드 값으로 바뀐다)
        var back = new Dictionary<string, ModeRowPick> { ["gpt_main_sol"] = new("gpt_main_sol", null), ["gemini_main_flash"] = new("gemini_main_flash", null) };
        var clean = JsonNode.Parse(card.Apply(input, back))!.AsObject();
        Assert.False(clean.ContainsKey("agents"));
        Assert.False(clean.ContainsKey("reasoning"));

        // 고르지 않았거나 처음 값 그대로면 원래 입력 그대로 — '*'도 대신 에이전트에 걸리던 그대로 간다 (785ebb5e97 C3)
        Assert.Equal(input, card.Apply(input, null));
        Assert.Equal(input, card.Apply(input, card.Rows.ToDictionary(r => r.Agent, r => new ModeRowPick(r.Pick, r.Effort))));
    }

    [Fact]
    public void Apply_KeepsConductorEntriesOutsideRows_DropsSwappedNames()
    {
        // 카드 줄이 아닌 이름의 값은 남기고, 교체로 빠진 원래 이름의 강도는 버린다 (서버가 쓰지 않는 이름을 거절)
        var list = Read();
        const string input = """{"mode":"review_main","input":"x","reasoning":["codex_cli_sol=low","gpt_main_sol=high"]}""";
        var card = ModeCard.Build(input, list, null)!;
        var o = JsonNode.Parse(card.Apply(input, new Dictionary<string, ModeRowPick> { ["codex_cli_sol"] = new("gemini_main_flash", null) }))!.AsObject();
        Assert.Equal(["codex_cli_sol=gemini_main_flash"], o["agents"]!.AsArray().Select(n => (string)n!));
        Assert.Equal(["gpt_main_sol=high"], o["reasoning"]!.AsArray().Select(n => (string)n!));
    }

    [Fact]
    public void Check_UnchangedRow_SkipsAgentList_ConflictingEffortsRejected()
    {
        var list = Read();
        // 지휘자가 꺼진 이름을 넣었어도 그대로 허가는 된다 — 서버가 다시 검사 (785ebb5e97 C2)
        var card = ModeCard.Build("""{"mode":"design_main","input":"x","agents":["gpt_main_sol=off_agent"],"reasoning":["*=HIGH"]}""", list, null)!;
        Assert.Equal(("off_agent", "high"), (card.Rows[0].Pick, card.Rows[0].Effort)); // 강도는 소문자로
        Assert.Null(card.Check(card.Rows.ToDictionary(r => r.Agent, r => new ModeRowPick(r.Pick, r.Effort))));
        // 두 줄이 같은 에이전트로 가는데 강도가 다르면 거절, 같으면 받음 (C4)
        var design = ModeCard.Build("""{"mode":"design_main","input":"x"}""", list, null)!;
        Assert.Contains("강도가 다릅니다", design.Check(new Dictionary<string, ModeRowPick>
        {
            ["gpt_main_sol"] = new("gpt_main_sol", "low"), ["gemini_main_flash"] = new("gpt_main_sol", "high"),
        }));
        Assert.Null(design.Check(new Dictionary<string, ModeRowPick>
        {
            ["gpt_main_sol"] = new("gpt_main_sol", "high"), ["gemini_main_flash"] = new("gpt_main_sol", "high"),
        }));
    }

    [Fact]
    public void Catalog_EntryEnvRelativePath_ResolvesUnderWorkspace()
    {
        // 785ebb5e97 C5: HB_MODES_PATH 상대 경로는 서버 현재 폴더(= CLI 작업 폴더) 기준
        WriteServer(Srv);
        Directory.CreateDirectory(Path.Combine(Ws, "cfg"));
        File.WriteAllText(Path.Combine(Ws, "cfg", "m.json"), """{"Modes":{"from_env":{"Steps":[]}}}""");
        File.WriteAllText(Path.Combine(Ws, ".mcp.json"), new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                ["hb-orchestration"] = new JsonObject
                {
                    ["command"] = "dotnet", ["args"] = new JsonArray(Path.Combine(Srv, "HB.Orchestration.Mcp.dll")),
                    ["env"] = new JsonObject { ["HB_MODES_PATH"] = "cfg/m.json" },
                },
            },
        }.ToJsonString());
        Assert.Equal(["from_env"], ModeCatalog.Read(Ws, "hb-orchestration").Modes.Select(m => m.Name));
    }

    [Fact]
    public void Rules_ModeCardNoteOnlyWhenAsked()
    {
        // 785ebb5e97 C7: 기본 서버가 붙은 보통 방에만
        Assert.DoesNotContain(ModeCard.HeaderMarker, RoomRules.For(PermissionLevel.Read));
        Assert.Contains(ModeCard.HeaderMarker, RoomRules.For(PermissionLevel.Read, modeCard: true));
    }

    [Fact]
    public void Check_RejectsUnknownRowAgentOrEffort()
    {
        var card = ModeCard.Build("""{"mode":"design_main","input":"x"}""", Read(), null)!;
        Assert.Contains("쓰지 않습니다", card.Check(new Dictionary<string, ModeRowPick> { ["codex_cli_sol"] = new("gpt_main_sol", null) }));
        Assert.Contains("켜진 에이전트", card.Check(new Dictionary<string, ModeRowPick> { ["gpt_main_sol"] = new("off_agent", null) }));
        Assert.Contains("강도", card.Check(new Dictionary<string, ModeRowPick> { ["gpt_main_sol"] = new("gpt_main_sol", "ultra") }));
        Assert.Null(card.Check(null));
    }

    [Fact]
    public void Header_ListsOnlyChanges_AndParsePicksRoundTrips()
    {
        var list = Read();
        var mode = list.Find("design_high")!;
        var rows = ModeCard.ParsePicks("""{"gpt_main_sol":{"agent":"codex_cli_sol","effort":"high"},"gemini_main_flash":{"agent":"gemini_main_flash","effort":""}}""")!;
        Assert.Null(ModeCard.CheckPick(mode, list, rows));
        Assert.Equal("[외부 요청] mode=design_high · agents=gpt_main_sol=codex_cli_sol · reasoning=codex_cli_sol=high", ModeCard.Header(mode, rows));
        Assert.Equal("[외부 요청] mode=design_main", ModeCard.Header(list.Find("design_main")!, new Dictionary<string, ModeRowPick>()));
        Assert.Empty(ModeCard.ParsePicks(null)!);
        Assert.Null(ModeCard.ParsePicks("[1]"));
        Assert.Null(ModeCard.ParsePicks("""{"a":{"effort":"high"}}"""));
        Assert.NotNull(ModeCard.CheckPick(mode, list, new Dictionary<string, ModeRowPick> { ["codex_cli_sol"] = new("gpt_main_sol", null) }));
    }

    /// <summary>종류 · 둘째 검토자가 있는 modes.json (HB_Orchestration 새 판과 같은 칸).</summary>
    internal const string KindsModes = """
        {
          "Modes": {
            "review_main": { "Description": "리뷰", "Flow": "Concurrent", "Kinds": { "code": "Reviewer", "perf": "PerfReviewer" },
              "Steps": [ { "Role": "Reviewer", "Agent": "codex_cli_sol" }, { "Role": "Reviewer", "Agent": "gemini_main_flash", "Second": true } ] }
          }
        }
        """;

    private ModeList ReadKinds()
    {
        WriteServer(Srv, ws: Ws);
        File.WriteAllText(Path.Combine(Srv, "modes.json"), KindsModes);
        return ModeCatalog.Read(Ws, "hb-orchestration");
    }

    private static string[] Items(JsonObject o, string key) => o[key] is JsonArray a ? [.. a.Select(n => (string)n!)] : [];

    [Fact]
    public void Kinds_OldFileHasNone_NewFileShowsThem_FollowUpHidesThem()
    {
        var old = ModeCard.Build("""{"mode":"review_main","input":"x"}""", Read(), null)!;
        Assert.Empty(old.Kinds);
        Assert.False(old.HasSecond);
        Assert.False(old.Rows.Single().Second);

        var list = ReadKinds();
        var card = ModeCard.Build("""{"mode":"review_main","input":"x","kind":"PERF"}""", list, null)!;
        Assert.Equal(["code", "perf"], card.Kinds.Select(k => k.Name));
        Assert.True(card.HasSecond);
        Assert.Equal(new ModeCall("perf", false), card.Call);
        Assert.Equal([false, true], card.Rows.Select(r => r.Second));
        Assert.Equal("codex_cli_sol", card.Running(null).Single().Agent);

        const string followUp = """{"mode":"review_main","input":"x","followUp":{"runId":"r","step":2,"requests":["2-N1"]}}""";
        var follow = ModeCard.Build(followUp, list, null)!;
        Assert.Empty(follow.Kinds);
        Assert.False(follow.HasSecond);
        Assert.NotNull(follow.Check(null, new ModeCall("perf", false)));
        Assert.Equal(followUp, follow.Apply(followUp, null));
    }

    [Fact]
    public void Apply_KindAndSecond_WrittenOnlyWhenChanged()
    {
        var list = ReadKinds();
        const string input = """{"mode":"review_main","input":"x","agents":["gemini_main_flash=gpt_main_sol"],"second":true,"reasoning":["gpt_main_sol=low"]}""";
        var card = ModeCard.Build(input, list, null)!;
        Assert.Equal(new ModeCall(null, true), card.Call);
        Assert.Equal(input, card.Apply(input, null)); // 그대로면 원래 입력
        Assert.Equal(input, card.Apply(input, null, new ModeCall(null, true)));

        // 둘째 검토자를 끄면 그 줄의 교체 · 강도도 빠진다 (서버는 쓰지 않는 이름을 거절한다)
        var off = JsonNode.Parse(card.Apply(input, null, new ModeCall("perf", false)))!.AsObject();
        Assert.Equal("perf", (string?)off["kind"]);
        Assert.False(off.ContainsKey("second"));
        Assert.Empty(Items(off, "agents"));
        Assert.Empty(Items(off, "reasoning"));

        const string plain = """{"mode":"review_main","input":"x","kind":"perf"}""";
        var on = JsonNode.Parse(ModeCard.Build(plain, list, null)!.Apply(plain, null, new ModeCall(null, true)))!.AsObject();
        Assert.False(on.ContainsKey("kind")); // 기본 종류
        Assert.True((bool)on["second"]!);
    }

    [Fact]
    public void Check_KindAndSecond_OnlyWhatTheModeTakes()
    {
        var list = ReadKinds();
        var card = ModeCard.Build("""{"mode":"review_main","input":"x"}""", list, null)!;
        Assert.Null(card.Check(null, new ModeCall("perf", true)));
        Assert.Contains("종류", card.Check(null, new ModeCall("nope", false)));
        var oldList = Read();
        Assert.Contains("둘째", ModeCard.Build("""{"mode":"review_main","input":"x"}""", oldList, null)!.Check(null, new ModeCall(null, true)));
        Assert.Contains("둘째", ModeCard.CheckPick(oldList.Find("review_main")!, oldList, new Dictionary<string, ModeRowPick>(), new ModeCall(null, true)));
        // 요청 창: 끈 둘째 검토자 줄은 꺼진 에이전트여도 막지 않는다
        var off = new Dictionary<string, ModeRowPick> { ["gemini_main_flash"] = new("off_agent", null) };
        Assert.Null(ModeCard.CheckPick(list.Find("review_main")!, list, off, ModeCall.Default));
        Assert.Contains("켜진 에이전트", ModeCard.CheckPick(list.Find("review_main")!, list, off, new ModeCall(null, true)));
        // 지휘자가 넣은 모르는 종류를 그대로 허가하면 서버가 거절하게 둔다
        var odd = ModeCard.Build("""{"mode":"review_main","input":"x","kind":"nope"}""", list, null)!;
        Assert.Null(odd.Check(null, new ModeCall("nope", false)));

        // 강도 충돌은 도는 줄끼리만
        var clash = new Dictionary<string, ModeRowPick> { ["codex_cli_sol"] = new("codex_cli_sol", "high"), ["gemini_main_flash"] = new("codex_cli_sol", "low") };
        Assert.Null(card.Check(clash, new ModeCall(null, false)));
        Assert.Contains("강도가 다릅니다", card.Check(clash, new ModeCall(null, true)));
    }

    [Fact]
    public void Header_KindAndSecond_PrefillCardAndReachInput()
    {
        var list = ReadKinds();
        var mode = list.Find("review_main")!;
        var rows = new Dictionary<string, ModeRowPick> { ["gemini_main_flash"] = new("gpt_main_sol", "high") };
        var call = new ModeCall("perf", true);
        Assert.Equal("[외부 요청] mode=review_main · kind=perf · second=true · agents=gemini_main_flash=gpt_main_sol · reasoning=gpt_main_sol=high", ModeCard.Header(mode, rows, call));
        Assert.Equal("[외부 요청] mode=review_main", ModeCard.Header(mode, rows)); // 끈 둘째 검토자의 값은 보내지 않는다

        // 지휘자가 고른 값을 빠뜨렸어도, 카드에 채워 보인 대로 나간다
        const string input = """{"mode":"review_main","input":"x"}""";
        var card = ModeCard.Build(input, list, new ModePick("review_main", rows) { Call = call })!;
        Assert.Equal(call, card.Call);
        var sent = JsonNode.Parse(card.Apply(input, null))!.AsObject();
        Assert.Equal("perf", (string?)sent["kind"]);
        Assert.True((bool)sent["second"]!);
        Assert.Equal(["gemini_main_flash=gpt_main_sol"], Items(sent, "agents"));
        Assert.Equal(["gpt_main_sol=high"], Items(sent, "reasoning"));
        Assert.Equal("허용 (종류 perf, 둘째 검토자, gemini_main_flash→gpt_main_sol · high)", RoomCards.ModeLabel(card, null));
        Assert.Equal("허용", RoomCards.ModeLabel(card, null, ModeCall.Default));
    }

    [Fact]
    public void VisitAgents_SecondReviewerOnlyWhenAsked()
    {
        var list = ReadKinds();
        static JsonObject In(string json) => JsonNode.Parse(json)!.AsObject();
        Assert.Equal(["gpt"], RoomHub.VisitAgents(In("""{"mode":"review_main"}"""), list));
        Assert.Equal(["gpt"], RoomHub.VisitAgents(In("""{"mode":"review_main","second":false}"""), list));
        Assert.Equal(["gpt", "gemini"], RoomHub.VisitAgents(In("""{"mode":"review_main","second":true}"""), list));
        Assert.Equal(["gemini"], RoomHub.VisitAgents(In("""{"mode":"review_main","followUp":{"runId":"r","step":2,"requests":[]}}"""), list));
    }

    [Fact]
    public void Label_ShowsChangedRowsOnly()
    {
        var card = ModeCard.Build("""{"mode":"design_main","input":"x"}""", Read(), null)!;
        Assert.Equal("허용", RoomCards.ModeLabel(card, null));
        Assert.Equal("허용 (gpt_main_sol→codex_cli_sol · high)",
            RoomCards.ModeLabel(card, new Dictionary<string, ModeRowPick> { ["gpt_main_sol"] = new("codex_cli_sol", "high"), ["gemini_main_flash"] = new("gemini_main_flash", null) }));
    }

    [Fact]
    public void VisitAgents_SwapThenProvider_IgnoresOtherFamilies()
    {
        var list = new ModeList(
            [
                new ModeInfo("m", "", "Sequential", [new("A", "claude_x"), new("B", "agy_x"), new("C", "gpt_x")], false),
                new ModeInfo("solo", "", "Sequential", [new("A", "claude_x")], false),
            ],
            [new ModeAgent("gpt_x", "openai-web", "", null), new ModeAgent("agy_x", "agy", "", null), new ModeAgent("claude_x", "anthropic-cli", "", null), new ModeAgent("codex_x", "codex", "", null)],
            null);
        static JsonObject In(string json) => JsonNode.Parse(json)!.AsObject();
        Assert.Equal(["gpt", "gemini"], RoomHub.VisitAgents(In("""{"mode":"m"}"""), list));
        Assert.Empty(RoomHub.VisitAgents(In("""{"mode":"solo"}"""), list));
        Assert.Equal(["gpt"], RoomHub.VisitAgents(In("""{"mode":"solo","agents":["claude_x=codex_x"]}"""), list));
        Assert.Equal(["gemini"], RoomHub.VisitAgents(In("""{"mode":"M","agents":["*=agy_x"]}"""), list));
        Assert.Empty(RoomHub.VisitAgents(In("""{"mode":"nope"}"""), list));
        // followUp: 그 단계 에이전트 하나, 교체는 보지 않는다
        Assert.Equal(["gemini"], RoomHub.VisitAgents(In("""{"mode":"m","agents":["*=gpt_x"],"followUp":{"runId":"r","step":2,"requests":["2-N1"]}}"""), list));
        Assert.Empty(RoomHub.VisitAgents(In("""{"mode":"m","followUp":{"runId":"r","step":9,"requests":[]}}"""), list));
    }
}
