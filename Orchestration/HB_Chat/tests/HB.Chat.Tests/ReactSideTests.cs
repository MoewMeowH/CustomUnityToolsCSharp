using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using HB.Chat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HB.Chat.Tests;

/// <summary>곁칸 JSON: 방마다 보일 값, 비밀 값은 보내지 않는다.</summary>
public sealed class ReactSideApiTests(ChatApp app) : IClassFixture<ChatApp>
{
    private static readonly string[] Handlers = ["InfoJson", "SideRunsJson", "AttachmentsJson", "ConnectionsJson", "DocsJson", "SubRoomsJson"];

    private async Task<JsonNode> GetAsync(HttpClient client, Room room, string handler)
    {
        var res = await client.GetAsync($"/Room/{room.Id}?handler={handler}");
        Assert.True(res.IsSuccessStatusCode, $"{handler}: {res.StatusCode}");
        Assert.True(res.Headers.CacheControl!.NoStore, handler);
        return JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
    }

    [Fact]
    public async Task EveryHandler_AnswersForClaudeAndCodexRooms_NotFoundForMissingRoom()
    {
        using var client = new HttpClient { BaseAddress = app.BaseAddress };
        var codex = app.Store.Create("ws", PermissionLevel.Command, "", "코덱스", shape: r => r with { Engine = RoomEngines.Codex });
        foreach (var handler in Handlers)
        {
            await GetAsync(client, app.Room("클로드"), handler);
            await GetAsync(client, codex, handler);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/Room/000000000000?handler={handler}")).StatusCode);
        }
    }

    /// <summary>고르는 목록 셋. 허용 목록에서 빠진 지금 모델도 (다시 고를 수는 없게) 보인다.</summary>
    [Fact]
    public async Task Info_Choices_IncludeGoneModel()
    {
        using var client = new HttpClient { BaseAddress = app.BaseAddress };
        var room = app.Store.Create("ws", PermissionLevel.Command, "gone-model", "정보");
        var info = await GetAsync(client, room, "InfoJson");
        IEnumerable<(string, string)> Choices(string list) => info[list]!.AsArray().Select(o => ((string)o!["value"]!, (string)o["label"]!));
        var allowed = app.Services.GetRequiredService<IOptions<ChatOptions>>().Value.ModelList;
        Assert.Equal([.. allowed.Select(m => (m, m)), ("gone-model", "gone-model (허용 목록에 없음)")], Choices("models"));
        Assert.Equal([("", "기본"), ("low", "low (빠름)"), ("medium", "medium"), ("high", "high"), ("xhigh", "xhigh"), ("max", "max (가장 깊게)")], Choices("efforts"));
        Assert.Equal([("Read", "읽기"), ("Command", "명령"), ("App", "앱")], Choices("levels"));
        Assert.Equal(("gone-model", "", "Command"), ((string)info["model"]!, (string)info["effort"]!, (string)info["level"]!));
        Assert.True((bool)info["models"]!.AsArray().Single(o => (string)o!["value"]! == "gone-model")!["disabled"]!);
        Assert.Equal((Path.Combine(app.Dir, "ws"), room.SessionId), ((string)info["folder"]!, (string)info["session"]!));
    }

    /// <summary>비교 화면: 이 방의 실행만, 지적은 한 줄씩 · 나머지는 따로, 같은 지적을 다시 판정했으면 마지막 것.</summary>
    [Fact]
    public async Task Opinions_OwnRunsOnly_FindingsAndLatestVerdicts()
    {
        var room = await RunRecords.RoomAsync(app, "비교", "aa00000001", two: true);
        await RunRecords.RoomAsync(app, "남의 방", "aa00000002", two: false);
        using var client = new HttpClient { BaseAddress = app.BaseAddress };
        foreach (var bad in new[] { "&run=aa00000002", "&run=", "" })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/Room/{room.Id}?handler=OpinionsJson{bad}")).StatusCode);

        var data = await GetAsync(client, room, "OpinionsJson&run=aa00000001");
        Assert.Equal(("review_main", "까닭"), ((string)data["mode"]!, (string)data["reason"]!));
        var answers = data["answers"]!.AsArray();
        Assert.Equal([1, 2, 3], answers.Select(a => (int)a!["step"]!));
        Assert.Equal(["1-F1", "1-F2"], answers[0]!["findings"]!.AsArray().Select(f => (string)f!["id"]!));
        Assert.Contains("자세한 까닭", (string)answers[0]!["findings"]![0]!["html"]!);
        var rest = (string)answers[0]!["html"]!;
        Assert.Contains("총 2건(critical 0 / major 1 / minor 1 / nit 0)", rest); // 지적을 빼고 그려도 수는 그대로
        Assert.Contains("자료 요청 1-N1", rest);
        Assert.DoesNotContain("널 참조", rest);
        Assert.Null(answers[1]!["findings"]);
        Assert.True((bool)answers[1]!["fold"]!);
        Assert.True((bool)answers[2]!["failed"]!);
        Assert.Contains("Timeout", (string)answers[2]!["html"]!);
        var verdicts = data["verdicts"]!.AsArray();
        Assert.Equal([("채택", 1), ("기각", 1), ("부분 채택", 0), ("보충", 1)], verdicts.Select(v => ((string)v!["label"]!, v["steps"]!.AsArray().Count)));
        Assert.True((bool)verdicts[3]!["request"]!);
        Assert.NotNull(data["line"]);
    }

    [Fact]
    public async Task Connections_NeverSendSecretValues()
    {
        var file = Path.Combine(app.Dir, "ws", ".mcp.json");
        var before = File.ReadAllText(file);
        File.WriteAllText(file, """
            {"mcpServers":{"hb-orchestration":{"command":"dotnet","args":["x.dll"]},
            "local":{"command":"node","args":["a.js"],"env":{"KEY":"SECRET-ENV"}},
            "web":{"type":"http","url":"https://example.com/mcp","headers":{"Authorization":"SECRET-HEADER"}}}}
            """);
        try
        {
            using var client = new HttpClient { BaseAddress = app.BaseAddress };
            var data = await GetAsync(client, app.Room("연결"), "ConnectionsJson");
            var names = data["connections"]!.AsArray().Select(c => (string)c!["name"]!).ToList();
            Assert.Contains("local", names);
            Assert.Contains("web", names);
            Assert.DoesNotContain("SECRET", data.ToJsonString());
        }
        finally { File.WriteAllText(file, before); }
    }
}

/// <summary>React 화면의 곁칸을 실제 브라우저로.</summary>
public sealed class ReactSideTests(ChatApp app, ChatBrowser browser) : IClassFixture<ChatApp>, IClassFixture<ChatBrowser>
{
    private RoomHub Hub => app.Services.GetRequiredService<RoomHub>();
    private Room CommandRoom(string title) => app.Store.Create("ws", PermissionLevel.Command, "opus", title);

    private async Task<ChatPage> OpenAsync(Room room, string tab)
    {
        var page = await browser.OpenAsync(app.NewUrl("/Room/" + room.Id), 1440, 900, ".hdr-title");
        await ReactScreenTests.TabAsync(page, tab);
        return page;
    }

    private static Task ClickAsync(ChatPage page, string selector, string? text = null) => ReactScreenTests.ClickAsync(page, selector, text);

    private static Task SelectAsync(ChatPage page, string selector, string value) =>
        page.EvalAsync($"(() => {{ const e = document.querySelector({ReactScreenTests.Js(selector)}); e.value = {ReactScreenTests.Js(value)}; e.dispatchEvent(new Event('change', {{ bubbles: true }})); }})()");

    private static Task KeyAsync(ChatPage page, string selector, string key) =>
        page.EvalAsync($"document.querySelector({ReactScreenTests.Js(selector)}).dispatchEvent(new KeyboardEvent('keydown', {{ key: '{key}', bubbles: true, cancelable: true }}))");

    /// <summary>지금까지 부른 처리기 이름들 (받기만 — POST도 들어간다).</summary>
    private const string Calls = "performance.getEntriesByType('resource').map(e => new URL(e.name).searchParams.get('handler')).filter(Boolean)";

    [ReactFact]
    public async Task Tabs_KeysMove_RememberedAndOnlyShownTabLoads()
    {
        var room = CommandRoom("탭");
        await using var page = await OpenAsync(room, "steps");
        await page.WaitForAsync("document.querySelector('[data-tab=browser]')", "명령 방의 브라우저 탭");
        await page.WaitForAsync($"{Calls}.filter(h => h === 'InfoJson').length >= 2", "붙은 뒤 한 번 더 받기"); // 이게 탭을 연 뒤에 오면 그 탭도 두 번 받는다
        await page.EvalAsync("performance.clearResourceTimings()");
        await KeyAsync(page, "[data-tab=steps]", "ArrowUp");
        Assert.Equal("subs", await page.EvalAsync<string>("document.activeElement.dataset.tab"));
        await KeyAsync(page, "[data-tab=subs]", "ArrowUp"); // 맨 위에서 위는 맨 아래
        Assert.Equal("info", await page.EvalAsync<string>("document.activeElement.dataset.tab"));
        await KeyAsync(page, "[data-tab=info]", "ArrowDown");
        await KeyAsync(page, "[data-tab=subs]", "End");
        Assert.Equal("info", await page.EvalAsync<string>("document.activeElement.dataset.tab"));
        await KeyAsync(page, "[data-tab=info]", "Home");
        Assert.Equal("subs", await page.EvalAsync<string>("document.activeElement.dataset.tab"));
        await KeyAsync(page, "[data-tab=subs]", "ArrowDown");
        await KeyAsync(page, "[data-tab=steps]", "ArrowRight"); // 세로 줄이라 옆 화살표는 받지 않는다
        Assert.Equal("steps", await page.EvalAsync<string>("document.activeElement.dataset.tab"));
        await ClickAsync(page, "[data-tab=runs]");
        await page.WaitForAsync("document.querySelector('#panel-runs')?.textContent.includes('실행(run_mode)이 없어요')", "외부 실행");
        Assert.Equal("SideRunsJson", await page.EvalAsync<string>($"{Calls}.filter(h => ['SideRunsJson', 'AttachmentsJson', 'DocsJson', 'ChangesJson', 'ConnectionsJson'].includes(h)).join()"));

        // 닫고 다른 방을 열어도 닫힌 채 · 같은 탭
        await page.EvalAsync("document.querySelector('[data-tab=runs]').focus()");
        await KeyAsync(page, "[data-tab=runs]", "Escape");
        await page.WaitForAsync("document.querySelector('.dock-host').hidden && document.activeElement.matches('.dock-btn')", "Esc로 닫고 초점은 단추로");
        await using var read = await browser.OpenAsync(app.NewUrl("/Room/" + app.Room("읽기 방").Id), 1440, 900, ".hdr-title");
        Assert.True(await read.EvalAsync<bool>("document.querySelector('.dock-host').hidden"));
        await ClickAsync(read, ".dock-btn");
        await read.WaitForAsync("document.querySelector('[data-tab=runs]').ariaSelected === 'true' && !document.querySelector('#panel-runs').hidden", "기억한 탭");
        Assert.False(await read.EvalAsync<bool>("!!document.querySelector('[data-tab=browser]')")); // 읽기 방에는 없다
        page.AssertNoErrors();
        read.AssertNoErrors();
    }

    /// <summary>실행 줄에서 비교 화면을 열어 답 · 판정을 보고 그 자리로 돌아간다. 곁칸이 좁으면 세로로 쌓이고 대화 칸은 480px을 지킨다.</summary>
    [ReactFact]
    public async Task Opinions_OpenFromTalk_FitEveryWidth_AndGoBack()
    {
        var room = await RunRecords.RoomAsync(app, "나란히", "aa00000003", two: true);
        await using var page = await OpenAsync(room, "info");
        await page.WaitForAsync("document.querySelector('.run-start [data-run]')", "실행 줄");
        await ClickAsync(page, ".run-start [data-run]");
        await page.WaitForAsync("document.querySelectorAll('#panel-runs .op').length === 4", "답 셋과 판정");
        const string Tops = "new Set([...document.querySelectorAll('.op:not(.judged)')].map(e => Math.round(e.getBoundingClientRect().top))).size";
        var shots = Environment.GetEnvironmentVariable("HB_SHOTS");
        foreach (var (width, rows) in new[] { (1920, 2), (1440, 2), (1185, 3), (1121, 3), (1120, 3), (760, 3), (320, 3) })
        {
            await page.ResizeAsync(width, 900);
            await page.WaitForAsync($"innerWidth === {width}", $"{width}");
            if (width is 1120) // 좁은 구간에 들어서면 닫힌 채 시작한다 — 닫히기 전에 누르면 여는 것이 아니라 닫는다
            {
                await page.WaitForAsync("document.querySelector('.dock-btn').getAttribute('aria-expanded') === 'false'", "저절로 닫힌 곁칸");
                await ClickAsync(page, ".dock-btn");
            }
            await page.WaitForAsync("document.querySelector('.op')?.offsetParent", $"{width} 비교 화면");
            await page.WaitForAsync($"{Tops} === {rows}", $"{width}: 답이 {rows}줄로 놓임");
            Assert.True(await page.EvalAsync<bool>("document.documentElement.scrollWidth <= innerWidth && [...document.querySelectorAll('#panel-runs .scroll, .op')].every(e => e.scrollWidth <= e.clientWidth)"), $"{width}: 가로로 넘침");
            if (width > 1120) Assert.True(await page.EvalAsync<bool>("document.querySelector('.main').clientWidth >= 480"), $"{width}: 대화 칸이 좁음");
            if (shots is not null) await page.ScreenshotAsync(Path.Combine(shots, $"opinions-{width}.png"));
        }
        await page.ResizeAsync(1440, 900);
        await page.WaitForAsync("innerWidth === 1440 && document.querySelector('.op')?.offsetParent", "넓은 창");
        Assert.Equal("major채택", await page.EvalAsync<string>("[...document.querySelector('.op-row summary').querySelectorAll('.sev, .mark')].map(e => e.textContent).join('')"));
        await ClickAsync(page, ".op-row summary");
        Assert.True(await page.EvalAsync<bool>("document.querySelector('.op-row').open && document.querySelector('.op-row .body').textContent.includes('자세한 까닭')"));
        await ClickAsync(page, ".op > .link");
        Assert.False(await page.EvalAsync<bool>("!!document.querySelector('.op-text.part')"));
        if (shots is not null)
        {
            await page.EvalAsync("document.documentElement.dataset.theme = 'light'");
            await page.ScreenshotAsync(Path.Combine(shots, "opinions-light.png"));
        }
        await ClickAsync(page, ".judged header .link");
        await page.WaitForAsync("document.querySelector('.run-start.hit')", "대화의 그 자리");
        await ClickAsync(page, "#panel-runs .btn", "← 목록");
        await page.WaitForAsync("document.querySelector('#panel-runs .rows .link')?.offsetParent && !document.querySelector('.dock-host.wide')", "목록");
        page.AssertNoErrors();
    }

    /// <summary>비교 화면 본문도 문서처럼: 코드 복사, 바깥 링크는 새 창, 목차는 그 답 안에서, 상대 경로는 넘어가지 않는다.</summary>
    [ReactFact]
    public async Task Opinions_BodyLinksAndCopy()
    {
        var room = app.Room("본문", ChatApp.User("리뷰해 줘", 0), ChatApp.Tool("mcp__hb-orchestration__run_mode", new System.Text.Json.Nodes.JsonObject { ["mode"] = "review_main" }, 1),
            ChatLines.Result("t1", "runId: aa00000005\n### 1. 답", 50));
        await ChatLines.RunRecordAsync(app, "aa00000005", "[안](#there) [옆](docs/a.md) [밖](https://example.com/)\n\n```cs\nvar x = 1;\n```\n\n## there", ChatApp.Base.AddSeconds(5));
        await using var page = await OpenAsync(room, "runs");
        await page.WaitForAsync("document.querySelector('#panel-runs .rows .link')", "실행 목록");
        await ClickAsync(page, "#panel-runs .rows .link");
        await page.WaitForAsync("document.querySelector('.op .copy')", "코드 복사 단추");
        await page.EvalAsync("(() => { window.opened = []; window.open = (u) => { opened.push(u); }; navigator.clipboard.writeText = (t) => { window.copied = t; return Promise.resolve(); }; window.here = 1; })()");
        await ClickAsync(page, ".op .copy");
        Assert.Equal("var x = 1;", await page.EvalAsync<string>("(window.copied ?? '').trim()"));
        foreach (var name in new[] { "안", "옆", "밖" }) await ClickAsync(page, ".op .body a", name);
        await Task.Delay(300);
        Assert.Equal("https://example.com/", await page.EvalAsync<string>("(window.opened ?? ['넘어감']).join()"));
        Assert.True(await page.EvalAsync<bool>("window.here === 1 && location.pathname.startsWith('/Room/')"));
        page.AssertNoErrors();
    }

    /// <summary>답 하나 · 판정 없음: 목록에서 열면 두 칸이고 남긴 판정이 없다고 보인다.</summary>
    [ReactFact]
    public async Task Opinions_OneAnswer_NoVerdictYet()
    {
        var room = await RunRecords.RoomAsync(app, "하나", "aa00000004", two: false);
        await using var page = await OpenAsync(room, "runs");
        await page.WaitForAsync("document.querySelector('#panel-runs .rows .link')", "실행 목록");
        await ClickAsync(page, "#panel-runs .rows .link");
        await page.WaitForAsync("document.querySelectorAll('.op').length === 2 && document.querySelector('.judged').textContent.includes('아직 남긴 판정이 없어요')", "답과 빈 판정");
        Assert.True(await page.EvalAsync<bool>("document.querySelector('.op').getBoundingClientRect().top === document.querySelector('.judged').getBoundingClientRect().top"));
        page.AssertNoErrors();
    }

    /// <summary>설정을 바꿔도 방을 다시 열지 않고, 쓰던 글은 턴이 끝나 다시 받아도 남는다.</summary>
    [ReactFact]
    public async Task Info_SaveKeepsScreen_DraftSurvivesTurnEnd_StaleLevelRefused()
    {
        var room = CommandRoom("설정");
        await using var page = await OpenAsync(room, "info");
        await page.WaitForAsync("document.querySelector('[name=level]')?.value === 'Command'", "방 정보");
        await page.EvalAsync("document.querySelector('.hdr-title').mark = 1; performance.clearResourceTimings()");
        await ReactScreenTests.TypeAsync(page, "[name=title]", "쓰던 제목");
        Hub.Send(room.Id, "hello");
        await page.WaitForAsync($"{Calls}.includes('InfoJson')", "턴 끝에 다시 받음", ChatPage.TurnWait);
        Assert.Equal("쓰던 제목", await page.EvalAsync<string>("document.querySelector('[name=title]').value"));
        await ClickAsync(page, ".side-form .btn", "제목 바꾸기");
        await page.WaitForAsync("document.querySelector('.hdr-title').textContent === '쓰던 제목'", "새 제목");

        await SelectAsync(page, "[name=effort]", "high");
        await SelectAsync(page, "[name=level]", "Read");
        await ClickAsync(page, ".side-form .btn", "설정 바꾸기");
        await page.WaitForAsync("!document.querySelector('[data-tab=browser]') && document.querySelector('[name=level]').value === 'Read'", "읽기로 내려감");
        Assert.Equal((PermissionLevel.Read, "high"), (app.Store.Get(room.Id)!.Level, app.Store.Get(room.Id)!.Effort));
        Assert.True(await page.EvalAsync<bool>("document.querySelector('.hdr-title').mark === 1")); // 같은 화면 그대로

        // 고르는 사이 다른 곳에서 단계가 바뀌었으면 거절하고 지금 값을 보인다
        await SelectAsync(page, "[name=level]", "App");
        app.Store.Update(room.Id, r => r with { Level = PermissionLevel.Command });
        await ClickAsync(page, ".side-form .btn", "설정 바꾸기");
        await page.WaitForAsync("document.querySelector('#panel-info .error-line')?.textContent.includes('다른 곳에서') && document.querySelector('[name=level]').value === 'Command'", "거절과 지금 값");
        Assert.Equal(PermissionLevel.Command, app.Store.Get(room.Id)!.Level);
    }

    [ReactFact]
    public async Task Connections_ToggleSaves()
    {
        var room = app.Room("켜고 끄기");
        await using var page = await OpenAsync(room, "mcp");
        const string box = "[data-mcp=hb-orchestration] .switch";
        await page.WaitForAsync($"document.querySelector('{box}')?.checked", "켜져 있음");
        await ClickAsync(page, box);
        await page.WaitForAsync($"!document.querySelector('{box}').checked && !document.querySelector('{box}').disabled", "꺼짐");
        Assert.Contains("hb-orchestration", app.Store.Get(room.Id)!.McpOff);
        page.AssertNoErrors();
    }

    /// <summary>확인(최대 30초)은 그 연결의 단추만 잠그고, 오류는 이름을 붙여 보인다.</summary>
    [ReactFact]
    public async Task Connections_ProbeDoesNotLockSwitches()
    {
        var room = app.Room("확인");
        await using var page = await OpenAsync(room, "mcp");
        const string item = "[data-mcp=hb-orchestration]";
        await page.WaitForAsync($"document.querySelector('{item} .mcp-state .btn')", "연결 목록");
        await page.EvalAsync("(() => { const real = fetch; window.fetch = (u, o) => String(u).includes('handler=McpProbe') ? new Promise((_, no) => { window.failProbe = () => no(new TypeError('x')); }) : real(u, o); })()");
        await ClickAsync(page, $"{item} .mcp-state .btn", "확인");
        await page.WaitForAsync($"document.querySelector('{item} .mcp-state .btn').textContent === '확인 중…'", "확인 중");
        await ClickAsync(page, $"{item} .switch");
        await page.WaitForAsync($"!document.querySelector('{item} .switch').checked && !document.querySelector('{item} .switch').disabled", "확인 중에도 꺼짐");
        Assert.Contains("hb-orchestration", app.Store.Get(room.Id)!.McpOff);
        await page.EvalAsync("window.failProbe()");
        await page.WaitForAsync("document.querySelector('#panel-mcp .error-line')?.textContent.startsWith('hb-orchestration: ')", "이름 붙은 오류");
        page.AssertNoErrors();
    }

    /// <summary>저장한 값은 새 정보가 늦게 와도 바로 보인다.</summary>
    [ReactFact]
    public async Task Info_SavedValuesShowBeforeReload()
    {
        var room = CommandRoom("옛 제목");
        await using var page = await OpenAsync(room, "info");
        await page.WaitForAsync("document.querySelector('[name=title]')?.value === '옛 제목'", "방 정보");
        await page.EvalAsync("(() => { const real = fetch; window.fetch = (u, o) => String(u).includes('handler=InfoJson') ? new Promise(() => {}) : real(u, o); })()");
        await ReactScreenTests.TypeAsync(page, "[name=title]", "새 제목 ");
        await ClickAsync(page, ".side-form .btn", "제목 바꾸기");
        await page.WaitForAsync("document.querySelector('[name=title]').value === '새 제목' && !document.querySelector('[name=title]').readOnly", "제목");
        await SelectAsync(page, "[name=effort]", "high");
        await ClickAsync(page, ".side-form .btn", "설정 바꾸기");
        await page.WaitForAsync("document.querySelector('[name=effort]').value === 'high' && !document.querySelector('[name=effort]').disabled && [...document.querySelectorAll('.side-form .btn')].every(b => b.disabled)", "강도 — 바꿀 것 없음");
        Assert.Equal(("새 제목", "high"), (app.Store.Get(room.Id)!.Title, app.Store.Get(room.Id)!.Effort));
        page.AssertNoErrors();
    }

    /// <summary>폴더 이름에 주소 기호(# · %)가 있어도 본문 속 상대 링크를 따라간다.</summary>
    [ReactFact]
    public async Task Docs_LinkInFolderWithUrlSigns()
    {
        var docs = Path.Combine(app.Dir, "ws", "C# 100%", "docs");
        Directory.CreateDirectory(Path.Combine(docs, "plans"));
        Directory.CreateDirectory(Path.Combine(docs, "worklog"));
        try
        {
            File.WriteAllText(Path.Combine(docs, "plans", "2026-01-03_기호.md"), "# 기호 계획\n");
            File.WriteAllText(Path.Combine(docs, "worklog", "2026-01-03_기호.md"), "# 기호 로그\n\n[계획](../plans/2026-01-03_기호.md) [깨진 주소](http//[.md)\n");
            await using var page = await OpenAsync(app.Room("기호 문서"), "docs");
            await page.WaitForAsync("document.querySelector('[data-doc$=\"worklog/2026-01-03_기호.md\"]')", "문서 목록");
            await ClickAsync(page, "[data-doc$=\"worklog/2026-01-03_기호.md\"]");
            await page.WaitForAsync("document.querySelector('.md h1')?.textContent === '기호 로그'", "로그");
            await ClickAsync(page, ".md a", "계획");
            await page.WaitForAsync("document.querySelector('.md h1')?.textContent === '기호 계획'", "링크로 연 계획서");
            page.AssertNoErrors();
        }
        finally { Directory.Delete(Path.Combine(app.Dir, "ws", "C# 100%"), recursive: true); }
    }

    [ReactFact]
    public async Task Docs_OpenFollowLinkAndBack()
    {
        var docs = Path.Combine(app.Dir, "ws", "docs");
        Directory.CreateDirectory(Path.Combine(docs, "plans"));
        Directory.CreateDirectory(Path.Combine(docs, "worklog"));
        File.WriteAllText(Path.Combine(docs, "plans", "2026-01-02_일감.md"), "# 일감 계획\n\n[끝으로](#the-end)\n\n" + string.Concat(Enumerable.Repeat("줄\n\n", 100)) + "## The end\n");
        File.WriteAllText(Path.Combine(docs, "worklog", "2026-01-02_일감.md"), "# 일감 로그\n\n[계획](../plans/2026-01-02_일감.md) <script>window.bad = 1</script> [위험](javascript:alert(1))\n\n한 줄 `code`\n\n```cs\nvar 글 = \"가나다\";\n```\n");
        var room = app.Room("문서");
        await using var page = await OpenAsync(room, "docs");
        await page.WaitForAsync("document.querySelector('.docs-folder[open] [data-doc$=\"plans/2026-01-02_일감.md\"]')", "문서 목록");
        await ClickAsync(page, "[data-doc$=\"worklog/2026-01-02_일감.md\"]");
        await page.WaitForAsync("document.querySelector('.md h1')?.textContent === '일감 로그' && document.querySelector('.dock-host.wide')", "로그 본문");
        await ReactScreenTests.AssertCodeFontAsync(page, ".md");
        if (Environment.GetEnvironmentVariable("HB_SHOTS") is { } shots) await page.ScreenshotAsync(Path.Combine(shots, "docs-code.png"));
        await ClickAsync(page, ".md a", "계획");
        await page.WaitForAsync("document.querySelector('.md h1')?.textContent === '일감 계획'", "링크로 연 계획서");
        await ClickAsync(page, ".md a", "끝으로");
        await page.WaitForAsync("document.querySelector('.md').closest('.scroll').scrollTop > 100", "본문 안 이동");
        // 다른 탭에 다녀와도 읽던 자리 그대로
        await ReactScreenTests.TabAsync(page, "runs");
        await page.WaitForAsync("!document.querySelector('.dock-host.wide')", "다른 탭");
        await ReactScreenTests.TabAsync(page, "docs");
        await page.WaitForAsync("document.querySelector('.md').closest('.scroll').scrollTop > 100", "읽던 자리");
        // 턴이 끝나도 읽던 본문은 그대로
        await page.EvalAsync("document.querySelector('.docs-body').mark = 1; performance.clearResourceTimings()");
        Hub.Send(room.Id, "say 1");
        await page.WaitForAsync("[...document.querySelectorAll('.history .msg.conductor .body')].some(b => b.textContent.trim() === 'say-1')", "턴 끝", ChatPage.TurnWait);
        await page.WaitForAsync($"{Calls}.includes('InfoJson')", "턴 끝에 다시 받음", ChatPage.TurnWait);
        Assert.True(await page.EvalAsync<bool>("document.querySelector('.docs-body')?.mark === 1 && document.querySelector('.md').closest('.scroll').scrollTop > 100"));
        await ClickAsync(page, "#panel-docs .btn", "← 목록");
        await page.WaitForAsync("!document.querySelector('.md') && document.querySelector('.docs-folder').offsetParent", "목록");
        await ClickAsync(page, ".docs-folder summary");
        await page.WaitForAsync("!document.querySelector('.docs-folder').open", "접음");
        Assert.False(await page.EvalAsync<bool>("!!window.bad"));
        page.AssertNoErrors();
    }

    /// <summary>문서 본문의 도표 · 차트는 말풍선처럼 그리고, 위젯 · 슬라이드는 코드 그대로. 문법 오류는 이유 한 줄 + 코드.</summary>
    [ReactFact]
    public async Task Docs_DrawsMermaidAndChart_WidgetStaysCode()
    {
        var plans = Path.Combine(app.Dir, "ws", "DocsDraw", "docs", "plans");
        Directory.CreateDirectory(plans);
        File.WriteAllText(Path.Combine(plans, "2026-01-04_도표.md"),
            "# 도표 본문\n\n```mermaid\nflowchart LR\n  A[문서 시작] --> B[끝]\n```\n\n```mermaid\nflowchart LR\n  A -->\n```\n\n" +
            "```chart\n{\"type\":\"bar\",\"data\":{\"labels\":[\"가\",\"나\"],\"datasets\":[{\"label\":\"값\",\"data\":[1,2]}]}}\n```\n\n" +
            "```widget\n<p>위젯</p>\n```\n\n```slides\n{\"slides\":[{\"title\":\"장\"}]}\n```\n");
        await using var page = await OpenAsync(app.Room("문서 도표"), "docs");
        await page.WaitForAsync("document.querySelector('[data-doc$=\"2026-01-04_도표.md\"]')", "문서 목록");
        await ClickAsync(page, "[data-doc$=\"2026-01-04_도표.md\"]");
        await page.WaitForAsync("document.querySelector('.docs-body iframe.mermaid-frame') && document.querySelector('.docs-body .widget.mermaid .widget-note') && document.querySelector('.docs-body iframe.chart-frame')",
            "문서 도표 · 오류 한 줄 · 차트");

        Assert.Equal("", await page.EvalAsync<string>("document.querySelector('.docs-body iframe.mermaid-frame').getAttribute('sandbox')"));
        var srcdoc = await page.EvalAsync<string>("document.querySelector('.docs-body iframe.mermaid-frame').srcdoc");
        Assert.Contains("문서 시작", srcdoc);
        Assert.DoesNotContain("<script", srcdoc);
        Assert.Contains("Parse error", await page.EvalAsync<string>("document.querySelector('.docs-body .widget.mermaid .widget-note').dataset.note"));
        Task<string> Bar(string kind) => page.EvalAsync<string>($"getComputedStyle(document.querySelector('.docs-body .widget.{kind} .widget-bar'), '::before').content");
        Assert.Equal(("\"문서 글로 앱이 그린 도표\"", "\"문서 데이터로 앱이 그린 차트\""), (await Bar("mermaid"), await Bar("chart")));
        // 위젯 · 슬라이드는 말풍선 전용 — 문서에서는 코드 블록 그대로
        Assert.Equal(2, await page.EvalAsync<int>("document.querySelectorAll('.docs-body pre > code.language-widget, .docs-body pre > code.language-slides').length"));
        Assert.Equal(0, await page.EvalAsync<int>("document.querySelectorAll('.docs-body .widget.slides, .docs-body iframe:not(.mermaid-frame):not(.chart-frame)').length"));
        page.AssertNoErrors();
    }

    /// <summary>문서 목록을 열어 둔 채 턴이 끝나면 '이 방에서 다룬 문서'를 다시 받는다.</summary>
    [ReactFact]
    public async Task Docs_TurnEnd_RefreshesRoomList()
    {
        var plan = Path.Combine(Directory.CreateDirectory(Path.Combine(app.Dir, "ws", "Turn", "docs", "plans")).FullName, "2026-01-05_턴-끝.md");
        File.WriteAllText(plan, "# 턴 끝");
        var room = app.Room("문서 턴", ChatApp.User("q", 0), ChatApp.Conductor("first", 1));
        await using var page = await OpenAsync(room, "docs");
        await page.WaitForAsync("document.querySelector('#panel-docs').textContent.includes('이 방에서 다룬 계획서 · 로그가 없어요.') && document.querySelector('.docs-folder').open", "빈 방 목록");

        // 이 턴에 지휘자가 그 계획서를 읽은 것으로 — 턴이 끝나며 붙는 줄 앞에 둔다
        File.AppendAllText(app.TranscriptPath(room.SessionId), ChatApp.Tool("Read", new JsonObject { ["file_path"] = plan }, 2) + "\n");
        Hub.Send(room.Id, "say 1");
        await page.WaitForAsync("[...document.querySelectorAll('#panel-docs [data-doc]')].some(a => a.dataset.doc.endsWith('2026-01-05_턴-끝.md') && !a.closest('details'))", "턴 끝에 방 목록 갱신", ChatPage.TurnWait);
        Assert.False(await page.EvalAsync<bool>("document.querySelector('.docs-folder').open")); // 방 목록이 생겨 접힘
        page.AssertNoErrors();
    }

    /// <summary>앱이 전한 다른 방의 글은 '나'로 보이지 않는다 — 기록에서도, 그 글로 시작한 진행 중인 턴에서도. 인용하면 누구의 글인지 같이 간다.</summary>
    [ReactFact]
    public async Task RelayedText_IsNeverMyBubble()
    {
        var room = app.Room("전한 글", ChatApp.User("내가 쓴 말", 0), ChatApp.Conductor("답", 1),
            ChatApp.User(RoomRelay.ReportHead + " 1건 — 자료입니다.\n\n> 다 했습니다", 2), ChatApp.Conductor("받음", 3));
        await using var page = await OpenAsync(room, "info");
        await page.WaitForAsync("document.querySelector('.history .relay')", "기록");
        Assert.Equal(1, await page.EvalAsync<int>("document.querySelectorAll('.msg.user').length"));
        Assert.Equal("하위 방 보고", await page.EvalAsync<string>("document.querySelector('.history .relay').ariaLabel"));
        await ClickAsync(page, ".history .relay .reply");
        await page.WaitForAsync("document.querySelector('.tag')", "인용 칩");
        Assert.Matches(@"^하위 방 보고 \d\d-\d\d \d\d:\d\d: .*다 했습니다", await page.EvalAsync<string>("document.querySelector('.tag').textContent"));
        Assert.Null(Hub.Send(room.Id, RoomRelay.SendHead + " 자료입니다.\n\nsleep"));
        await page.WaitForAsync("[...document.querySelectorAll('.relay')].some(e => e.ariaLabel === '총괄 방 전달')", "진행 중인 턴", ChatPage.TurnWait);
        Assert.Equal(1, await page.EvalAsync<int>("document.querySelectorAll('.msg.user').length"));
        Hub.Stop(room.Id);
        page.AssertNoErrors();
    }

    /// <summary>곁칸 위에 놓은 파일도 첨부된다 (브라우저가 그 파일을 열지 않는다). 올린 것은 첨부 탭에 바로 보인다.</summary>
    [ReactFact]
    public async Task Attachments_DropOnDock_ShowsInTabAtOnce()
    {
        await using var page = await OpenAsync(app.Room("곁칸에 놓기"), "files");
        await page.WaitForAsync("document.querySelector('#panel-files').textContent.includes('아직 올린 첨부가 없어요') && document.querySelector('.island .menu')", "빈 첨부 탭");
        await page.EvalAsync("window.fire = (kind) => { const d = new DataTransfer(); d.items.add(new File(['x'], 'note.txt', { type: 'text/plain' })); " +
            "const e = new DragEvent(kind, { dataTransfer: d, bubbles: true, cancelable: true }); document.querySelector('#panel-files').dispatchEvent(e); return e.defaultPrevented; }; 0");
        Assert.True(await page.EvalAsync<bool>("fire('dragover')"));
        await page.WaitForAsync("document.querySelector('.main.dropping')", "놓을 수 있다는 표시");
        await page.EvalAsync("fire('dragleave')"); // 창 밖으로
        await page.WaitForAsync("!document.querySelector('.main.dropping')", "표시 지움");
        Assert.True(await page.EvalAsync<bool>("fire('drop')"));
        await page.WaitForAsync("document.querySelector('.attach-chip') && document.querySelectorAll('#panel-files li').length === 1", "칩 · 첨부 탭");
        page.AssertNoErrors();
    }

    /// <summary>큰 토큰 수는 끊어 읽히게 — 999,500은 "1000K"가 아니라 "1M".</summary>
    [ReactFact]
    public async Task Info_RoundsTokensUpToMillion()
    {
        var room = app.Room("토큰");
        app.Store.Update(room.Id, r => r with { ContextTokens = 999_500, ContextWindow = 1_000_000 });
        await using var page = await OpenAsync(room, "info");
        await page.WaitForAsync("document.querySelector('#panel-info')?.textContent.includes('1M / 1M')", "컨텍스트");
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task Attachments_ImageOpensLarge_EscClosesOnlyImage()
    {
        var room = app.Room("첨부");
        var folder = Attachments.Folder(Path.Combine(app.Dir, "data"), room.Id);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "그림 1.png"), Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="));
        File.WriteAllText(Path.Combine(folder, "글.txt"), "글");
        await using var page = await OpenAsync(room, "files");
        await page.WaitForAsync("document.querySelectorAll('#panel-files li').length === 2", "첨부 둘");
        await ClickAsync(page, "#panel-files a", "그림 1.png");
        await page.WaitForAsync("document.querySelector('dialog[open] img')?.naturalWidth === 1", "크게 보기");
        Assert.True(await page.EvalAsync<bool>("document.querySelector('dialog').parentElement === document.body")); // 곁칸이 숨어도 보인다
        await KeyAsync(page, "dialog", "Escape"); // 곁칸은 그대로 (브라우저가 dialog를 닫는 일은 진짜 키에서만 한다)
        Assert.False(await page.EvalAsync<bool>("document.querySelector('.dock-host').hidden"));
        await ClickAsync(page, ".shot-x");
        await page.WaitForAsync("!document.querySelector('dialog')", "닫힘");
        page.AssertNoErrors();
    }

    /// <summary>진짜 PowerShell: 치고 · 숨겼다 다시 보고 · 중지하고 · 닫는다.</summary>
    [ReactFact]
    public async Task Terminal_TypeHideStopClose()
    {
        var room = CommandRoom("터미널");
        await using var page = await OpenAsync(room, "term");
        await page.WaitForAsync("document.querySelector('[data-shell=powershell]')", "셸 단추");
        await page.EvalAsync("document.querySelector('[data-shell=powershell]').focus()");
        await ClickAsync(page, "[data-shell=powershell]");
        await page.WaitForAsync("document.activeElement.matches('.xterm-helper-textarea')", "터미널에 초점", ChatPage.TurnWait);
        const string text = "[...document.querySelectorAll('.xterm-rows > div')].map(d => d.textContent).join('\\n')";
        await page.WaitForAsync($"{text}.includes('PS ')", "프롬프트", ChatPage.TurnWait);
        // 붙여넣기 — 1,000자가 넘는 글도 차례대로 (한글 · 이모지 포함)
        var line = "'가😀" + new string('x', 1500) + "'.Length\r";
        await page.EvalAsync($"(() => {{ const d = new DataTransfer(); d.setData('text/plain', {ReactScreenTests.Js(line)}); " +
            "document.querySelector('.xterm-helper-textarea').dispatchEvent(new ClipboardEvent('paste', { clipboardData: d, bubbles: true, cancelable: true })); })()");
        await page.WaitForAsync($"/^1503\\s*$/m.test({text})", "길이", ChatPage.TurnWait);
        await page.WaitForAsync("document.querySelector('[data-tab=term]').textContent === '1'", "도는 수");

        await KeyAsync(page, ".xterm-helper-textarea", "Escape"); // 터미널 속 Esc는 곁칸을 닫지 않는다
        Assert.False(await page.EvalAsync<bool>("document.querySelector('.dock-host').hidden"));
        await page.EvalAsync("document.querySelector('.xterm').mark = 1");
        await ReactScreenTests.TabAsync(page, "steps");
        await ReactScreenTests.TabAsync(page, "term");
        await page.WaitForAsync($"document.querySelector('.xterm').mark === 1 && /^1503\\s*$/m.test({text})", "숨겼다 보여도 그대로");

        await ClickAsync(page, "#panel-term .btn", "중지");
        await page.WaitForAsync("[...document.querySelectorAll('#panel-term .btn')].some(b => b.textContent === '닫기')", "중지됨", ChatPage.TurnWait);
        await ClickAsync(page, "#panel-term .btn", "닫기");
        await page.WaitForAsync("!document.querySelector('.xterm') && !document.querySelector('[data-term]')", "닫힘");
    }

    /// <summary>버퍼를 못 받으면 한 번만 알리고, 출력이 와도 요청을 되풀이하지 않는다.</summary>
    [ReactFact]
    public async Task Terminal_BufferFailure_AsksOnceUntilRetry()
    {
        var room = CommandRoom("터미널 실패");
        await using var page = await OpenAsync(room, "steps");
        var terminals = app.Services.GetRequiredService<Terminals>();
        Assert.Null(terminals.OpenShell(room.Id, "cmd", Path.Combine(app.Dir, "ws"), out var shell));
        await page.WaitForAsync("document.querySelector('[data-tab=term]').textContent === '1'", "도는 수");
        await page.EvalAsync("(() => { const real = fetch; window.tries = 0; window.broken = true; window.fetch = (u, o) => " +
            "String(u).includes('handler=Terminal&') && window.broken ? (window.tries++, Promise.reject(new TypeError('x'))) : real(u, o); })()");
        await ReactScreenTests.TabAsync(page, "term");
        await page.WaitForAsync("document.querySelector('.term-pane .error-line')", "못 받음 알림");
        for (var i = 0; i < 3; i++)
        {
            Assert.True(terminals.Write(room.Id, shell!.Id, Encoding.UTF8.GetBytes($"echo again{i}\r")));
            await Task.Delay(400);
        }
        Assert.Equal(1, await page.EvalAsync<int>("window.tries"));
        await page.EvalAsync("window.broken = false");
        await ClickAsync(page, ".term-pane .btn", "다시");
        await page.WaitForAsync("document.querySelector('.xterm-rows')?.textContent.includes('again2') && !document.querySelector('.term-pane .error-line')", "다시 받음", ChatPage.TurnWait);
        Assert.Null(terminals.Stop(room.Id, shell!.Id, "시험"));
        page.AssertNoErrors();
    }

    /// <summary>끝난 셸은 지난 출력을 보이기만 한다 — 초점 알림 같은 xterm.js의 대답도 보내지 않아 오류가 뜨지 않는다.</summary>
    [ReactFact]
    public async Task Terminal_EndedShell_SendsNothing()
    {
        var room = CommandRoom("끝난 셸");
        await using var page = await OpenAsync(room, "steps");
        var terminals = app.Services.GetRequiredService<Terminals>();
        Assert.Null(terminals.OpenShell(room.Id, "cmd", Path.Combine(app.Dir, "ws"), out var shell));
        Assert.True(terminals.Write(room.Id, shell!.Id, "echo ended& exit\r"u8));
        for (var i = 0; i < 100 && terminals.List(room.Id).Single().Running; i++) await Task.Delay(100);
        Assert.False(terminals.List(room.Id).Single().Running);
        await page.EvalAsync("(() => { const real = fetch; window.sent = 0; window.fetch = (u, o) => { if (String(u).includes('handler=TerminalInput')) window.sent++; return real(u, o); }; })()");
        await ReactScreenTests.TabAsync(page, "term");
        await page.WaitForAsync("document.querySelector('.xterm-rows')?.textContent.includes('ended')", "지난 출력", ChatPage.TurnWait);
        await page.EvalAsync("(() => { const t = document.querySelector('.xterm-helper-textarea'); t.focus(); t.blur(); t.focus(); })()");
        await Task.Delay(300);
        Assert.Equal(0, await page.EvalAsync<int>("window.sent"));
        Assert.False(await page.EvalAsync<bool>("!!document.querySelector('#panel-term .error-line')"));
        page.AssertNoErrors();
    }

    /// <summary>보고 있는 터미널은 새 터미널이 생겨도 그대로다. 셸 목록을 못 받으면 까닭과 다시 단추가 보인다.</summary>
    [ReactFact]
    public async Task Terminal_NewOneDoesNotStealView_ShellListFailureShown()
    {
        var room = CommandRoom("터미널 둘");
        var other = CommandRoom("셸 목록 실패");
        await using var page = await OpenAsync(room, "term");
        var terminals = app.Services.GetRequiredService<Terminals>();
        Assert.Null(terminals.OpenShell(room.Id, "cmd", Path.Combine(app.Dir, "ws"), out var first));
        const string pressed = "document.querySelector('[data-term][aria-pressed=true]')?.dataset.term";
        await page.WaitForAsync($"{pressed} === '{first!.Id}'", "첫 터미널");
        Assert.Null(terminals.OpenShell(room.Id, "cmd", Path.Combine(app.Dir, "ws"), out var second));
        await page.WaitForAsync("document.querySelectorAll('[data-term]').length === 2", "둘째 터미널");
        Assert.Equal(first.Id, await page.EvalAsync<string>(pressed));

        await page.EvalAsync("(() => { const real = fetch; window.broken = true; window.fetch = (u, o) => String(u).includes('handler=InfoJson') && window.broken ? Promise.reject(new TypeError('x')) : real(u, o); })()");
        await page.WaitForAsync($"document.querySelector('[data-room=\"{other.Id}\"]')", "방 목록");
        await ClickAsync(page, $"[data-room=\"{other.Id}\"]");
        await page.WaitForAsync("document.querySelector('#panel-term .error-line')?.textContent.includes('셸 목록')", "까닭");
        // 풀기와 누르기를 한 번에 — 화면이 방 정보를 스스로 다시 받기도 해서, 사이가 벌어지면 단추가 먼저 사라진다
        await page.EvalAsync("window.broken = false; [...document.querySelectorAll('#panel-term .error-line .btn')].find(b => b.textContent.trim() === '다시').click()");
        await page.WaitForAsync("document.querySelector('[data-shell]') && !document.querySelector('#panel-term .error-line')", "셸 단추");
        Assert.Null(terminals.Stop(room.Id, first.Id, "시험"));
        Assert.Null(terminals.Stop(room.Id, second!.Id, "시험"));
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task Browser_ShowsConductorPage()
    {
        using var site = new HttpListener();
        var port = FreePort();
        site.Prefixes.Add($"http://127.0.0.1:{port}/");
        site.Start();
        _ = Task.Run(async () =>
        {
            while (site.IsListening)
            {
                HttpListenerContext c;
                try { c = await site.GetContextAsync(); } catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
                c.Response.ContentType = "text/html; charset=utf-8";
                c.Response.Close(Encoding.UTF8.GetBytes("<title>시험 쪽</title><h1>안녕</h1>"), false);
            }
        });
        var room = CommandRoom("브라우저");
        var conductor = app.Services.GetRequiredService<AgentBrowser>();
        await using var page = await OpenAsync(room, "browser");
        await page.WaitForAsync("document.querySelector('.browser-state').textContent.includes('닫혀 있어요')", "닫힘");
        try
        {
            await conductor.OpenAsync(room.Id, $"http://127.0.0.1:{port}/", default);
            await page.WaitForAsync("document.querySelector('.browser-state').textContent.includes('시험 쪽') && document.querySelector('.browser-frame')?.naturalWidth > 100", "실시간 화면", ChatPage.TurnWait);
            await ReactScreenTests.TabAsync(page, "steps");
            await ReactScreenTests.TabAsync(page, "browser");
            await page.WaitForAsync("document.querySelector('.browser-frame')?.naturalWidth > 100", "다시 열어도 마지막 화면");
            // 턴이 끝나 다시 받는 동안에도 화면이 깜빡이지 않는다
            await page.EvalAsync("document.querySelector('.browser-frame').mark = 1; performance.clearResourceTimings()");
            Hub.Send(room.Id, "hello");
            await page.WaitForAsync($"{Calls}.includes('BrowserFrame')", "다시 받음", ChatPage.TurnWait);
            Assert.True(await page.EvalAsync<bool>("document.querySelector('.browser-frame')?.mark === 1"));
        }
        finally { conductor.Close(room.Id, "시험 끝"); }
        await page.WaitForAsync("!document.querySelector('.browser-frame')", "닫으면 사라짐");
        page.AssertNoErrors();
    }

    /// <summary>현황판: 하위 방이 없으면 안내만, 생기면 저절로 브랜치 · 커밋 수 · 보고를 보이고, 깨우기를 끈 채 직접 전한 보고는 사용자 말풍선이 아닌 상자로 보인다.</summary>
    [ReactFact]
    public async Task SubRooms_BoardShowsReport_DeliversAsRelayBox()
    {
        var repo = TestGit.Init(Path.Combine(app.Dir, "board-repo"));
        void Commit(string message) { File.AppendAllText(Path.Combine(repo, "a.txt"), message + "\n"); TestGit.Run(repo, "add", "."); TestGit.Run(repo, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-q", "-m", message); }
        Commit("first");
        var first = (await new WorktreeGit().InspectAsync(repo, default)).Repo!.Head;
        Commit("second");
        Commit("third");
        var lead = CommandRoom("총괄 방");
        await using var page = await OpenAsync(lead, "info");
        await ReactScreenTests.TabAsync(page, "subs");
        await page.WaitForAsync("document.querySelector('#panel-subs').textContent.includes('하위 방이 없어요') && !document.querySelector('#panel-subs .switch')", "하위 방이 없을 때");

        var sub = app.Store.Create("ws", PermissionLevel.Command, "opus", "하위 방 가", shape: r => r with
        {
            IsSub = true, Lead = lead.Id, Worktree = new WorktreeRef("w1", repo, null, "hbchat/w1", first, repo, Path.Combine(repo, ".git")),
        });
        Hub.Touch(sub.Id);
        var row = $"document.querySelector('[data-sub=\"{sub.Id}\"]')";
        await page.WaitForAsync($"{row}?.textContent.includes('hbchat/w1 · 커밋 2개') && {row}.textContent.includes('아직 보고 없음')", "브랜치와 커밋 수");
        await ClickAsync(page, "#panel-subs .switch");
        await page.WaitForAsync("!document.querySelector('#panel-subs .switch').checked && !document.querySelector('#panel-subs .switch').disabled", "깨우기 끔");
        Assert.True(app.Store.Get(lead.Id)!.WakeOff);

        Assert.Null(Hub.SaveReport(sub.Id, RoomReportKind.Blocked, "<b>결정</b>이 필요함"));
        await page.WaitForAsync($"{row}.textContent.includes('보고 · 막힘') && {row}.textContent.includes('아직 전하지 않음')", "보고가 저절로 보임");
        Assert.Equal("<b>결정</b>이 필요함", await page.EvalAsync<string>($"{row}.querySelector('pre').textContent"));
        if (Environment.GetEnvironmentVariable("HB_SHOTS") is { } shots) await page.ScreenshotAsync(Path.Combine(shots, "subs-board.png"));
        await ClickAsync(page, "#panel-subs .dock-tools .push", "지금 전하기");
        await page.WaitForAsync("document.querySelector('.relay')?.textContent.includes('이 필요함')", "보고 상자", ChatPage.TurnWait);
        await page.WaitForAsync($"{row}.textContent.includes(' · 전함') && !document.querySelector('#panel-subs .dock-tools .push')", "전함");
        Assert.False(await page.EvalAsync<bool>("[...document.querySelectorAll('.msg.user')].some(e => e.textContent.includes('하위 방 보고'))"));
        if (Environment.GetEnvironmentVariable("HB_SHOTS") is { } folder) await page.ScreenshotAsync(Path.Combine(folder, "subs-relay.png"));
        await ClickAsync(page, $"[data-sub=\"{sub.Id}\"] a");
        await page.WaitForAsync($"location.pathname === '/Room/{sub.Id}' && !document.querySelector('[data-tab=subs]')", "하위 방으로");
        page.AssertNoErrors();
    }

    /// <summary>곁칸에서 하위 방을 새로 만들고, 있는 방을 넣고, 뺀다. 못 넣는 방은 까닭만 보이고, 넣기 · 빼기는 먼저 묻는다. Codex 방 · 하위 방에는 탭이 없다.</summary>
    [ReactFact]
    public async Task SubRooms_AddsAndRemoves()
    {
        var lead = CommandRoom("손으로 만든 총괄");
        var (free, high) = (CommandRoom("쓰던 방"), app.Store.Create("ws", PermissionLevel.App, "opus", "센 방"));
        app.Store.Update(lead.Id, r => r with { AskRunMode = true, WakeOff = true });
        await using var page = await OpenAsync(lead, "subs");
        await page.WaitForAsync("document.querySelector('#panel-subs .dock-tools .btn')", "하위 방 탭");
        await page.EvalAsync("(() => { window.asked = []; window.yes = false; window.confirm = (t) => { asked.push(t); return window.yes; }; })()");
        string Pick(Room r) => $"document.querySelector('[data-pick=\"{r.Id}\"]')";
        string Row(Room r) => $"document.querySelector('[data-sub=\"{r.Id}\"]')";
        const string Closed = "!document.querySelector('.sub-add')";

        await ClickAsync(page, "#panel-subs .dock-tools .btn", "하위 방 더하기");
        await page.WaitForAsync($"{Pick(free)} && {Pick(high)}", "고를 방");
        Assert.True(await page.EvalAsync<bool>($"{Pick(high)}.classList.contains('off') && !{Pick(high)}.querySelector('button') && {Pick(high)}.textContent.includes('권한')"));
        Assert.True(await page.EvalAsync<bool>("[...document.querySelectorAll('.sub-pick .btn')].find(b => b.textContent === '만들기').disabled")); // 제목이 없다
        if (Environment.GetEnvironmentVariable("HB_SHOTS") is { } shots) await page.ScreenshotAsync(Path.Combine(shots, "subs-add.png"));
        await ReactScreenTests.TypeAsync(page, "[name=sub-title]", "새 하위");
        await ClickAsync(page, "[name=sub-worktree]"); // 시험 폴더는 저장소가 아니다 → 까닭, 쓴 것은 그대로
        await ClickAsync(page, ".sub-pick .btn", "만들기");
        await page.WaitForAsync("document.querySelector('.sub-add > .error-line')?.textContent.startsWith('작업 폴더가 git 저장소가') && document.querySelector('[name=sub-title]').value === '새 하위'", "거절한 까닭");
        await ClickAsync(page, "[name=sub-worktree]");
        await ClickAsync(page, ".sub-pick .btn", "만들기");
        await page.WaitForAsync($"{Closed} && document.querySelector('.sub-rooms')?.textContent.includes('새 하위')", "새로 만든 하위 방");
        var made = Assert.Single(app.Store.All(), r => r.Title == "새 하위");
        Assert.Equal((lead.Id, true, "medium"), (made.Lead, made.IsSub, made.Effort));
        Assert.Equal(0, await page.EvalAsync<int>("asked.length"));

        await ClickAsync(page, "#panel-subs .dock-tools .btn", "하위 방 더하기");
        await page.WaitForAsync($"{Pick(free)} && document.querySelector('[name=sub-title]').value === '' && !document.querySelector('[data-pick=\"{made.Id}\"]')", "딸린 방은 목록에 없음");
        await page.EvalAsync($"{Pick(free)}.querySelector('button').click()");
        Assert.Null(app.Store.Get(free.Id)!.Lead);
        await page.EvalAsync($"(() => {{ window.yes = true; {Pick(free)}.querySelector('button').click(); }})()");
        await page.WaitForAsync($"{Closed} && {Row(free)}", "넣은 방");
        Assert.True(app.Store.Get(free.Id)!.AskRunMode);
        Assert.True(await page.EvalAsync<bool>("asked.length === 2 && asked[1].includes('쓰던 방') && asked[1].includes('외부 요청 전에 묻게') && asked[1].includes('빼도 그대로')"));

        Assert.Null(Hub.SaveReport(free.Id, RoomReportKind.Blocked, "막힘"));
        await page.WaitForAsync($"{Row(free)}.textContent.includes('보고 · 막힘')", "보고");
        await page.EvalAsync($"[...{Row(free)}.querySelectorAll('button')].find(b => b.textContent === '빼기').click()");
        await page.WaitForAsync($"!{Row(free)} && document.querySelectorAll('.sub-rooms li').length === 1", "뺀 방");
        Assert.Equal((null, false), (app.Store.Get(free.Id)!.Lead, app.Store.Get(free.Id)!.IsSub));
        Assert.True(await page.EvalAsync<bool>("asked[2].includes('쓰던 방') && asked[2].includes('전하지 않은 보고')"));
        Assert.All(page.Errors, e => Assert.Contains("handler=SubNew", e)); // 일부러 거절당한 것만

        await using (var plain = await browser.OpenAsync(app.NewUrl("/Room/" + high.Id), 1440, 900, ".hdr-title"))
            await plain.WaitForAsync("document.querySelector('[data-tab=subs]') && document.querySelector('[data-tab=steps]').ariaSelected === 'true' && !document.querySelector('#panel-subs')", "하위 방이 없는 방은 진행 단계부터");
        foreach (var room in new[] { made, app.Store.Create("ws", PermissionLevel.Command, "", "코덱스 방", shape: r => r with { Engine = RoomEngines.Codex }) })
        {
            await using var other = await OpenAsync(room, "info");
            await other.WaitForAsync("document.querySelector('#panel-info .field')", "정보를 받음");
            Assert.False(await other.EvalAsync<bool>("!!document.querySelector('[data-tab=subs]')"));
        }
    }

    /// <summary>더하기 칸을 연 채로도 고를 방이 따라 바뀐다. 다시 열면 지난 거절 글이 없고, 답을 기다리는 동안은 못 닫는다. 백그라운드 작업이 도는 방은 뺄 수 없다.</summary>
    [ReactFact]
    public async Task SubRooms_PickerFollowsRooms()
    {
        var (lead, sub) = (CommandRoom("따라가는 총괄"), CommandRoom("넣었다 뺄 방"));
        Assert.Null(Hub.Link(lead.Id, sub.Id));
        await using var page = await OpenAsync(lead, "subs");
        var (pick, row) = ($"document.querySelector('[data-pick=\"{sub.Id}\"]')", $"document.querySelector('[data-sub=\"{sub.Id}\"]')");
        const string Close = "[...document.querySelectorAll('.sub-add button')].find(b => b.textContent === '닫기')";
        await page.WaitForAsync(row, "하위 방");
        await page.EvalAsync("(() => { const real = fetch; window.confirm = () => true; window.fetch = async (u, o) => { u = String(u); if (window.broken && u.includes('SubPickJson')) return new Response('시험 실패', { status: 500 }); if (u.includes('handler=SubLink')) await new Promise((r) => { window.letGo = r; }); return real(u, o); }; })()");

        await page.EvalAsync("window.broken = true");
        await ClickAsync(page, "#panel-subs .dock-tools .btn", "하위 방 더하기");
        await page.WaitForAsync("document.querySelector('.sub-pick .error-line')?.textContent.includes('시험 실패')", "목록을 받지 못함");
        await page.EvalAsync("window.broken = false");
        await ClickAsync(page, ".sub-pick .error-line button", "다시");
        await page.WaitForAsync($"document.querySelector('.pick-list, .sub-pick p.muted') && !document.querySelector('.sub-pick .error-line') && !{pick}", "다시 받음, 딸린 방은 없음");

        await ReactScreenTests.TypeAsync(page, "[name=sub-title]", "쓰던 제목");
        await ClickAsync(page, "[name=sub-worktree]"); // 시험 폴더는 저장소가 아니다
        await ClickAsync(page, ".sub-pick .btn", "만들기");
        await page.WaitForAsync("document.querySelector('.sub-add > .error-line')", "거절한 까닭");
        await page.EvalAsync($"{Close}.click()");
        await ClickAsync(page, "#panel-subs .dock-tools .btn", "하위 방 더하기");
        await page.WaitForAsync("document.querySelector('.sub-add')", "다시 연 칸");
        Assert.Equal("쓰던 제목", await page.EvalAsync<string>("document.querySelector('.sub-add > .error-line') ? '거절 글이 남음' : document.querySelector('[name=sub-title]').value"));

        Hub.Send(sub.Id, "bghang please");
        await page.WaitForAsync($"{row}.textContent.includes('백그라운드 1')", "백그라운드", ChatPage.TurnWait);
        var remove = $"[...{row}.querySelectorAll('button')].find(b => b.textContent === '빼기')";
        Assert.True(await page.EvalAsync<bool>($"{remove}.disabled"));
        Hub.EndRest(sub.Id);
        await page.WaitForAsync($"!{remove}.disabled", "작업이 끝나면 뺄 수 있음", ChatPage.TurnWait);
        await page.EvalAsync($"{remove}.click()");
        await page.WaitForAsync($"!{row} && {pick}?.querySelector('button')", "뺀 방이 연 목록에 보임");
        await page.EvalAsync($"{pick}.querySelector('button').click()");
        await page.WaitForAsync($"window.letGo && {Close}.disabled", "답을 기다리는 동안은 못 닫음");
        await page.EvalAsync("letGo()");
        await page.WaitForAsync($"!document.querySelector('.sub-add') && {row}", "넣은 방");
        Assert.All(page.Errors, e => Assert.Contains("handler=SubNew", e)); // 일부러 거절당한 것만
    }

    /// <summary>열어 둔 방이 다른 곳에서 하위 방이 되면 "하위 방" 탭이 사라지고, 빠지면 다시 보인다.</summary>
    [ReactFact]
    public async Task SubsTab_FollowsRelation()
    {
        var (lead, room) = (CommandRoom("다른 창의 총괄"), CommandRoom("열어 둔 방"));
        await using var page = await OpenAsync(room, "info");
        await page.WaitForAsync("document.querySelector('#panel-info .field') && document.querySelector('[data-tab=subs]')", "하위 방 탭");
        Assert.Null(Hub.Link(lead.Id, room.Id));
        await page.WaitForAsync($"!document.querySelector('[data-tab=subs]') && document.querySelector('[data-room=\"{room.Id}\"]').classList.contains('sub')", "하위 방이 되면 사라짐"); // 목록은 0.3초 모아 받는다 — 거기에도 보인 뒤에 뺀다
        Assert.Null(Hub.Unlink(lead.Id, room.Id));
        await page.WaitForAsync("document.querySelector('[data-tab=subs]')", "빠지면 다시 보임");
        page.AssertNoErrors();
    }

    /// <summary>아이콘 줄: 760px보다 넓으면 닫아도 남고, 누르면 그 탭으로 열리고, 열린 탭을 다시 누르면 접힌다. 더 좁으면 곁칸과 함께 뜨고 다시 눌러도 안 닫힌다.</summary>
    [ReactFact]
    public async Task Rail_OpensFoldsAndHidesWhenNarrow()
    {
        var lead = CommandRoom("총괄 방");
        app.Store.Create("ws", PermissionLevel.Command, "opus", "하위 방", shape: r => r with { IsSub = true, Lead = lead.Id });
        await using var page = await OpenAsync(lead, "docs");
        await page.WaitForAsync("document.querySelectorAll('.dock-rail [role=tab]').length === 10", "탭 열 개");
        const string selected = "[...document.querySelectorAll('.dock-rail [aria-selected=true]')].map(t => t.dataset.tab).join()";
        const string hidden = "document.querySelector('.dock-host').hidden";
        await page.EvalAsync("document.querySelector('[data-tab=docs]').focus()");
        await ClickAsync(page, "[data-tab=docs]");
        await page.WaitForAsync($"{hidden} && {selected} === ''", "다시 누르면 접힘");
        Assert.Equal("docs", await page.EvalAsync<string>("document.activeElement.dataset.tab")); // 초점은 아이콘에 남는다
        await ClickAsync(page, "[data-tab=files]");
        await page.WaitForAsync($"!{hidden} && {selected} === 'files' && document.querySelector('.dock-title').textContent === '첨부 파일'", "그 탭으로 열림");
        foreach (var width in new[] { 1280, 1121 })
        {
            await page.ResizeAsync(width, 600);
            await page.WaitForAsync($"innerWidth === {width}", "너비");
            Assert.Equal("", await page.EvalAsync<string>("[...document.querySelectorAll('.dock-rail [role=tab]')].filter(t => { const r = t.getBoundingClientRect(); return r.right > innerWidth || r.bottom > innerHeight; }).map(t => t.dataset.tab).join()"));
        }
        // 세로 모니터 너비: 본문은 겹쳐 뜨지만 아이콘 줄은 제자리
        const string box = "(s => { const r = document.querySelector(s).getBoundingClientRect(); return [r.left, r.right].map(Math.round).join(); })";
        foreach (var width in new[] { 1120, 1074, 761 })
        {
            await page.ResizeAsync(width, 600);
            await page.WaitForAsync($"innerWidth === {width} && {hidden} && {box}('.dock-rail') === '{width - 42},{width}'", $"{width}: 아이콘 줄");
            var main = await page.EvalAsync<string>(box + "('.main')");
            await ClickAsync(page, "[data-tab=files]");
            await page.WaitForAsync($"!{hidden} && {box}('.dock-host') === '{width - 560},{width - 42}' && {box}('.dock-rail') === '{width - 42},{width}'", $"{width}: 본문이 아이콘 줄 왼쪽에 겹침");
            Assert.Equal(main, await page.EvalAsync<string>(box + "('.main')"));
            Assert.StartsWith("rgb(", await page.EvalAsync<string>("getComputedStyle(document.querySelector('.dock-host')).backgroundColor")); // 뒤의 대화가 비치지 않는다
            Assert.True(await page.EvalAsync<bool>($"document.elementFromPoint({width - 21}, 30).closest('.dock-rail') !== null")); // 어두운 막이 덮지 않는다
            await ClickAsync(page, "[data-tab=files]");
            await page.WaitForAsync(hidden, $"{width}: 다시 누르면 접힘");
        }
        await page.ResizeAsync(760, 600);
        await page.WaitForAsync($"{hidden} && !document.querySelector('.dock-rail').offsetParent", "좁으면 아이콘 줄도 숨음");
        await ClickAsync(page, ".dock-btn");
        await ClickAsync(page, "[data-tab=files]");
        await page.WaitForAsync($"!{hidden} && {selected} === 'files' && Math.round(document.querySelector('.dock-wrap').getBoundingClientRect().width) === 560", "안 닫힘");
        await page.EvalAsync("document.querySelector('[data-tab=files]').focus()");
        await KeyAsync(page, "[data-tab=files]", "Escape");
        await page.WaitForAsync(hidden, "Esc로 닫힘");
        page.AssertNoErrors();
    }

    /// <summary>접은 채 연 방에도 브라우저 아이콘이 처음부터 있어, 펼 때 아이콘이 밀리지 않는다.</summary>
    [ReactFact]
    public async Task Rail_FoldedRoomHasEveryIcon()
    {
        var room = CommandRoom("접은 방");
        await using (var first = await OpenAsync(room, "docs"))
        {
            await ClickAsync(first, "[data-tab=docs]");
            await first.WaitForAsync("document.querySelector('.dock-host').hidden", "접힘");
        }
        await using var page = await browser.OpenAsync(app.NewUrl("/Room/" + room.Id), 1440, 900, ".hdr-title");
        const string icons = "[...document.querySelectorAll('.dock-rail [role=tab]')].map(t => t.dataset.tab).join()";
        const string expanded = "document.querySelector('[data-tab=mcp]').getAttribute('aria-expanded')";
        await page.WaitForAsync("document.querySelector('.dock-host').hidden && document.querySelector('[data-tab=browser]')", "접힌 채 브라우저 아이콘");
        var before = await page.EvalAsync<string>(icons);
        await ClickAsync(page, "[data-tab=mcp]");
        await page.WaitForAsync($"!document.querySelector('.dock-host').hidden && {expanded} === 'true'", "펴짐");
        Assert.Equal(before, await page.EvalAsync<string>(icons));
        await ClickAsync(page, "[data-tab=mcp]");
        await page.WaitForAsync($"document.querySelector('.dock-host').hidden && {expanded} === 'false'", "다시 접힘");
        page.AssertNoErrors();
    }

    /// <summary>덜 끝난 단계가 남아 있어도 "하는 중" 점은 답하는 동안에만 켜진다.</summary>
    [ReactFact]
    public async Task Rail_StepsDotOnlyWhileBusy()
    {
        var room = CommandRoom("남은 단계");
        await using var page = await OpenAsync(room, "steps");
        Assert.Null(Hub.Send(room.Id, "tasks please"));
        await page.WaitForAsync("document.querySelector('.steps .in_progress')", "하는 중인 단계", ChatPage.TurnWait);
        const string dot = "document.querySelector('[data-tab=steps] .tab-dot')";
        await page.WaitForAsync($"!{dot}", "쉬면 점이 없음", ChatPage.TurnWait);
        Assert.True(await page.EvalAsync<bool>("!!document.querySelector('.steps .in_progress')"));
        Assert.Null(Hub.Send(room.Id, "sleep"));
        await page.WaitForAsync(dot, "답하는 동안 점", ChatPage.TurnWait);
        Hub.Stop(room.Id);
        await page.WaitForAsync($"!{dot}", "멈추면 꺼짐", ChatPage.TurnWait);
        page.AssertNoErrors();
    }

    /// <summary>탭마다 · 너비마다 가로로 넘치지 않고, 곁칸 단추가 창 안에 있다. HB_SHOTS에 폴더를 주면 그림도 남긴다.</summary>
    [ReactFact]
    public async Task Layout_EveryTabFits()
    {
        var room = CommandRoom("긴 이름의 방 — 곁칸을 열어도 머리글이 밀려나지 않는지 봅니다");
        Hub.Send(room.Id, "approve please");
        Hub.Send(CommandRoom("다른 방").Id, "approve please"); // 머리글에 배지 둘
        await using var page = await OpenAsync(room, "info");
        await page.WaitForAsync("document.querySelectorAll('.wait-badge').length === 2", "배지 둘", ChatPage.TurnWait);
        var shots = Environment.GetEnvironmentVariable("HB_SHOTS");
        foreach (var width in new[] { 1440, 1200, 1000, 760, 570, 550, 430, 380 })
        {
            await page.ResizeAsync(width, 800);
            await page.WaitForAsync($"innerWidth === {width}", $"{width}");
            const string cut = "[...document.querySelectorAll('.hdr > *')].filter(e => e.offsetParent).filter(e => { const r = e.getBoundingClientRect(); return r.left < 0 || r.right > innerWidth; }).map(e => e.textContent).join('|')";
            Assert.True(await page.EvalAsync<string>(cut) == "", $"{width}: 머리글이 창 밖");
            if (width is not (1440 or 1000 or 380)) continue; // 곁칸 너비가 달라지는 곳에서만 탭을 모두 본다
            if (width <= 1120) // 좁아지면 저절로 닫힌다
            {
                await page.WaitForAsync("document.querySelector('.dock-host').hidden", $"{width}: 닫힘");
                await ClickAsync(page, ".dock-btn");
            }
            foreach (var tab in new[] { "steps", "info", "runs", "files", "docs", "changes", "mcp", "term", "browser" })
            {
                await ReactScreenTests.TabAsync(page, tab);
                await page.WaitForAsync($"document.querySelector('#panel-{tab}')?.offsetParent && !document.querySelector('#panel-{tab}').textContent.includes('받는 중')", $"{width} {tab}");
                var wide = await page.EvalAsync<string>("[...document.querySelectorAll('.dock-wrap *')].filter(e => e.offsetParent && !e.closest('.sr-only, .mono, pre')).filter(e => e.getBoundingClientRect().right > innerWidth + 1).map(e => e.className || e.tagName).join('|')");
                Assert.True(wide == "", $"{width} {tab}: 넘침 {wide}");
                if (shots is not null) await page.ScreenshotAsync(Path.Combine(shots, $"side-{width}-{tab}.png"));
            }
            if (width <= 1120) await ClickAsync(page, "[aria-label=\"곁칸 닫기\"]");
        }
        Hub.Stop(room.Id);
        page.AssertNoErrors();
    }

    private static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }
}
