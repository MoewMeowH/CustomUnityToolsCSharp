using System.Net;
using System.Text.Json.Nodes;
using HB.Chat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using static HB.Chat.Tests.ReactScreenTests;

namespace HB.Chat.Tests;

/// <summary>React 첫 화면 · 휴지통 · 설정이 쓰는 주소: 읽기 JSON과 양식 처리기의 답.</summary>
public sealed class ReactPagesApiTests(ChatApp app) : IClassFixture<ChatApp>
{
    private readonly HttpClient _client = new(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = app.BaseAddress };

    private async Task<JsonNode> GetAsync(string url) => JsonNode.Parse(await _client.GetStringAsync(url))!;

    private async Task<HttpResponseMessage> PostAsync(string url, params (string Name, string Value)[] fields)
    {
        var token = (string)(await GetAsync("/v2/token"))["token"]!;
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent([.. fields.Select(f => KeyValuePair.Create(f.Name, f.Value)), KeyValuePair.Create("__RequestVerificationToken", token)]),
        };
        req.Headers.Add("Origin", app.BaseAddress.GetLeftPart(UriPartial.Authority));
        return await _client.SendAsync(req);
    }

    [Fact]
    public async Task Post_GivesResultOrWhy()
    {
        var made = await PostAsync("/?handler=Create", ("workspace", "ws"), ("level", "Read"), ("engine", "claude"), ("model", "opus"), ("effort", ""), ("title", "JSON으로"), ("worktree", "false"));
        var id = (string)JsonNode.Parse(await made.Content.ReadAsStringAsync())!["id"]!;
        Assert.Equal((HttpStatusCode.OK, "JSON으로"), (made.StatusCode, app.Store.Get(id)!.Title));

        var refused = await PostAsync("/?handler=Create", ("workspace", "없는폴더"), ("level", "Read"), ("model", "opus"));
        var why = await refused.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.True(why.Length is > 0 and < 300 && !why.Contains('<'), why); // 화면이 아니라 글 한 줄

        var saved = await PostAsync("/Settings?handler=Theme", ("theme", "light"));
        Assert.Equal("화면 테마를 바꿨어요.", (string)JsonNode.Parse(await saved.Content.ReadAsStringAsync())!["text"]!);
        Assert.Equal("light", (string)(await GetAsync("/Settings?handler=GeneralJson"))["theme"]!);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("/Settings?handler=Theme", ("theme", "없는테마"))).StatusCode);

        // 돌리기는 했는데 결과가 실패면 200이어도 실패로 알린다 (꺼진 agy의 카나리)
        var canary = JsonNode.Parse(await (await PostAsync("/Settings?handler=AgyCanary")).Content.ReadAsStringAsync())!;
        Assert.True((bool)canary["failed"]! && ((string)canary["text"]!).Length > 0);
        // 휴지통을 보는 사이 지워진 방은 되살린 것으로 답하지 않는다
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("/?handler=Restore", ("id", "0123456789ab"))).StatusCode);

        var zip = await PostAsync("/Settings?handler=Backup");
        Assert.Equal("application/zip", zip.Content.Headers.ContentType!.MediaType);
    }

    /// <summary>MCP 서버의 env · headers 값은 이름까지만 나간다.</summary>
    [Fact]
    public async Task ConnectJson_HasNoSecretValues()
    {
        const string json = """{"mcpServers":{"local-s":{"command":"npx","args":["x"],"env":{"API_TOKEN":"sk-hidden-1"}},"web-s":{"type":"http","url":"https://example.com/mcp","headers":{"Authorization":"Bearer hidden-2"}}}}""";
        var added = await PostAsync("/Settings?handler=AddMcpJson", ("json", json), ("confirm", "true"));
        Assert.True(added.IsSuccessStatusCode, await added.Content.ReadAsStringAsync());
        var text = await _client.GetStringAsync("/Settings?handler=ConnectJson");
        Assert.Contains("local-s", text);
        Assert.Contains("API_TOKEN", text);
        Assert.DoesNotContain("hidden-1", text);
        Assert.DoesNotContain("hidden-2", text);
    }

    /// <summary>폴더 목록은 저장과 같은 토큰을 거치고, 고를 수 없는 까닭은 쓸 곳마다 다르다.</summary>
    [Fact]
    public async Task Folders_NeedToken_WhyDependsOnUse()
    {
        using (var bare = new HttpRequestMessage(HttpMethod.Post, "/Settings?handler=Folders") { Content = new FormUrlEncodedContent([KeyValuePair.Create("use", "workspace")]) })
        {
            bare.Headers.Add("Origin", app.BaseAddress.GetLeftPart(UriPartial.Authority));
            Assert.Equal(HttpStatusCode.BadRequest, (await _client.SendAsync(bare)).StatusCode);
        }
        async Task<string?> Why(string use, string path)
        {
            var res = await PostAsync("/Settings?handler=Folders", ("use", use), ("path", path));
            var text = await res.Content.ReadAsStringAsync();
            Assert.True(res.IsSuccessStatusCode, text);
            return (string?)JsonNode.Parse(text)!["why"];
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var plain = Directory.CreateDirectory(app.Dir + "-plain").FullName;
        try
        {
            Assert.Null(await Why("workspace", plain));
            Assert.Null(await Why("write", plain));
            Assert.Contains("ProjectVersion", await Why("unity", plain));
            Assert.Contains("홈", await Why("workspace", home));
            var broad = Path.Combine(home, "AppData", "LocalLow"); // 어느 Windows에나 있다 (Documents는 옮겼거나 없을 수 있다)
            Assert.Contains("너무 넓어", await Why("write", broad));
            Assert.Null(await Why("workspace", broad));
            Assert.Contains("품거나", await Why("workspace", Path.Combine(app.Dir, "data")));
        }
        finally { ChatApp.DeleteFolder(plain); }
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("/Settings?handler=Folders", ("use", "딴것"))).StatusCode);
    }

    /// <summary>탭마다 화면에 그릴 값이 빠짐없이 실린다.</summary>
    [Fact]
    public async Task SettingsJson_EveryTabHasItsValues()
    {
        var room = app.Room("설정에 보일 방");
        var general = await GetAsync("/Settings?handler=GeneralJson");
        var work = await GetAsync("/Settings?handler=WorkJson");
        var connect = await GetAsync("/Settings?handler=ConnectJson");
        var decor = await GetAsync("/Settings?handler=DecorJson");
        var data = await GetAsync("/Settings?handler=DataJson");
        static IEnumerable<string> Values(JsonNode list, string key) => list.AsArray().Select(x => (string)x![key]!);
        Assert.Equal(ProfileStore.Themes, Values(general["themes"]!, "value"));
        Assert.Contains(ProfileStore.Conductor, Values(general["profiles"]!, "key"));
        Assert.All(Values(general["themes"]!, "label").Concat(Values(general["profiles"]!, "label")), label => Assert.NotEmpty(label));
        Assert.Contains(work["workspaces"]!.AsArray(), w => (string)w!["name"]! == "ws" && (string)w["path"]! == Path.Combine(app.Dir, "ws") && (bool)w["exists"]!);
        Assert.Contains(work["rooms"]!.AsArray(), r => (string)r!["id"]! == room.Id && (string)r["shown"]! == "설정에 보일 방");
        Assert.Equal(CliTools.Tools.Select(t => t.Label), Values(connect["tools"]!, "label"));
        Assert.Equal(app.Services.GetRequiredService<AgyRelay>().CurrentFolder, (string)connect["agy"]!["currentFolder"]!);
        Assert.Equal(Enum.GetNames<Face>(), Values(decor["faces"]!, "name"));
        Assert.True((int)data["files"]! > 0);
    }
}

/// <summary>방 목록 칸 · 첫 화면 · 휴지통 · 설정을 실제 브라우저로.</summary>
public sealed class ReactPagesTests(ChatApp app, ChatBrowser browser) : IClassFixture<ChatApp>, IClassFixture<ChatBrowser>
{
    private const string At = "location.pathname + location.search + location.hash";

    private async Task<ChatPage> OpenAsync(string path, int width = 1440)
    {
        var page = await browser.OpenAsync(app.NewUrl(path), width, 900, ".hdr-title");
        await page.EvalAsync("(() => { window.asked = []; window.confirm = (t) => { asked.push(t); return true; }; })()");
        return page;
    }

    private static Task PickAsync(ChatPage page, string selector, string value) =>
        page.EvalAsync($"(() => {{ const e = document.querySelector({Js(selector)}); e.value = {Js(value)}; e.dispatchEvent(new Event('change', {{ bubbles: true }})); }})()");

    private static Task CtrlBAsync(ChatPage page, string target = "document.body", bool repeat = false) =>
        page.EvalAsync($"{target}.dispatchEvent(new KeyboardEvent('keydown', {{ code: 'KeyB', key: 'ㅠ', ctrlKey: true, repeat: {(repeat ? "true" : "false")}, bubbles: true, cancelable: true }}))");

    private static Task DrawnAsync(ChatPage page) => page.EvalAsync("new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(() => r(0))))");

    /// <summary>한도 칸을 펴면 방마다 쓴 몫을 센다. 아홉째 방부터와 방이 아닌 세션은 묶고, 방 이름을 누르면 그 방이 열린다.</summary>
    [ReactFact]
    public async Task Shares_CountWhenOpened_GroupRest()
    {
        var now = DateTimeOffset.Now;
        var rooms = Enumerable.Range(1, 10).Select(i => app.Room($"몫 {i}", ChatApp.User("q", 0), UsageSharesTests.Said($"share-{i}", now, input: i == 1 ? 600 : 1100 - i * 100).TrimEnd())).ToList(); // 1000 … 100
        // 첫 방의 나머지 400은 답을 되돌리기 전 세션에서 썼다
        var past = Guid.NewGuid().ToString("D");
        app.Store.Update(rooms[0].Id, r => r with { PastSessions = [past] });
        File.WriteAllText(app.TranscriptPath(past), UsageSharesTests.Said("share-past", now, input: 400));
        File.WriteAllText(app.TranscriptPath("11111111-2222-3333-4444-555555555555"), UsageSharesTests.Said("share-out", now, input: 4500));
        Directory.CreateDirectory(Path.Combine(app.Dir, "projects", "F--ws", rooms[0].SessionId, "subagents"));
        File.WriteAllText(Path.Combine(app.Dir, "projects", "F--ws", rooms[0].SessionId, "subagents", "agent-a.jsonl"), UsageSharesTests.Said("share-sub", now.AddDays(-1), input: 1000));
        await using var page = await OpenAsync("/");
        await page.WaitForAsync("document.querySelector('.limits')", "한도 칸");
        Assert.True(await page.EvalAsync<bool>("!document.querySelector('.shares')"));
        await ClickAsync(page, ".limits summary");
        await page.WaitForAsync("document.querySelectorAll('.share-row').length === 10", "8개와 묶은 둘");
        const string Lines = "[...document.querySelectorAll('.share-row')].map(e => e.innerText.replace(/\\s+/g, ' ').trim()).join('|')";
        var five = (await page.EvalAsync<string>(Lines)).Split('|');
        Assert.Equal(("몫 1 10%", "몫 8 3%", "그 밖의 방 2개 3%", "방이 아닌 세션 45%"), (five[0], five[7], five[8], five[9]));
        await page.EvalAsync("document.querySelector('.shares').scrollIntoView()");
        if (Environment.GetEnvironmentVariable("HB_SHOTS") is { } shots) await page.ScreenshotAsync(Path.Combine(shots, "shares.png"));
        await ClickAsync(page, ".shares-head [aria-pressed=false]");
        Assert.Equal("몫 1 18% 그중 서브에이전트 50%", (await page.EvalAsync<string>(Lines)).Split('|')[0]); // 2000 / 11000
        await ClickAsync(page, ".share-row .link");
        await page.WaitForAsync($"location.pathname === '/Room/{rooms[0].Id}'", "그 방");
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task NewRoom_CreatesAndOpens_ShowsRefusal()
    {
        await using var page = await OpenAsync("/");
        await page.WaitForAsync("document.querySelector('.card-form')", "새 방 양식");
        Assert.True(await page.EvalAsync<bool>("document.querySelector('[name=engine] [value=codex]').disabled")); // 켠 폴더가 없다
        await TypeAsync(page, "[name=title]", "새 화면에서 만든 방");
        await ClickAsync(page, "[name=level][value=Read]");
        await PickAsync(page, "[name=effort]", "high");
        await ClickAsync(page, "[name=worktree]"); // 시험 폴더는 저장소가 아니다 → 거절 글, 쓴 것은 그대로
        await ClickAsync(page, ".card-form .primary");
        await page.WaitForAsync("document.querySelector('.card-form .error-line')?.textContent", "거절한 까닭");
        Assert.Equal("새 화면에서 만든 방", await page.EvalAsync<string>("document.querySelector('[name=title]').value"));
        await ClickAsync(page, "[name=worktree]");
        await ClickAsync(page, ".card-form .primary");
        await page.WaitForAsync("location.pathname.startsWith('/Room/') && document.querySelector('.hdr-title').textContent === '새 화면에서 만든 방'", "만든 방");
        var made = Assert.Single(app.Store.All(), r => r.Title == "새 화면에서 만든 방");
        Assert.Equal((PermissionLevel.Read, "high"), (made.Level, made.Effort));
        await page.EvalAsync("history.back()");
        await page.WaitForAsync("location.pathname === '/' && document.querySelector('.card-form')", "뒤로 가면 첫 화면");
    }

    /// <summary>기본 모델이 고를 수 있는 목록에 없으면 목록 첫 모델로 — 화면에 보이는 것과 만들어지는 것이 같게.</summary>
    [ReactFact]
    public async Task NewRoom_UnlistedDefaultModel_UsesShownOne()
    {
        var o = app.Services.GetRequiredService<IOptions<ChatOptions>>().Value;
        var before = o.DefaultModel;
        o.DefaultModel = "없는-모델";
        try
        {
            await using var page = await OpenAsync("/");
            await page.WaitForAsync("document.querySelector('.card-form [name=model]')", "새 방 양식");
            var shown = await page.EvalAsync<string>("document.querySelector('.card-form [name=model]').value");
            await TypeAsync(page, "[name=title]", "기본 모델 없음");
            await ClickAsync(page, ".card-form .primary");
            await page.WaitForAsync("location.pathname.startsWith('/Room/')", "만든 방");
            Assert.Equal((o.ModelList[0], o.ModelList[0]), (shown, Assert.Single(app.Store.All(), r => r.Title == "기본 모델 없음").Model));
        }
        finally { o.DefaultModel = before; }
    }

    /// <summary>총괄 방으로 시작: 담은 것(새로 · 있는 방)을 함께 만든다. 권한을 낮춰 못 넣게 된 방이 있으면 만들지 못하고, 하나가 안 되면 나머지만 넣고 까닭을 보인다.</summary>
    [ReactFact]
    public async Task NewRoom_StartsAsLead()
    {
        var old = app.Store.Create("ws", PermissionLevel.Command, "opus", "담을 방");
        await using var page = await OpenAsync("/");
        await page.WaitForAsync("document.querySelector('.card-form')", "새 방 양식");
        Assert.False(await page.EvalAsync<bool>("!!document.querySelector('.sub-pick')"));
        await TypeAsync(page, "[name=title]", "처음부터 총괄");
        await ClickAsync(page, "[name=lead]");
        var pick = $"document.querySelector('[data-pick=\"{old.Id}\"]')";
        await page.WaitForAsync(pick, "고를 방");
        await page.EvalAsync($"{pick}.querySelector('button').click()");
        await TypeAsync(page, "[name=sub-title]", "담은 새 방");
        await ClickAsync(page, ".sub-pick .btn", "담기");
        await page.WaitForAsync($"!{pick} && document.querySelectorAll('[data-chosen]').length === 2 && document.querySelector('[name=sub-title]').value === ''", "담은 둘");
        await ClickAsync(page, "[name=level][value=Read]");
        await page.WaitForAsync("document.querySelector('[data-chosen=\"담을 방\"] .err') && document.querySelector('.card-form .primary').disabled", "권한이 낮아 못 넣음");
        await ClickAsync(page, "[name=level][value=Command]");
        await page.WaitForAsync("!document.querySelector('[data-chosen] .err') && !document.querySelector('.card-form .primary').disabled", "되돌리면 됨");
        await TypeAsync(page, "[name=sub-title]", "담지 않은 새 방");
        await ClickAsync(page, "[name=sub-worktree]"); // 시험 폴더는 저장소가 아니다 → 이것만 안 된다
        await page.EvalAsync("document.querySelector('.lead-box').scrollIntoView({ block: 'center' })");
        var shots = Environment.GetEnvironmentVariable("HB_SHOTS");
        if (shots is not null) await page.ScreenshotAsync(Path.Combine(shots, "lead-new.png"));
        Assert.DoesNotContain(app.Store.All(), r => r.Title == "처음부터 총괄"); // 고르는 동안에는 만들지 않는다
        await ClickAsync(page, ".card-form .primary");
        await page.WaitForAsync("document.querySelector('.card-form[role=alert]')?.textContent.includes('담지 않은 새 방')", "못 넣은 방과 까닭");
        if (shots is not null) await page.ScreenshotAsync(Path.Combine(shots, "lead-missed.png"));
        var lead = Assert.Single(app.Store.All(), r => r.Title == "처음부터 총괄");
        Assert.Equal(["담은 새 방", "담을 방"], app.Store.All().Where(r => r.Lead == lead.Id).Select(r => r.Title!).Order(StringComparer.Ordinal));
        await ClickAsync(page, ".card-form .primary", "총괄 방 열기");
        await page.WaitForAsync($"location.pathname === '/Room/{lead.Id}' && document.querySelector('.hdr-title').textContent === '처음부터 총괄'", "총괄 방");
        Assert.All(page.Errors, e => Assert.Contains("handler=SubNew", e)); // 일부러 거절당한 것만
    }

    /// <summary>담은 방이 답하는 동안만 못 만들고, 끝나면 저절로 풀린다. 총괄 방을 워크트리에서 만들면 하위 방이 시작하는 곳을 알린다.</summary>
    [ReactFact]
    public async Task NewRoom_LeadPicksFollowRooms()
    {
        var hub = app.Services.GetRequiredService<RoomHub>();
        var sub = app.Store.Create("ws", PermissionLevel.Command, "opus", "답하던 방");
        await using var page = await OpenAsync("/");
        await page.WaitForAsync("document.querySelector('.card-form')", "새 방 양식");
        await ClickAsync(page, "[name=lead]");
        var pick = $"document.querySelector('[data-pick=\"{sub.Id}\"]')";
        await page.WaitForAsync(pick, "고를 방");
        await page.EvalAsync($"{pick}.querySelector('button').click()");
        const string Stuck = "document.querySelector('[data-chosen=\"답하던 방\"] .err') && document.querySelector('.card-form .primary').disabled";
        hub.Send(sub.Id, "approve please");
        await page.WaitForAsync(Stuck, "답하는 동안은 못 넣음", ChatPage.TurnWait);
        hub.Stop(sub.Id);
        await page.WaitForAsync("document.querySelector('[data-chosen=\"답하던 방\"]') && !document.querySelector('[data-chosen] .err') && !document.querySelector('.card-form .primary').disabled", "끝나면 저절로 풀림", ChatPage.TurnWait);
        const string Where = "document.querySelector('.sub-pick').textContent.includes('원래 폴더에서 시작해요')";
        Assert.False(await page.EvalAsync<bool>(Where));
        await ClickAsync(page, "[name=worktree]");
        await page.WaitForAsync(Where, "하위 방은 원래 폴더에서");
        page.AssertNoErrors();
    }

    /// <summary>만드는 동안 다른 화면으로 가도, 넣지 못한 하위 방과 까닭을 알림창으로 알린다 (끌고 오지는 않는다).</summary>
    [ReactFact]
    public async Task NewRoom_LeftWhileMakingLead_TellsMissedSubs()
    {
        await using var page = await OpenAsync("/");
        await page.WaitForAsync("document.querySelector('.card-form')", "새 방 양식");
        await page.EvalAsync("(() => { const real = fetch; window.told = []; window.alert = (t) => { told.push(t); }; window.fetch = async (u, o) => { if (String(u).includes('handler=SubNew')) await new Promise((r) => { window.letGo = r; }); return real(u, o); }; })()");
        await TypeAsync(page, "[name=title]", "떠난 총괄");
        await ClickAsync(page, "[name=lead]");
        await page.WaitForAsync("document.querySelector('[name=sub-title]')", "하위 방 칸");
        await TypeAsync(page, "[name=sub-title]", "못 넣을 방");
        await ClickAsync(page, "[name=sub-worktree]"); // 시험 폴더는 저장소가 아니다
        await ClickAsync(page, ".card-form .primary");
        await page.WaitForAsync("window.letGo", "하위 방을 만드는 중");
        await ClickAsync(page, ".side-foot a[href='/?trash=1']");
        await page.WaitForAsync("!document.querySelector('.card-form')", "다른 화면");
        await page.EvalAsync("letGo()");
        await page.WaitForAsync("told.length === 1", "알림창");
        var told = await page.EvalAsync<string>("told[0]");
        Assert.All(new[] { "떠난 총괄", "못 넣을 방", "작업 폴더가 git 저장소가" }, s => Assert.Contains(s, told));
        Assert.Equal("/?trash=1", await page.EvalAsync<string>(At));
        Assert.All(page.Errors, e => Assert.Contains("handler=SubNew", e)); // 일부러 거절당한 것만
    }

    [ReactFact]
    public async Task List_GroupsFolders_KeepsWaitingAndCurrent_TrashesSeveral()
    {
        var a = app.Store.Create("ws", PermissionLevel.Command, "opus", "묶음 가");
        var b = app.Store.Create("ws", PermissionLevel.Command, "opus", "묶음 나");
        var c = app.Store.Create("ToolWithCS", PermissionLevel.Command, "opus", "묶음 다");
        await using var page = await OpenAsync("/Room/" + a.Id);
        string Row(Room r) => $"document.querySelector('[data-room=\"{r.Id}\"]')";
        await page.WaitForAsync($"document.querySelectorAll('.ws').length === 2 && {Row(b)}", "폴더 묶음");
        Assert.Matches(@"^\d\d:\d\d$", await page.EvalAsync<string>($"{Row(b)}.querySelector('.r-time').textContent"));
        await ClickAsync(page, "[data-ws=ws] .ws-head");
        await page.WaitForAsync($"!{Row(b)} && {Row(a)} && {Row(c)}", "접어도 지금 방은 남음");
        app.Services.GetRequiredService<RoomHub>().Send(b.Id, "approve please");
        await page.WaitForAsync($"{Row(b)}?.querySelector('.r-state')?.textContent === '승인 기다림'", "접어도 기다리는 방은 보임", ChatPage.TurnWait);
        await ClickAsync(page, "[data-ws=ws] .ws-head");

        await ClickAsync(page, ".list-tools .link", "고르기");
        foreach (var r in new[] { a, b, c }) await page.EvalAsync($"{Row(r)}.querySelector('input').click()");
        await page.WaitForAsync("document.querySelector('.picking .danger').textContent === '휴지통으로 (3)'", "고른 수");
        Assert.Equal("/Room/" + a.Id, await page.EvalAsync<string>(At)); // 고르는 동안 방을 옮기지 않는다
        await ClickAsync(page, ".picking .danger");
        await page.WaitForAsync("document.querySelector('.picking .error-line')?.textContent.startsWith('묶음 나: ')", "못 넣은 방과 까닭");
        await page.WaitForAsync($"!{Row(a)} && !{Row(c)} && {Row(b)}.querySelector('input').checked", "넣은 방은 빠지고 못 넣은 방은 고른 채");
        await page.WaitForAsync("location.pathname === '/'", "보던 방을 넣으면 첫 화면");
        Assert.NotNull(app.Store.Get(a.Id)!.DeletedAt);

        await ClickAsync(page, ".side-foot a[href='/?trash=1']");
        await page.WaitForAsync($"document.querySelector('[data-trash=\"{a.Id}\"]')", "휴지통");
        await ClickAsync(page, $"[data-trash=\"{c.Id}\"] .danger");
        await page.WaitForAsync($"!document.querySelector('[data-trash=\"{c.Id}\"]')", "지금 지우기");
        Assert.Null(app.Store.Get(c.Id));
        await ClickAsync(page, $"[data-trash=\"{a.Id}\"] .btn", "되살리기");
        await page.WaitForAsync($"location.pathname === '/Room/{a.Id}' && {Row(a)}", "되살린 방으로");
        Assert.Null(app.Store.Get(a.Id)!.DeletedAt);
    }

    /// <summary>작업 폴더가 하나면 묶음 제목을 두지 않는다. 대소문자만 다른 폴더 이름은 같은 폴더다.</summary>
    [ReactFact]
    public async Task List_OneFolder_HasNoGroupHead()
    {
        foreach (var r in app.Store.All()) app.Store.Update(r.Id, x => x with { DeletedAt = DateTimeOffset.Now });
        var one = app.Store.Create("ws", PermissionLevel.Command, "opus", "한 폴더 가");
        var two = app.Store.Update(app.Store.Create("ws", PermissionLevel.Command, "opus", "한 폴더 나").Id, r => r with { Workspace = "WS" });
        await using var page = await OpenAsync("/");
        await page.WaitForAsync($"document.querySelector('[data-room=\"{one.Id}\"]') && document.querySelector('[data-room=\"{two.Id}\"]')", "두 방");
        Assert.Equal(0, await page.EvalAsync<int>("document.querySelectorAll('.ws').length"));
        page.AssertNoErrors();
    }

    /// <summary>검색어를 바꾸면 앞 결과가 남지 않는다 (질문과 답이 한 줄이라 줄 번호가 같은 결과 둘). 결과는 링크라 새 탭으로도 열린다.</summary>
    [ReactFact]
    public async Task Search_NextQueryReplacesRows_RowsAreLinks()
    {
        var room = app.Room("디비", ChatApp.User("q", 0), ChatLines.Ask("어느 DB?", 1), ChatLines.Result("t1", "ok", 2, ChatLines.Answers("어느 DB?", "SQLite")), ChatApp.Conductor("SQLite로 할게요", 3));
        app.Room("다른", ChatApp.User("mysql 이야기", 0), ChatApp.Conductor("네", 1));
        await using var page = await OpenAsync("/");
        await TypeAsync(page, ".search", "SQLite");
        await page.WaitForAsync("document.querySelectorAll('.search-hits .hit-row').length === 2", "결과 둘");
        Assert.True(await page.EvalAsync<bool>($"[...document.querySelectorAll('.search-hits .hit-row')].every(a => a.getAttribute('href') === '/Room/{room.Id}')"));
        await TypeAsync(page, ".search", "mysql");
        await page.WaitForAsync("[...document.querySelectorAll('.search-hits .hit-row')].some(e => e.textContent.includes('mysql'))", "다음 결과");
        Assert.True(await page.EvalAsync<bool>("document.querySelectorAll('.search-hits .hit-row').length === 1"));
        page.AssertNoErrors();
    }

    /// <summary>하위 방은 작업 폴더가 달라도 총괄 방 아래에. 접어도 기다리는 방 · 지금 방은 남고, 총괄 방이 휴지통에 가면 제자리로.</summary>
    [ReactFact]
    public async Task List_NestsSubRoomsUnderLead()
    {
        var lead = app.Store.Create("ws", PermissionLevel.Command, "opus", "가족 총괄");
        Room Sub(string title) => app.Store.Create("ToolWithCS", PermissionLevel.Command, "opus", title, shape: r => r with { IsSub = true, Lead = lead.Id });
        Room one = Sub("가족 하나"), two = Sub("가족 둘");
        var other = app.Store.Create("ToolWithCS", PermissionLevel.Command, "opus", "가족 아님");
        await using var page = await OpenAsync("/Room/" + one.Id);
        string Row(Room r) => $"document.querySelector('[data-room=\"{r.Id}\"]')";
        string In(string ws, Room r) => $"!!document.querySelector('[data-ws=\"{ws}\"] [data-room=\"{r.Id}\"]')";
        await page.WaitForAsync($"{In("ws", one)} && {In("ws", two)} && {In("toolwithcs", other)} && {Row(one)}.classList.contains('sub') && !{Row(other)}.classList.contains('sub')", "총괄 아래로");
        Assert.True(await page.EvalAsync<bool>($"!!({Row(lead)}.compareDocumentPosition({Row(two)}) & Node.DOCUMENT_POSITION_FOLLOWING)"));
        if (Environment.GetEnvironmentVariable("HB_SHOTS") is { } shots) await page.ScreenshotAsync(Path.Combine(shots, "subs-list.png"));

        await ClickAsync(page, $"[data-subs=\"{lead.Id}\"]");
        await page.WaitForAsync($"!{Row(two)} && {Row(one)} && {Row(lead)}", "접어도 지금 방은 남음");
        app.Services.GetRequiredService<RoomHub>().Send(two.Id, "approve please");
        await page.WaitForAsync($"{Row(two)}?.querySelector('.r-state')?.textContent === '승인 기다림'", "접어도 기다리는 방은 보임", ChatPage.TurnWait);
        app.Services.GetRequiredService<RoomHub>().Send(one.Id, "sleep");
        await page.WaitForAsync($"document.querySelector('[data-subs=\"{lead.Id}\"]').textContent.includes('실행 중 1')", "접은 묶음 제목에 도는 방 수", ChatPage.TurnWait);
        app.Services.GetRequiredService<RoomHub>().Stop(one.Id);
        app.Services.GetRequiredService<RoomHub>().Stop(two.Id);

        app.Store.Update(lead.Id, r => r with { DeletedAt = DateTimeOffset.Now });
        app.Services.GetRequiredService<RoomHub>().Touch(lead.Id);
        await page.WaitForAsync($"{In("toolwithcs", one)} && {In("toolwithcs", two)} && !{Row(one)}.classList.contains('sub')", "총괄이 없으면 제자리");
        app.Store.RemoveWhere(r => r.Id == lead.Id || r.Id == one.Id || r.Id == two.Id || r.Id == other.Id);
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task List_MarksRunningWaitingAndBackgroundRooms()
    {
        var hub = app.Services.GetRequiredService<RoomHub>();
        Room Make(string title, string ws = "ws") => app.Store.Create(ws, PermissionLevel.Command, "opus", title);
        var idle = Make("쉬는 방");
        var run = Make("도는 방");
        var runOn = Make("보고 있는 도는 방");
        var wait = Make("기다리는 방");
        var rest = Make("작업이 남은 방");
        var fail = Make("실패한 방");
        var other = Make("다른 폴더의 방", "ToolWithCS");
        await using var page = await OpenAsync("/Room/" + runOn.Id);
        string Row(Room r) => $"document.querySelector('[data-room=\"{r.Id}\"]')";
        try
        {
            hub.Send(run.Id, "sleep");
            hub.Send(runOn.Id, "sleep");
            hub.Send(wait.Id, "approve please");
            hub.Send(rest.Id, "bghang");
            hub.Send(fail.Id, "fail");
            await page.WaitForAsync($"{Row(run)}?.matches('.runs') && {Row(runOn)}?.matches('.runs.on') && {Row(wait)}?.matches('.waits') && {Row(rest)}?.matches('.rests') && {Row(fail)}?.querySelector('.r-state.err')", "표시", ChatPage.TurnWait);
            Assert.Equal("실행 중", await page.EvalAsync<string>($"{Row(run)}.querySelector('.r-state.run').textContent"));
            Assert.Equal("승인 기다림", await page.EvalAsync<string>($"{Row(wait)}.querySelector('.r-state.warn').textContent"));
            Assert.Equal("백그라운드 1", await page.EvalAsync<string>($"{Row(rest)}.querySelector('.r-state.rest').textContent"));
            Assert.False(await page.EvalAsync<bool>($"{Row(idle)}.matches('.runs, .waits, .rests') || !!{Row(idle)}.querySelector('.r-state')"));
            foreach (var theme in new[] { "dark", "light" })
            {
                await page.EvalAsync($"document.documentElement.dataset.theme = '{theme}'");
                // 색은 겹쳐 그리므로 보고 있는 방의 바탕 · 왼쪽 띠가 남는다
                Assert.True(await page.EvalAsync<bool>($"(() => {{ const s = e => getComputedStyle(e), a = s({Row(run)}), b = s({Row(runOn)}), w = s({Row(wait)}), i = s({Row(idle)}); return i.backgroundImage === 'none' && a.backgroundImage !== 'none' && a.backgroundImage === b.backgroundImage && w.backgroundImage !== a.backgroundImage && b.backgroundColor !== a.backgroundColor && b.boxShadow.includes('inset') && a.boxShadow === 'none'; }})()"), theme);
                // 백그라운드도 실행 중처럼 줄 바탕과 배지에 색이 있고, 상태마다 색이 다르다
                Assert.True(await page.EvalAsync<bool>($"(() => {{ const s = e => getComputedStyle(e), rows = [{Row(run)}, {Row(wait)}, {Row(rest)}], tags = [...rows, {Row(fail)}].map(e => s(e.querySelector('.r-state')).backgroundColor); return new Set(rows.map(e => s(e).backgroundImage)).size === 3 && new Set(tags).size === 4 && !tags.includes('rgba(0, 0, 0, 0)'); }})()"), theme);
                if (Environment.GetEnvironmentVariable("HB_SHOTS") is { } shots) await page.ScreenshotAsync(Path.Combine(shots, $"rooms-{theme}.png"));
            }
            var waiting = await page.EvalAsync<int>("document.querySelectorAll('[data-ws=ws] .waits').length"); // 앞 시험이 남긴 방이 있을 수 있다
            const string Head = "document.querySelector('[data-ws=ws] .ws-head').textContent";
            await page.WaitForAsync($"{Head}.includes('답 기다림 {waiting}') && {Head}.includes('실행 중 2')", "폴더 제목");
            await ClickAsync(page, "[data-ws=ws] .ws-head");
            await page.WaitForAsync($"!{Row(run)} && {Head}.includes('답 기다림 {waiting}') && {Head}.includes('실행 중 2')", "접어도 보임");
            Assert.DoesNotContain("실행 중", await page.EvalAsync<string>("document.querySelector('[data-ws=toolwithcs] .ws-head').textContent"));
            Assert.True(await page.EvalAsync<bool>("(() => { const h = document.querySelector('[data-ws=ws] .ws-head'); return h.scrollWidth <= h.clientWidth; })()"));
        }
        finally
        {
            await page.EvalAsync("localStorage.removeItem('hbchat.wsClosed')"); // 접은 것이 다음 시험에 남지 않게
            foreach (var r in new[] { run, runOn, wait, rest }) hub.Stop(r.Id);
            foreach (var r in new[] { idle, run, runOn, wait, rest, fail, other }) app.Store.Update(r.Id, x => x with { DeletedAt = DateTimeOffset.Now });
        }
    }

    [ReactFact]
    public async Task List_ShowsLoadingThenRooms_WithoutWaitingForTimer()
    {
        app.Room("바로 보이는 방");
        await using var page = await OpenAsync("/");
        // 새로 연 화면에서 목록 요청이 0.3초 묶음을 기다리지 않는다
        await page.WaitForAsync("['/api/rooms', '/api/appearance'].every(n => performance.getEntriesByType('resource').some(e => e.name.includes(n)))", "두 요청의 기록 (답이 온 뒤에 생김)");
        var delay = await page.EvalAsync<double>("(() => { const at = (n) => performance.getEntriesByType('resource').find(e => e.name.includes(n)).startTime; return at('/api/rooms') - at('/api/appearance'); })()");
        Assert.True(delay < 200, $"{delay}ms");
        await page.WaitForAsync("document.querySelector('.room')", "방 목록");
        Assert.DoesNotContain("받는 중", await page.EvalAsync<string>("document.querySelector('.rooms').textContent"));
        page.AssertNoErrors();
    }

    /// <summary>다른 창에서 바꾼 테마를 방이 아닌 화면도 따라간다 — 늦게 온 옛 답이 되돌리지 않는다.</summary>
    [ReactTheory]
    [InlineData("/")]
    [InlineData("/Settings")]
    public async Task Theme_ChangedElsewhere_Follows(string url)
    {
        app.Room("신호를 낼 방");
        const string theme = "document.documentElement.dataset.theme";
        var store = app.Services.GetRequiredService<ProfileStore>();
        store.SetTheme(ProfileStore.ThemeDiscord);
        await using var page = await OpenAsync(url);
        await page.WaitForAsync(theme + " === 'discord'", "처음 테마");
        // 첫 번째로 다시 읽은 답만 2초 늦춘다
        await page.EvalAsync("""
            (() => {
              const real = fetch;
              window.reads = 0;
              window.fetch = async (u, o) => {
                const first = String(u).includes('/api/appearance') && ++reads === 1;
                const res = await real(u, o);
                if (first) { await new Promise((r) => setTimeout(r, 2000)); window.lateCame = true; }
                return res;
              };
            })()
            """);
        await using var other = await OpenAsync("/Settings#tab-general");
        await other.WaitForAsync("document.querySelector('[name=theme]')", "다른 창의 설정");
        await PickAsync(other, "[name=theme]", ProfileStore.ThemeSystem);
        await page.WaitForAsync("reads === 1", "신호를 받고 다시 읽음");
        await other.WaitForAsync("document.querySelector('.note[role=status]')", "첫 저장이 끝남"); // 저장하는 동안 또 고른 것은 화면이 듣지 않는다
        await PickAsync(other, "[name=theme]", ProfileStore.ThemeLight);
        await page.WaitForAsync(theme + " === 'light'", "다른 창의 테마");
        await page.WaitForAsync("window.lateCame", "늦은 옛 답");
        await page.EvalAsync("new Promise((r) => setTimeout(r, 100))");
        Assert.Equal("light", await page.EvalAsync<string>(theme));
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task List_CtrlB_HidesAndRemembers()
    {
        var room = app.Room("접기");
        const string shown = "getComputedStyle(document.querySelector('.sidebar')).display !== 'none'";
        await using var page = await OpenAsync("/Room/" + room.Id);
        await page.WaitForAsync(shown, "목록");
        await page.EvalAsync("document.querySelector('.hide-btn').focus()");
        // 터미널 안의 Ctrl+B는 터미널 입력, 누르고 있어 자동 반복된 것은 번갈아 깜빡이지 않게 — 둘 다 그대로 둔다
        await page.EvalAsync("(() => { const h = document.createElement('div'); h.className = 'term-host'; h.id = 'term'; document.body.append(h); })()");
        await CtrlBAsync(page, "document.querySelector('#term')");
        await DrawnAsync(page);
        Assert.True(await page.EvalAsync<bool>(shown), "터미널 안");
        await CtrlBAsync(page, repeat: true);
        await DrawnAsync(page);
        Assert.True(await page.EvalAsync<bool>(shown), "자동 반복");
        await CtrlBAsync(page, "document.activeElement");
        await page.WaitForAsync($"!({shown}) && document.activeElement.matches('.list-btn')", "접고 여는 단추로 초점");
        await using (var again = await OpenAsync("/")) Assert.False(await again.EvalAsync<bool>(shown)); // 다음에 열어도 접힌 채
        await ClickAsync(page, ".list-btn");
        await page.WaitForAsync(shown + " && document.activeElement.matches('.search')", "펴고 검색칸으로");
        // 쓰던 중에 접고 펴면 초점은 입력칸에 그대로
        await page.EvalAsync("document.querySelector('#text').focus()");
        foreach (var state in new[] { $"!({shown})", shown })
        {
            await CtrlBAsync(page, "document.activeElement");
            await page.WaitForAsync(state, "접고 펴기");
            await DrawnAsync(page);
            Assert.Equal("text", await page.EvalAsync<string>("document.activeElement.id"));
        }
        await page.ResizeAsync(700, 800);
        await page.WaitForAsync($"innerWidth === 700 && !({shown})", "좁은 창");
        await DrawnAsync(page); // 화면이 너비 바뀜을 받은 뒤에
        await CtrlBAsync(page);
        Assert.Equal("1", await page.EvalAsync<string>("localStorage.getItem('hbchat.rooms')")); // 좁은 창에서는 듣지 않는다
        page.AssertNoErrors();
    }

    /// <summary>주소에 part가 든 요청을 화면에서 늦추거나(ms) 끊는다(null).</summary>
    private static Task StubAsync(ChatPage page, string part, int? ms) => page.EvalAsync($$"""
        (() => {
          const real = window.fetch;
          window.fetch = (url, init) => !String(url).includes({{Js(part)}}) ? real(url, init)
            : {{(ms is null ? "Promise.reject(new TypeError('끊김'))" : $"new Promise((r) => setTimeout(r, {ms})).then(() => real(url, init))")}};
        })()
        """);

    [ReactFact]
    public async Task NewRoom_SlowList_NeverSaysMissing_AndDoesNotPullBack()
    {
        await using var page = await OpenAsync("/");
        await page.WaitForAsync("document.querySelector('.card-form')", "새 방 양식");
        await StubAsync(page, "/api/rooms", 1200);
        await page.EvalAsync("(() => { window.titles = []; new MutationObserver(() => titles.push(document.querySelector('.hdr-title')?.textContent)).observe(document.body, { subtree: true, childList: true, characterData: true }); })()");
        await TypeAsync(page, "[name=title]", "목록보다 먼저 연 방");
        await ClickAsync(page, ".card-form .primary");
        await page.WaitForAsync("document.querySelector('.room.on') && titles.includes('목록보다 먼저 연 방')", "만든 방이 목록에도");
        Assert.False(await page.EvalAsync<bool>("titles.includes('없는 방')"));

        await ClickAsync(page, ".new-room");
        await page.WaitForAsync("document.querySelector('.card-form')", "다시 새 방");
        await StubAsync(page, "handler=Create", 600);
        await TypeAsync(page, "[name=title]", "만드는 동안 떠난 방");
        await ClickAsync(page, ".card-form .primary");
        await ClickAsync(page, ".side-foot a[href='/?trash=1']");
        await page.WaitForAsync("[...document.querySelectorAll('.r-name')].some(e => e.textContent === '만드는 동안 떠난 방')", "만들어짐");
        Assert.Equal("/?trash=1", await page.EvalAsync<string>(At));
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task List_UpdatesWhileSignalsKeepComing()
    {
        var room = app.Room("신호가 이어지는 방");
        await using var page = await OpenAsync("/");
        await page.WaitForAsync($"document.querySelector('[data-room=\"{room.Id}\"]')", "방 목록");
        await StubAsync(page, "/api/rooms", 1000); // 답이 다음 요청보다 늦게 온다
        app.Store.Update(room.Id, r => r with { Title = "바뀐 이름" });
        using var stop = new CancellationTokenSource();
        var hub = app.Services.GetRequiredService<RoomHub>();
        var signals = Task.Run(async () => { while (!stop.IsCancellationRequested) { hub.Touch(room.Id); await Task.Delay(100); } });
        try { await page.WaitForAsync($"document.querySelector('[data-room=\"{room.Id}\"] .r-name').textContent === '바뀐 이름'", "신호가 이어져도 새 목록"); }
        finally { await stop.CancelAsync(); await signals; }
    }

    [ReactFact]
    public async Task List_TwoWindowsKeepEachOthersFolds_PickingSurvivesSearch()
    {
        var a = app.Store.Create("ws", PermissionLevel.Command, "opus", "창 둘 가");
        app.Store.Create("ToolWithCS", PermissionLevel.Command, "opus", "창 둘 나");
        await using var one = await OpenAsync("/");
        await using var two = await OpenAsync("/");
        foreach (var p in new[] { one, two }) await p.WaitForAsync("document.querySelectorAll('.ws').length === 2", "폴더 묶음");
        await ClickAsync(one, "[data-ws=ws] .ws-head");
        await ClickAsync(two, "[data-ws=toolwithcs] .ws-head");
        const string both = "document.querySelectorAll('.ws-head[aria-expanded=false]').length === 2";
        await one.WaitForAsync(both, "다른 창에서 접은 것도");
        await two.WaitForAsync(both, "서로 덮지 않음");
        await one.EvalAsync("localStorage.removeItem('hbchat.wsClosed')");
        await two.WaitForAsync("!document.querySelector('.ws-head[aria-expanded=false]')", "다른 창을 따라 폄");

        await ClickAsync(two, ".list-tools .link", "고르기");
        await two.EvalAsync($"document.querySelector('[data-room=\"{a.Id}\"] input').click()");
        await TypeAsync(two, ".search", "창 둘");
        await two.WaitForAsync("document.querySelector('.picking').offsetParent === null", "검색하는 동안 숨김");
        await TypeAsync(two, ".search", "");
        await two.WaitForAsync("document.querySelector('.picking .danger')?.textContent === '휴지통으로 (1)'", "고른 것은 그대로");
    }

    [ReactFact]
    public async Task Trash_ShowsWorktreeNotice()
    {
        app.Services.GetRequiredService<WorktreeService>().State.AddNotice("wt-notice", "F:/tmp/wt", "남겨 둔 까닭");
        await using var page = await OpenAsync("/?trash=1");
        await page.WaitForAsync("document.querySelector('.banner.notice')?.textContent.includes('남겨 둔 까닭')", "워크트리 알림");
        await ClickAsync(page, ".banner.notice .btn");
        await page.WaitForAsync("!document.querySelector('.banner.notice')", "닫음");
    }

    [ReactFact]
    public async Task Settings_FailedSaveGoesBack_WideningAsks()
    {
        await using var page = await OpenAsync("/Settings#tab-general");
        await page.WaitForAsync("document.querySelector('[name=theme]')", "일반 탭");
        var theme = await page.EvalAsync<string>("document.querySelector('[name=theme]').value");
        await page.EvalAsync("(() => { window.realFetch = window.fetch; })()");
        await StubAsync(page, "/Settings", null); // 저장도 다시 받기도 안 되게
        await page.EvalAsync("document.querySelector('[name=theme]').focus()");
        await PickAsync(page, "[name=theme]", theme == "light" ? ProfileStore.ThemeDiscord : "light");
        await page.WaitForAsync($"document.querySelector('.set-box .error-line') && document.querySelector('[name=theme]').value === {Js(theme)}", "실패하면 앞 값으로");
        Assert.Equal("theme", await page.EvalAsync<string>("document.activeElement.name")); // 초점은 그대로
        await page.WaitForAsync("[...document.querySelectorAll('#tab-general > .error-line')].some(e => e.textContent.includes('새로 받지 못했어요'))", "옛 값이라는 알림");
        await page.EvalAsync("(() => { window.fetch = window.realFetch; window.confirm = (t) => { asked.push(t); return false; }; })()");

        await ClickAsync(page, "#tab-btn-work");
        await page.WaitForAsync("document.querySelector('[name=mode][value=allow]')", "작업 탭");
        await ClickAsync(page, "[name=mode][value=allow]");
        await ClickAsync(page, "#tab-btn-connect");
        await page.WaitForAsync("document.querySelector('[name=names]')", "연결 탭");
        await ClickAsync(page, "[name=names]");
        Assert.Equal(2, await page.EvalAsync<int>("asked.length"));
        Assert.True(await page.EvalAsync<bool>("document.querySelector('[name=mode][value=ask]').checked && !document.querySelector('[name=names]').checked"));

        // 저장하는 동안 이어 쓴 글은 성공해도 남는다
        await ClickAsync(page, "#tab-btn-general");
        await StubAsync(page, "handler=SnippetSave", 500);
        await TypeAsync(page, "form.add-form [name=name]", "이어쓰기");
        await TypeAsync(page, "form.add-form [name=text]", "보낸 글");
        await ClickAsync(page, "form.add-form .primary");
        await TypeAsync(page, "form.add-form [name=text]", "다음 글");
        await page.WaitForAsync("document.querySelector('[data-snippet=이어쓰기]')", "더함");
        Assert.Equal("다음 글", await page.EvalAsync<string>("document.querySelector('form.add-form [name=text]').value"));
    }

    [ReactFact]
    public async Task Settings_SavesInPlace_KeepsDrafts_OpensLinkedSection()
    {
        var room = app.Room("이름 바꿀 방");
        await using var page = await OpenAsync("/Settings#tab-general");
        await page.WaitForAsync("document.querySelector('[name=theme]')", "일반 탭");
        await PickAsync(page, "[name=theme]", "light");
        await page.WaitForAsync("document.documentElement.dataset.theme === 'light' && document.querySelector('.set-box .ok')", "테마가 바로 바뀜");
        Assert.Equal("light", app.Services.GetRequiredService<ProfileStore>().Theme());

        await TypeAsync(page, "form.add-form [name=name]", "리뷰");
        await TypeAsync(page, "form.add-form [name=text]", "/self-review");
        await ClickAsync(page, "form.add-form .primary");
        await page.WaitForAsync("document.querySelector('[data-snippet=리뷰]') && document.querySelector('form.add-form [name=name]').value === ''", "상용구 더함");
        await TypeAsync(page, "[data-snippet=리뷰] [name=text]", "쓰다 만 글");

        await ClickAsync(page, "#tab-btn-work");
        await page.WaitForAsync($"document.querySelector('[data-title=\"{room.Id}\"]')", "작업 탭");
        Assert.Equal("/Settings#tab-work", await page.EvalAsync<string>(At));
        Assert.False(await page.EvalAsync<bool>($"!!document.querySelector('[data-title=\"{room.Id}\"] .primary')")); // 바꾼 것이 없으면 저장 단추가 없다
        await TypeAsync(page, $"[data-title=\"{room.Id}\"] input", "바꾼 이름");
        await page.WaitForAsync($"document.querySelector('[data-title=\"{room.Id}\"] .primary')", "바꾸기 단추");
        await ClickAsync(page, $"[data-title=\"{room.Id}\"] .primary");
        await page.WaitForAsync($"!document.querySelector('[data-title=\"{room.Id}\"] .primary') && document.querySelector('[data-room=\"{room.Id}\"] .r-name').textContent === '바꾼 이름'", "목록에도 새 이름");

        await ClickAsync(page, "#tab-btn-general");
        Assert.Equal("쓰다 만 글", await page.EvalAsync<string>("document.querySelector('[data-snippet=리뷰] [name=text]').value")); // 탭을 오가도 남는다
        await ClickAsync(page, "[data-snippet=리뷰] .btn", "지우기");
        await page.WaitForAsync("!document.querySelector('[data-snippet=리뷰]') && asked.some(t => t.includes('리뷰'))", "묻고 지움");

        await page.EvalAsync("document.querySelector('#tab-btn-general').dispatchEvent(new KeyboardEvent('keydown', { key: 'End', bubbles: true }))");
        await page.WaitForAsync("document.activeElement.id === 'tab-btn-data' && document.querySelector('#backup')", "End로 마지막 탭");
        await page.EvalAsync("(() => { history.pushState(null, '', '/Settings#agy'); dispatchEvent(new PopStateEvent('popstate')); })()");
        await page.WaitForAsync("(() => { const top = document.querySelector('#agy')?.getBoundingClientRect().top; return top > 0 && top < 300; })()", "가리킨 섹션으로");
        page.AssertNoErrors();

        // 주소에 탭이 없으면 마지막에 본 탭. 깨진 주소여도 오류가 없다
        await ClickAsync(page, "#tab-btn-decor");
        await page.WaitForAsync("document.querySelector('#tab-btn-decor').ariaSelected === 'true'", "꾸미기 탭");
        await using var again = await OpenAsync("/Settings");
        await again.WaitForAsync("document.querySelector('#tab-btn-decor')?.ariaSelected === 'true'", "마지막에 본 탭");
        again.AssertNoErrors();
        await using var broken = await OpenAsync("/Settings#%E0%A4%A");
        await broken.WaitForAsync("document.querySelector('[role=tab][aria-selected=true]')", "깨진 주소");
        broken.AssertNoErrors();
    }

    /// <summary>느린 폴더의 답이 그 사이 친 주소를 덮거나 커서를 빼앗지 않는다. 손대지 않았으면 연 폴더의 주소가 들어간다.</summary>
    [ReactFact]
    public async Task Settings_FolderPicker_SlowAnswer_KeepsTypedAddress()
    {
        var up = Directory.CreateDirectory(app.Dir + "-slow").FullName;
        Directory.CreateDirectory(Path.Combine(up, "안"));
        try
        {
            await using var page = await OpenAsync("/Settings#tab-work");
            const string form = "form.add-form:has([aria-label='작업 폴더 경로'])", address = ".picker [aria-label='폴더 주소']", value = "document.querySelector(\"" + address + "\").value";
            await page.WaitForAsync($"document.querySelector(\"{form}\")", "작업 폴더 더하기");
            await StubAsync(page, "handler=Folders", 700);
            await ClickAsync(page, form + " .btn:not(.primary)");
            await page.WaitForAsync("document.querySelector('.picker')", "창");
            await page.EvalAsync($"document.querySelector(\"{address}\").focus()");
            await TypeAsync(page, address, up);
            await page.WaitForAsync("document.querySelector('.picker-list button')", "드라이브 목록");
            Assert.Equal(up, await page.EvalAsync<string>(value));
            Assert.True(await page.EvalAsync<bool>($"document.activeElement === document.querySelector(\"{address}\")"));
            await page.EvalAsync("document.querySelector('.picker form').requestSubmit()");
            await page.WaitForAsync("[...document.querySelectorAll('.picker-list button')].some(b => b.textContent === '안')", "친 폴더");
            await ClickAsync(page, ".picker-list button", "안");
            await page.WaitForAsync($"{value} === {Js(Path.Combine(up, "안"))}", "누른 폴더의 주소");
            page.AssertNoErrors();
        }
        finally
        {
            ChatApp.DeleteFolder(up);
        }
    }

    /// <summary>찾아보기는 경로 칸과 빈 이름 칸만 채운다 — 더하기는 확인 칸과 서버 검사를 그대로 거친다. 고를 수 없는 폴더는 단추가 꺼지고 까닭이 보인다.</summary>
    [ReactFact]
    public async Task Settings_FolderPicker_FillsFields_StillNeedsConfirm()
    {
        var up = Directory.CreateDirectory(app.Dir + "-pick").FullName;
        Directory.CreateDirectory(Path.Combine(up, "게임 (1)", "안"));
        try
        {
            await using var page = await OpenAsync("/Settings#tab-work");
            const string form = "form.add-form:has([aria-label='작업 폴더 경로'])";
            const string pick = ".picker .btn.primary";
            await page.WaitForAsync($"document.querySelector(\"{form}\")", "작업 폴더 더하기");
            await ClickAsync(page, form + " .btn:not(.primary)");
            await page.WaitForAsync($"document.querySelector('.picker-list button') && document.querySelector('{pick}').disabled", "드라이브 목록 — 고를 수 없음");

            async Task GoAsync(string path, string ready)
            {
                await TypeAsync(page, ".picker [aria-label='폴더 주소']", path);
                await page.EvalAsync("document.querySelector('.picker form').requestSubmit()");
                await page.WaitForAsync(ready, path);
            }
            await GoAsync(app.Dir, "document.querySelector('.picker .warn-text')"); // 이 앱의 데이터 폴더를 품은 폴더
            Assert.Contains("품거나", await page.EvalAsync<string>("document.querySelector('.picker .warn-text').textContent"));
            Assert.True(await page.EvalAsync<bool>($"document.querySelector('{pick}').disabled"));
            await GoAsync(Path.Combine(up, "없음"), "document.querySelector('.picker .error-line')");
            await GoAsync(up, "[...document.querySelectorAll('.picker-list button')].some(b => b.textContent === '게임 (1)')");
            // 주소를 적기만 하고 누르면 보던 폴더가 골라지므로, 열기 전에는 못 고른다
            Assert.False(await page.EvalAsync<bool>($"document.querySelector('{pick}').disabled"));
            await TypeAsync(page, ".picker [aria-label='폴더 주소']", Path.Combine(up, "게임 (1)"));
            await page.WaitForAsync($"document.querySelector('{pick}').disabled && document.querySelector('.picker').textContent.includes('이동을 누르면')", "적기만 한 주소");
            await ClickAsync(page, ".picker-list button", "게임 (1)");
            await page.WaitForAsync("[...document.querySelectorAll('.picker-list button')].some(b => b.textContent === '안')", "들어감");
            await ClickAsync(page, pick);
            await page.WaitForAsync("!document.querySelector('.picker')", "고르면 닫힘");
            const string fields = "[...document.querySelectorAll(\"" + form + " .field\")].map(f => f.value).join('|')";
            Assert.Equal($"게임 1|{Path.Combine(up, "게임 (1)")}", await page.EvalAsync<string>(fields));

            // 다시 고르면 넣어 준 이름은 따라 바뀌고, 직접 적은 이름은 남는다
            async Task AgainAsync(string path)
            {
                await ClickAsync(page, form + " .btn:not(.primary)");
                await page.WaitForAsync($"document.querySelector('{pick}')?.disabled === false", "칸의 폴더로 열림");
                await GoAsync(path, $"!document.querySelector('{pick}').disabled && document.querySelector('.picker .picker-row .mono.wrap').textContent === {System.Text.Json.JsonSerializer.Serialize(path)}");
                await ClickAsync(page, pick);
                await page.WaitForAsync("!document.querySelector('.picker')", "고르면 닫힘");
            }
            await AgainAsync(Path.Combine(up, "게임 (1)", "안"));
            Assert.Equal($"안|{Path.Combine(up, "게임 (1)", "안")}", await page.EvalAsync<string>(fields));
            await TypeAsync(page, form + " [name=name]", "내 게임");
            await AgainAsync(Path.Combine(up, "게임 (1)"));
            Assert.Equal($"내 게임|{Path.Combine(up, "게임 (1)")}", await page.EvalAsync<string>(fields));

            // 주소 칸의 Enter는 더하기 양식까지 올라가지 않는다 · 확인 칸 없이는 더하지 않는다
            Assert.False(await page.EvalAsync<bool>("!!document.querySelector('.set-box .ok, .set-box .error-line')"));
            await ClickAsync(page, form + " .primary");
            Assert.False(await page.EvalAsync<bool>("!!document.querySelector('[data-workspace=\"내 게임\"]')"));
            await ClickAsync(page, form + " [name=confirm]");
            await ClickAsync(page, form + " .primary");
            await page.WaitForAsync("document.querySelector('[data-workspace=\"내 게임\"]')", "더함");
            Assert.All(page.Errors, e => Assert.Contains("handler=Folders", e)); // 없는 폴더를 연 답만
        }
        finally
        {
            app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ChatOptions>>().Value.AppWorkspaces!.Remove("내 게임", []);
            ChatApp.DeleteFolder(up);
        }
    }

    /// <summary>연결 탭의 경로: .exe를 고르고 확인 칸을 체크해야 저장되고, 되돌리면 자동 값으로. 설정 파일에 적힌 것에는 단추가 없다.</summary>
    [ReactFact]
    public async Task Settings_Paths_PickExe_NeedsAgree_ThenBackToAuto()
    {
        await using var page = await OpenAsync("/Settings#tab-connect");
        var options = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ChatOptions>>().Value;
        const string row = "[data-path=unity]", pick = ".picker .btn.primary", files = "[...document.querySelectorAll('.picker-list button[aria-pressed]')]";
        await page.WaitForAsync($"document.querySelector('{row}')", "경로 절");
        Assert.Equal("설정 파일|0", await page.EvalAsync<string>("(() => { const r = document.querySelector('[data-path=claude]'); return r.querySelector('.badge').textContent + '|' + r.querySelectorAll('button').length; })()"));
        Assert.Equal("자동", await page.EvalAsync<string>($"document.querySelector('{row} .badge').textContent"));
        await ClickAsync(page, row + " .btn", "고르기");
        await page.WaitForAsync("document.querySelector('.picker-list button')", "고르기 창");

        async Task GoAsync(string path)
        {
            await TypeAsync(page, ".picker [aria-label='폴더 주소']", path);
            await page.EvalAsync("document.querySelector('.picker form').requestSubmit()");
        }
        await GoAsync(Path.GetDirectoryName(PathStoreTests.Dotnet)!);
        await page.WaitForAsync(files + ".some(b => b.textContent === 'dotnet.exe' && b.getAttribute('aria-pressed') === 'false')", "exe 목록");
        await ClickAsync(page, ".picker [name=agree]");
        Assert.True(await page.EvalAsync<bool>($"document.querySelector('{pick}').disabled")); // 파일을 고르지 않음
        await ClickAsync(page, ".picker [name=agree]");
        await GoAsync(Path.Combine(Path.GetDirectoryName(PathStoreTests.Dotnet)!, "dotnett.exe"));
        await page.WaitForAsync("document.querySelector('.picker .error-line')?.textContent.includes('그 파일이 없어요: dotnett.exe')", "없는 파일");
        await GoAsync($"\"{PathStoreTests.Dotnet}\""); // 탐색기의 "경로로 복사" 그대로
        await page.WaitForAsync(files + ".some(b => b.textContent === 'dotnet.exe' && b.getAttribute('aria-pressed') === 'true')", "붙여 넣은 파일이 골라짐");
        Assert.True(await page.EvalAsync<bool>($"document.querySelector('{pick}').disabled")); // 확인 칸 없음
        await ClickAsync(page, ".picker [name=agree]");
        await ClickAsync(page, pick);
        await page.WaitForAsync($"document.querySelector('{row} .badge').textContent === '고른 값'", "저장");
        Assert.Equal(PathStoreTests.Dotnet, options.ResolveUnityCli(), ignoreCase: true);

        await page.EvalAsync("(() => { window.asked = []; window.confirm = (t) => { asked.push(t); return true; }; })()");
        await ClickAsync(page, row + " .btn", "자동으로");
        await page.WaitForAsync($"document.querySelector('{row} .badge').textContent === '자동'", "되돌림");
        Assert.Contains("Unity CLI", await page.EvalAsync<string>("asked.join('|')"));
        Assert.Null(options.AppPaths!.Get(PathStore.Unity));
        Assert.Empty(page.Errors);
    }

    /// <summary>저장소 추가 창: 아래에서 찾기 → 고르기 → 바뀔 것 → 하기. 못 하는 저장소는 까닭을 말하고 나머지는 하며, 그 사이 달라진 저장소는 다시 보고 잇는다.</summary>
    [ReactFact]
    public async Task Settings_AddRepos_StepsBackAndForth_StopsOnlyTheBadOne()
    {
        using var orch = new OrchestrationCopy(app.Orchestration);
        var up = Directory.CreateDirectory(app.Dir + "-add").FullName;
        string Repo(string name) => TestGit.Init(Path.Combine(up, "repos", name));
        var (fresh, own, plain, known) = (Repo("fresh"), Repo("own"), Repo("plain"), Repo("known"));
        File.WriteAllText(Path.Combine(own, "CLAUDE.md"), "# 이 저장소의 규칙\n");
        File.WriteAllText(Path.Combine(orch.Folder, "tools", "sync-targets.local.txt"), known + "\n");
        File.WriteAllText(Path.Combine(known, ".mcp.json"), "{ 깨짐");
        Directory.Move(Path.GetDirectoryName(orch.PublishDll)!, Path.Combine(up, "publish")); // 자동 값으로는 못 찾아 골라야 한다
        var options = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ChatOptions>>().Value;
        var workspaces = options.AppWorkspaces!;
        Assert.Null(workspaces.Add("known", known, []));
        try
        {
            await using var page = await OpenAsync("/Settings#tab-work");
            string Box(string folder) => $".repos [data-repo=\"{folder.Replace("\\", "\\\\")}\"]";
            string Text(string folder) => $"(document.querySelector('{Box(folder).Replace("\\", "\\\\")}')?.textContent ?? '')";
            async Task GoAsync(string path)
            {
                await page.WaitForAsync("document.querySelector('.picker:not(.repos) .picker-list button')", "폴더 고르기 창");
                await TypeAsync(page, ".picker:not(.repos) [aria-label='폴더 주소']", path);
                await page.EvalAsync("document.querySelector('.picker:not(.repos) form').requestSubmit()");
                await page.WaitForAsync($"document.querySelector('.picker:not(.repos) .picker-row .mono.wrap').textContent === {System.Text.Json.JsonSerializer.Serialize(path)}", path);
            }
            async Task PreviewAsync()
            {
                await ClickAsync(page, ".repos .btn", "바뀔 것 보기");
                await page.WaitForAsync("document.querySelector('.repo-box') && ![...document.querySelectorAll('.repo-box')].some(b => b.textContent.includes('비교하는 중'))", "미리 보기 끝");
            }

            // hold로 끝나는 주소의 요청을 붙잡아 둔다 — 답이 오기 전 화면을 보려고
            await page.EvalAsync("""
                (() => { const real = window.fetch; window.held = []; window.hold = null;
                  window.fetch = (url, init) => !hold || !String(url).endsWith(hold) ? real(url, init) : new Promise((ok, no) => {
                    init.signal?.addEventListener('abort', () => no(init.signal.reason));
                    held.push({ signal: init.signal, go: () => { const sent = real(url, init); ok(sent); return sent.then(() => {}); } }); }); })()
                """);
            Task HoldAsync(string handler) => page.EvalAsync($"(() => {{ held = []; hold = 'handler={handler}'; }})()");
            Task HeldAsync() => page.WaitForAsync("held.length === 1", "보낸 요청");
            Task ReleaseAsync(bool all = true) => page.EvalAsync($"(() => {{ if ({(all ? "true" : "false")}) hold = null; return held.shift().go(); }})()");

            await page.WaitForAsync("document.querySelector('[data-workspace=known]')?.textContent.includes('.mcp.json을 읽지 못함')", "작업 폴더 목록");
            await ClickAsync(page, "#tab-work .btn", "저장소 추가");
            await GoAsync(up);
            await HoldAsync("FindRepos");
            await ClickAsync(page, ".picker .btn", "아래에서 저장소 찾기");
            await HeldAsync();
            await ClickAsync(page, ".repos .btn", "다른 폴더");
            await page.WaitForAsync("held[0].signal.aborted && document.querySelector('.picker:not(.repos)')", "찾던 것은 취소");
            await page.EvalAsync("(() => { hold = null; })()");
            await GoAsync(up);
            await ClickAsync(page, ".picker .btn", "아래에서 저장소 찾기");
            await page.WaitForAsync("document.querySelectorAll('.repos li[data-repo]').length === 4", "찾은 저장소 넷");
            Assert.True(await page.EvalAsync<bool>($"{Text(known)}.includes('이미') && document.querySelectorAll('.repos li input[type=checkbox]:disabled').length === 1"));
            Assert.True(await page.EvalAsync<bool>("document.querySelector('.repos .btn.primary').disabled")); // 아직 고른 것 없음
            foreach (var folder in new[] { fresh, own, plain }) await ClickAsync(page, Box(folder) + " input[type=checkbox]");
            await page.EvalAsync($"(s => {{ s.value = 'only'; s.dispatchEvent(new Event('change', {{ bubbles: true }})); }})(document.querySelector('{(Box(plain) + " select").Replace("\\", "\\\\")}'))");
            await TypeAsync(page, Box(plain) + " input.field", "Fresh");
            await page.WaitForAsync("document.querySelector('.repos > .warn-text')?.textContent.includes('fresh') && document.querySelector('.repos .btn.primary').disabled", "이름 겹침");
            await TypeAsync(page, Box(plain) + " input.field", "맨 폴더");

            await PreviewAsync();
            Assert.Contains("PROJECT.md로 옮기고", await page.EvalAsync<string>(Text(own)));
            Assert.Contains("파일은 건드리지 않아요", await page.EvalAsync<string>(Text(plain)));
            Assert.Contains("새 방은 연결을 끈 채 시작", await page.EvalAsync<string>(Text(plain)));
            Assert.Contains("publish 폴더를 몰라요", await page.EvalAsync<string>(Text(fresh)));
            async Task PublishAsync()
            {
                await ClickAsync(page, ".repos .repo-box .btn", "publish 폴더 고르기");
                await GoAsync(Path.Combine(up, "publish"));
                await ClickAsync(page, ".picker:not(.repos) .btn.primary");
            }
            await HoldAsync("SetPath");
            await PublishAsync();
            await HeldAsync();
            await ClickAsync(page, ".repos .btn", "뒤로");
            await ReleaseAsync();
            Assert.NotNull(options.PathSet(PathStore.Publish));
            Assert.Equal(4, await page.EvalAsync<int>("new Promise(r => setTimeout(() => r(document.querySelectorAll('.repos li[data-repo]').length), 100))")); // 저장하는 사이 뒤로 갔으면 그대로
            Assert.Null(options.AppPaths!.Set(PathStore.Publish, null));
            await PreviewAsync();
            await HoldAsync("PreviewRepo");
            await PublishAsync();
            await HeldAsync();
            await ReleaseAsync(all: false);
            await page.WaitForAsync($"{Text(fresh)}.includes('/publish/HB.Orchestration.Mcp.dll') && held.length === 1", "고른 publish 폴더로 다시 봄");
            Assert.False(await page.EvalAsync<bool>("!!document.querySelector('.repos > .check')")); // 다 보기 전에는 확인 칸이 없다
            await ReleaseAsync();
            Assert.Contains("새로 생길 규칙 파일 7개", await page.EvalAsync<string>(Text(fresh)));

            // 뒤로 갔다 와도 고른 것은 남고, 확인 칸은 다시 체크해야 한다
            await page.WaitForAsync("document.querySelector('.repos .check')", "확인 칸");
            await ClickAsync(page, ".repos > .check input");
            await ClickAsync(page, ".repos .btn", "뒤로");
            Assert.Equal("맨 폴더|3", await page.EvalAsync<string>($"document.querySelector('{(Box(plain) + " input.field").Replace("\\", "\\\\")}').value + '|' + document.querySelectorAll('.repos li input:checked').length"));
            await PreviewAsync();
            Assert.True(await page.EvalAsync<bool>("document.querySelector('.repos .btn.primary').disabled"));
            await ClickAsync(page, ".repos > .check input");
            File.WriteAllText(Path.Combine(fresh, "AGENTS.md"), "# 그 사이 생김\n");
            await HoldAsync("AddRepo");
            await ClickAsync(page, ".repos .btn.primary", "2개 추가하기");
            await HeldAsync();
            for (var i = 0; i < 3; i++) await page.PressEscapeAsync();
            Assert.True(await page.EvalAsync<bool>("document.querySelector('.repos').open && !held[0].signal")); // 하는 중에는 닫히지 않고, 보낸 추가는 취소할 수 없다
            await ReleaseAsync();
            await page.WaitForAsync("document.querySelector('.repos .btn.primary')?.textContent === '닫기'", "끝");
            Assert.Contains("달라져서", await page.EvalAsync<string>(Text(fresh)));
            Assert.Contains("추가했어요", await page.EvalAsync<string>(Text(plain)));
            Assert.Equal((false, ""), (File.Exists(Path.Combine(fresh, "CLAUDE.md")), string.Concat(Directory.GetFiles(plain))));

            File.Delete(Path.Combine(fresh, "AGENTS.md"));
            await ClickAsync(page, ".repos .btn", "안 된 1개 다시 보기");
            await page.WaitForAsync("document.querySelector('.repos > .check')", "다시 본 것");
            await ClickAsync(page, ".repos > .check input");
            await ClickAsync(page, ".repos .btn.primary", "1개 추가하기");
            await page.WaitForAsync($"{Text(fresh)}.includes('추가했어요')", "다시 해서 됨");
            await ClickAsync(page, ".repos .btn.primary", "닫기");
            await page.WaitForAsync("!document.querySelector('.picker') && document.querySelector('[data-workspace=fresh]') && document.querySelector('[data-workspace=\"맨 폴더\"]')", "목록에 보임");
            Assert.True(File.Exists(Path.Combine(fresh, ".claude", "settings.json")));
            Assert.Equal("# 이 저장소의 규칙\n", File.ReadAllText(Path.Combine(own, "CLAUDE.md")));
            page.AssertNoErrors();
        }
        finally
        {
            foreach (var name in new[] { "known", "fresh", "맨 폴더" }) workspaces.Remove(name, []);
            TestGit.Delete(up);
        }
    }

    [ReactFact]
    public async Task Settings_RefusalShows_AndMcpToggleAsks()
    {
        await using var page = await OpenAsync("/Settings#tab-connect");
        await page.WaitForAsync("document.querySelector('[data-tool]')", "연결 탭");
        const string form = "#tab-connect details form";
        await TypeAsync(page, form + " [name=name]", "mem");
        await TypeAsync(page, form + " [name=command]", "npx -y server-memory");
        await page.EvalAsync($"document.querySelector('{form} [name=confirm]').click()");
        await ClickAsync(page, form + " .primary");
        await page.WaitForAsync("document.querySelector('[data-mcp=mem]')", "더한 서버");
        await ClickAsync(page, "[data-mcp=mem] .switch");
        await page.WaitForAsync("asked.some(t => t.startsWith('모든 방에 기본으로 켤까요?')) && document.querySelector('[data-mcp=mem] .switch').checked", "묻고 켬");
        await page.WaitForAsync("!document.querySelector('[data-mcp=mem] .btn').disabled", "저장 끝"); // 저장하는 동안은 잠긴다
        await ClickAsync(page, "[data-mcp=mem] .btn", "빼기");
        await page.WaitForAsync("!document.querySelector('[data-mcp=mem]')", "뺌");

        await ClickAsync(page, "#tab-btn-work");
        await page.WaitForAsync("document.querySelector('#tab-work .add-form')", "작업 탭");
        await TypeAsync(page, "#tab-work .add-form [name=name]", "bad");
        await TypeAsync(page, "#tab-work .add-form [name=path]", "C:/Windows");
        await page.EvalAsync("document.querySelector('#tab-work .add-form [name=confirm]').click()");
        await ClickAsync(page, "#tab-work .add-form .primary");
        await page.WaitForAsync("document.querySelector('#tab-work .set-box .error-line')?.textContent", "거절한 까닭");
        Assert.Equal("C:/Windows", await page.EvalAsync<string>("document.querySelector('#tab-work .add-form [name=path]').value")); // 쓴 것은 그대로
    }

    /// <summary>너비마다 가로로 넘치지 않는다. HB_SHOTS에 폴더를 주면 그림도 남긴다.</summary>
    [ReactTheory]
    [InlineData("/", ".card-form")]
    [InlineData("/?trash=1", ".trash-list li")]
    [InlineData("/Settings#tab-general", "[data-profile]")]
    [InlineData("/Settings#tab-work", "[data-workspace]")]
    [InlineData("/Settings#tab-connect", "[data-tool]")]
    [InlineData("/Settings#tab-decor", "[data-face]")]
    [InlineData("/Settings#tab-data", "#backup")]
    public async Task Pages_FitEveryWidth(string path, string ready)
    {
        if (app.Store.All().All(r => r.DeletedAt is null))
            app.Store.Update(app.Room("휴지통에 든 이름이 아주 길어서 좁은 창에서는 줄을 바꿔야 하는 방").Id, r => r with { DeletedAt = DateTimeOffset.Now });
        await using var page = await OpenAsync(path);
        await page.WaitForAsync($"document.querySelector({Js(ready)})", path);
        await page.EvalAsync("document.querySelectorAll('.page details').forEach(d => { d.open = true; })");
        var shots = Environment.GetEnvironmentVariable("HB_SHOTS");
        foreach (var width in new[] { 1440, 1000, 760, 380 })
        {
            await page.ResizeAsync(width, 900);
            await page.WaitForAsync($"innerWidth === {width}", $"{width} 배치");
            var outside = await page.EvalAsync<string>("(() => { const right = document.querySelector('.page').getBoundingClientRect().right; return [...document.querySelectorAll('.page *')]" +
                ".filter(e => e.offsetParent && !e.closest('.sr-only, .out, .set-tabs') && e.getBoundingClientRect().right > right + 1).slice(0, 3).map(e => e.tagName + '.' + e.className + ' ' + e.textContent.slice(0, 40)).join(' | '); })()");
            Assert.True(outside == "", $"{path} {width}: 넘침 {outside}");
            if (shots is null) continue;
            await page.EvalAsync($"document.documentElement.dataset.theme = '{(width is 1000 or 380 ? "light" : "dark")}'");
            await page.ScreenshotAsync(Path.Combine(shots, $"page-{path.Split('/', '#')[^1]}-{width}.png"));
        }
    }
}
