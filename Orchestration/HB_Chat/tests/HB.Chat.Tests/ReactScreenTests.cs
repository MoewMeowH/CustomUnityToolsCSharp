using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using HB.Chat;
using HB.Chat.Pages;
using Microsoft.Extensions.DependencyInjection;

namespace HB.Chat.Tests;

/// <summary>React 화면이 쓰는 주소: 변경 탭 JSON · 토큰.</summary>
public sealed class ReactApiTests(ChatApp app) : IClassFixture<ChatApp>
{
    [Fact]
    public async Task ChangesJson_DiffJson_CommentWithToken()
    {
        var ws = ReactScreenTests.Repo(app);
        var room = app.Room("JSON");
        using var client = new HttpClient { BaseAddress = app.BaseAddress };

        var list = await client.GetAsync($"/Room/{room.Id}?handler=ChangesJson");
        Assert.True(list.Headers.CacheControl!.NoStore);
        var changes = JsonNode.Parse(await list.Content.ReadAsStringAsync())!;
        Assert.Null(changes["error"]);
        var files = changes["files"]!.AsArray();
        Assert.Equal(files.Count, (int)changes["mine"]! + (int)changes["other"]! + (int)changes["unknown"]!);
        var file = Assert.Single(files, f => (string)f!["path"]! == "f.txt")!;
        Assert.Equal(("M", "Unknown", false), ((string)file["status"]!, (string)file["origin"]!, (bool)file["staged"]!));

        var diff = JsonNode.Parse(await client.GetStringAsync($"/Room/{room.Id}?handler=ChangeDiffJson&path=f.txt"))!;
        var line = Assert.Single(diff["lines"]!.AsArray(), l => (string)l!["text"]! == "+B")!;
        Assert.Equal(("Add", 2, true), ((string)line["kind"]!, (int)line["new"]!, (bool)line["anchored"]!));

        foreach (var path in new[] { "same.txt", "../x", "" })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/Room/{room.Id}?handler=ChangeDiffJson&path={path}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/Room/000000000000?handler=ChangesJson")).StatusCode);

        async Task<HttpResponseMessage> Comment(string? token)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"/Room/{room.Id}?handler=DiffComment")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["path"] = "f.txt", ["token"] = (string)diff["token"]!, ["row"] = line["row"]!.ToString(), ["text"] = "왜?",
                    ["__RequestVerificationToken"] = token ?? "",
                }),
            };
            req.Headers.Add("Origin", app.BaseAddress.GetLeftPart(UriPartial.Authority));
            return await client.SendAsync(req);
        }
        var refused = await Comment(null);
        Assert.Equal((HttpStatusCode.BadRequest, ""), (refused.StatusCode, await refused.Content.ReadAsStringAsync())); // 화면은 글 없는 400을 토큰 거절로 본다
        var token = (string)JsonNode.Parse(await client.GetStringAsync("/v2/token"))!["token"]!;
        Assert.Equal(HttpStatusCode.OK, (await Comment(token)).StatusCode);
        diff = JsonNode.Parse(await client.GetStringAsync($"/Room/{room.Id}?handler=ChangeDiffJson&path=f.txt"))!;
        Assert.Equal("왜?", (string)Assert.Single(diff["comments"]!.AsArray())!["text"]!);

        // 되돌려 목록에서 빠지면 코멘트는 목록 쪽 묶음으로
        File.WriteAllText(Path.Combine(ws, "f.txt"), "a\nb\nc\n");
        changes = JsonNode.Parse(await client.GetStringAsync($"/Room/{room.Id}?handler=ChangesJson"))!;
        Assert.Equal("왜?", (string)Assert.Single(changes["orphans"]!.AsArray())!["text"]!);
    }
}

/// <summary>인덱스에 이 방이 고치지 않은 파일이 많을 때 (다른 시험의 목록과 섞이지 않게 앱을 따로 띄운다).</summary>
public sealed class ReactApiStagedTests(ChatApp app) : IClassFixture<ChatApp>
{
    [Fact]
    public async Task ChangesJson_StagedNotMine_IsCappedButCountsAll()
    {
        var ws = ReactScreenTests.Repo(app);
        const int many = ChangesJson.MaxStagedNotMine + 5;
        for (var i = 0; i < many; i++) File.WriteAllText(Path.Combine(ws, $"new{i}.txt"), "x\n");
        TestGit.Run(ws, "add", ".");
        using var client = new HttpClient { BaseAddress = app.BaseAddress };
        var changes = JsonNode.Parse(await client.GetStringAsync($"/Room/{app.Room("많음").Id}?handler=ChangesJson"))!;
        Assert.Equal(many + 1, (int)changes["stagedNotMineCount"]!); // f.txt도
        Assert.Equal(ChangesJson.MaxStagedNotMine, changes["stagedNotMine"]!.AsArray().Count);
    }
}

/// <summary>작업 폴더가 git 저장소가 아닐 때 (저장소 여부는 앱이 기억하므로 앱을 따로 띄운다).</summary>
public sealed class ReactApiNoRepoTests(ChatApp app) : IClassFixture<ChatApp>
{
    [Fact]
    public async Task ChangesJson_NotARepo_SaysWhy()
    {
        using var client = new HttpClient { BaseAddress = app.BaseAddress };
        var changes = JsonNode.Parse(await client.GetStringAsync($"/Room/{app.Room("없음").Id}?handler=ChangesJson"))!;
        Assert.Contains("git 저장소가 아니", (string?)changes["error"]);
        Assert.Empty(changes["files"]!.AsArray());
    }
}

/// <summary>화면 빌드 결과(wwwroot/v2, git 제외)와 원본.</summary>
internal static class ReactBuild
{
    private static readonly string Src = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src"));
    private static readonly string Index = Path.Combine(Src, "HB.Chat", "wwwroot", "v2", "index.html");

    /// <summary>화면 시험을 돌 수 없는 까닭 — 통과가 아니라 '건너뜀'으로 보인다.</summary>
    public static string? WhyNot => !File.Exists(Index) ? "화면을 빌드하지 않음 (src/HB.Chat.Web/build.cmd)"
        : AgentBrowser.FindInstalled() is null ? "브라우저 없음" : null;

    /// <summary>빌드한 뒤에 바뀐 원본 파일.</summary>
    public static IReadOnlyList<string> Newer()
    {
        var web = Path.Combine(Src, "HB.Chat.Web");
        var built = File.GetLastWriteTimeUtc(Index);
        return [.. Directory.EnumerateFiles(web).Concat(Directory.EnumerateFiles(Path.Combine(web, "src"), "*", SearchOption.AllDirectories))
            .Where(f => File.GetLastWriteTimeUtc(f) > built).Select(f => Path.GetRelativePath(web, f))];
    }
}

public sealed class ReactFactAttribute : FactAttribute
{
    public ReactFactAttribute() => Skip = ReactBuild.WhyNot;
}

public sealed class ReactTheoryAttribute : TheoryAttribute
{
    public ReactTheoryAttribute() => Skip = ReactBuild.WhyNot;
}

/// <summary>React 화면을 실제 브라우저로. 빌드하지 않았거나 브라우저가 없으면 건너뛰고, 빌드가 원본보다 옛것이면 실패한다.</summary>
public sealed class ReactScreenTests(ChatApp app, ChatBrowser browser) : IClassFixture<ChatApp>, IClassFixture<ChatBrowser>
{
    [ReactFact]
    public void Build_IsNotOlderThanSource()
    {
        var newer = ReactBuild.Newer();
        Assert.True(newer.Count == 0, "화면 빌드가 원본보다 옛것입니다 — src/HB.Chat.Web/build.cmd를 실행하세요. 바뀐 파일: " + string.Join(", ", newer));
    }

    /// <summary>시험 작업 폴더를 저장소로 만들고 f.txt를 고쳐 둔다 (same.txt는 그대로).</summary>
    internal static string Repo(ChatApp app)
    {
        var ws = Path.Combine(app.Dir, "ws");
        if (!Directory.Exists(Path.Combine(ws, ".git")))
        {
            TestGit.Init(ws);
            File.WriteAllText(Path.Combine(ws, "f.txt"), "a\nb\nc\n");
            File.WriteAllText(Path.Combine(ws, "same.txt"), "x\n");
            TestGit.Run(ws, "add", ".");
            TestGit.Run(ws, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "first");
        }
        File.WriteAllText(Path.Combine(ws, "f.txt"), "a\nB\nc\n");
        return ws;
    }

    /// <summary>시험마다 먼저 만든다 — 앱은 '저장소 아님'도 5분 기억해서, 방이 먼저 돌면 변경 탭이 비어 있다.</summary>
    private readonly string _ws = Repo(app);
    private RoomHub Hub => app.Services.GetRequiredService<RoomHub>();
    private Room CommandRoom(string title) => app.Store.Create("ws", PermissionLevel.Command, "opus", title);

    /// <summary>계획 카드는 '계획 먼저'를 켠 방에서만 뜬다.</summary>
    private Room PlanRoom(string title)
    {
        var room = CommandRoom(title);
        app.Store.Update(room.Id, r => r with { PlanNext = true });
        return room;
    }

    private Task<ChatPage> OpenAsync(Room room) => OpenAsync(room.Id);
    private Task<ChatPage> OpenAsync(string id) => OpenRoomAsync(browser, app, id);

    /// <summary>끝난 카드 줄 · 답 말풍선은 턴이 끝나 기록을 받으면 사라진다 — 기록을 조금 늦게 받게 하고, 지나간 것을 window.done에 적어 둔다.</summary>
    internal static async Task<ChatPage> OpenRoomAsync(ChatBrowser browser, ChatApp app, string id)
    {
        var page = await browser.OpenAsync(app.NewUrl("/Room/" + id), 1440, 900, ".hdr-title");
        await page.EvalAsync("(() => { const real = fetch; window.fetch = async (u, o) => { if (String(u).includes('MessagesJson')) await new Promise(r => setTimeout(r, 200)); return real(u, o); }; window.done = []; const seen = new WeakSet(); new MutationObserver(() => document.querySelectorAll('.done-line, .msg.answer').forEach(e => { " +
            "if (!seen.has(e)) { seen.add(e); window.done.push(e.textContent + (e.matches('.denied') ? ' [거절]' : '')); } })).observe(document.body, { childList: true, subtree: true }); })()");
        return page;
    }

    /// <summary>그 글이 든 끝난 카드 줄이 있었다.</summary>
    internal static string Done(string text, bool denied = false) => $"window.done.some(t => t.includes({Js(text)}) && t.endsWith(' [거절]') === {(denied ? "true" : "false")})";

    internal static string Js(string? text) => JsonSerializer.Serialize(text);

    internal static Task ClickAsync(ChatPage page, string selector, string? text = null) =>
        page.EvalAsync($"[...document.querySelectorAll({Js(selector)})].find(e => !{Js(text)} || e.textContent.trim() === {Js(text)}).click()");

    /// <summary>React 입력칸은 값을 스스로 기억하므로 브라우저의 원래 setter로 넣고 input을 알린다.</summary>
    internal static Task TypeAsync(ChatPage page, string selector, string text) =>
        page.EvalAsync($"(() => {{ const e = document.querySelector({Js(selector)}); Object.getOwnPropertyDescriptor(Object.getPrototypeOf(e), 'value').set.call(e, {Js(text)}); " +
                       "e.dispatchEvent(new Event('input', { bubbles: true })); })()");

    /// <summary>코드 블록 속 code가 그 pre의 글꼴 · 크기 · 줄 간격을 그대로 쓰는지.</summary>
    internal static async Task AssertCodeFontAsync(ChatPage page, string box)
    {
        await page.WaitForAsync($"document.querySelector('{box} pre code')", "코드 블록");
        const string font = "(e => { const s = getComputedStyle(e); return [s.fontFamily, s.fontSize, s.lineHeight].join(' / '); })";
        var pre = await page.EvalAsync<string>($"{font}(document.querySelector('{box} pre code').closest('pre'))");
        Assert.Contains("JetBrains Mono", pre);
        Assert.Equal(pre, await page.EvalAsync<string>($"{font}(document.querySelector('{box} pre code'))"));
    }

    /// <summary>곁칸 탭 고르기 (고른 탭은 브라우저가 기억해 다른 시험에서도 이어진다).</summary>
    internal static async Task TabAsync(ChatPage page, string tab)
    {
        await page.WaitForAsync($"document.querySelector('[data-tab=\"{tab}\"]')", tab + " 탭");
        if (!await page.EvalAsync<bool>($"document.querySelector('[data-tab=\"{tab}\"]').ariaSelected === 'true'")) // 열린 탭을 다시 누르면 접힌다
            await ClickAsync(page, $"[data-tab=\"{tab}\"]");
    }

    private async Task<ChatPage> OpenChangesAsync(Room room)
    {
        var page = await OpenAsync(room);
        await TabAsync(page, "changes");
        return page;
    }

    [ReactFact]
    public async Task Card_Allow_ClosesInOtherWindow()
    {
        var room = CommandRoom("허용");
        await using var page = await OpenAsync(room);
        await using var other = await OpenAsync(room);
        Hub.Send(room.Id, "approve please");
        await page.WaitForAsync("document.querySelector('.approve-cmd')?.textContent === 'git status'", "명령 카드", ChatPage.TurnWait);
        await other.WaitForAsync("document.querySelector('.approve-cmd')?.textContent === 'git status'", "다른 창의 카드");
        Assert.Equal("기다림 1", await page.EvalAsync<string>("document.querySelector('.wait-badge').textContent"));
        await page.WaitForAsync("document.querySelector('.room.on .r-state')?.textContent === '승인 기다림'", "방 목록 상태");
        await ClickAsync(page, ".acts .btn", "허용");
        await page.WaitForAsync(Done("승인 허용"), "끝난 줄");
        await other.WaitForAsync("!document.querySelector('[data-card]') && " + Done("승인 허용"), "다른 창의 카드 닫힘");
        page.AssertNoErrors();
        other.AssertNoErrors();
    }

    [ReactFact]
    public async Task Card_DenyReasonReachesClaude_AndAnswerElsewhereCloses()
    {
        var room = CommandRoom("거절");
        var events = Hub.Subscribe(room.Id);
        await using var page = await OpenAsync(room);
        Hub.Send(room.Id, "approve please");
        await page.WaitForAsync("document.querySelector('.reason')", "카드", ChatPage.TurnWait);
        await TypeAsync(page, ".reason", "지금은 안 돼");
        await ClickAsync(page, ".acts .btn", "거절");
        await page.WaitForAsync(Done("승인 거절", denied: true), "거절 줄");
        using var cancel = new CancellationTokenSource(ChatPage.TurnWait);
        LiveEvent ev;
        do ev = await events.Reader.ReadAsync(cancel.Token); while (ev.Kind != "end");
        Assert.Contains("지금은 안 돼", ev.Text);

        // 다른 곳에서 답한 카드는 여기서도 닫힌다
        var other = PlanRoom("다른 곳");
        await using var second = await OpenAsync(other);
        Hub.Send(other.Id, "plan default");
        await second.WaitForAsync("document.querySelector('.plan-text')", "계획 카드", ChatPage.TurnWait);
        var card = await second.EvalAsync<string>("document.querySelector('[data-card]').dataset.card");
        Assert.Null(Hub.Decide(other.Id, card, ApprovalChoice.Allow, null));
        await second.WaitForAsync("!document.querySelector('[data-card]') && " + Done("계획 승인"), "계획 끝난 줄");
        page.AssertNoErrors();
        second.AssertNoErrors();
    }

    [ReactFact]
    public async Task Card_OutsideWriteWaitingBeforeOpen_AndPlan()
    {
        var room = CommandRoom("폴더 밖");
        var events = Hub.Subscribe(room.Id);
        // 시험 앱 폴더 안은 (가짜) claude 자리라 카드 없이 거절된다. 가짜 claude는 실제로 쓰지 않는다
        var outside = Path.Combine(app.Dir + "-elsewhere", "note.txt");
        Hub.Send(room.Id, "writeto " + outside);
        using var cancel = new CancellationTokenSource(ChatPage.TurnWait);
        while ((await events.Reader.ReadAsync(cancel.Token)).Kind != "approval") { }
        await using var page = await OpenAsync(room); // 카드가 온 뒤에 연다
        await page.WaitForAsync("document.querySelector('.warn-line')?.textContent.includes('작업 폴더 밖 파일 쓰기')", "폴더 밖 경고");
        Assert.Equal(outside, await page.EvalAsync<string>("document.querySelector('.approve-cmd').textContent"));
        Assert.StartsWith("쓸 내용: content=xxx", await page.EvalAsync<string>("document.querySelectorAll('.approve-cmd')[1].textContent")); // 무엇을 쓰는지도 보고 허용한다
        await ClickAsync(page, ".acts .btn", "허용");
        await page.WaitForAsync(Done("승인 허용"), "끝난 줄");

        var plan = PlanRoom("계획");
        await using var second = await OpenAsync(plan);
        Hub.Send(plan.Id, "plan default");
        await second.WaitForAsync("document.querySelector('.plan-text')", "계획 카드", ChatPage.TurnWait);
        await ClickAsync(second, ".acts .btn", "승인하고 진행");
        await second.WaitForAsync(Done("계획 승인"), "계획 승인 줄");
        page.AssertNoErrors();
        second.AssertNoErrors();
    }

    /// <summary>승인 카드는 받은 입력을 빠뜨리지 않고, 위험하거나 다 보이지 않으면 거절만 된다 — 항목이 빠지면 모르고 허용하게 된다.</summary>
    [ReactTheory]
    [InlineData("""{"command":"git push","description":"Push it","timeout":5000}""", "git push|Claude 설명: Push it|추가 입력: timeout=5000", "허용|거절")]
    [InlineData("""{"command":"npm run dev","run_in_background":true}""", "npm run dev|추가 입력: run_in_background=true|백그라운드: 답이 끝난 뒤에도 최대 120분 계속 돌아요. 대화 아래 '지금 끝내기'로 먼저 끝낼 수 있어요.", "허용|이 턴 동안 묻지 않기|거절")]
    [InlineData("""{"command":"ls","dangerouslyDisableSandbox":true}""", "ls|추가 입력: dangerouslyDisableSandbox=true|위험한 입력(dangerously · bypass)이 있어 거절만 할 수 있어요.", "거절")]
    [InlineData("""{"command":"echo a","note":"LONG"}""", "echo a|추가 입력: note=LONG…|명령이나 입력이 너무 길어 끝까지 보이지 않아요. 거절만 할 수 있어요.", "거절")]
    public async Task Card_ShowsEveryInput_DenyOnlyWhenUnclear(string input, string lines, string buttons)
    {
        var room = CommandRoom("카드 글");
        await using var page = await OpenAsync(room);
        Hub.Send(room.Id, "visit - denied Bash " + input.Replace("LONG", new string('n', ApprovalRequest.MaxExtraValueChars + 100)));
        await page.WaitForAsync("document.querySelector('.approve-card')", "카드", ChatPage.TurnWait);
        static string Read(string parts) => $"[...document.querySelectorAll('{parts}')].map(e => e.textContent).join('|')";
        Assert.Equal(lines.Replace("LONG", new string('n', ApprovalRequest.MaxExtraValueChars)), await page.EvalAsync<string>(Read(".approve-card .approve-cmd, .approve-card .desc, .approve-card .warn-line")));
        Assert.Equal(buttons, await page.EvalAsync<string>(Read(".approve-card .acts button")));
        await ClickAsync(page, ".acts .btn", "거절");
        await page.WaitForAsync(Done("승인 거절", denied: true), "거절");
        page.AssertNoErrors();
    }

    /// <summary>누른 순간 다른 곳에서 이미 답했으면(409) 오류 대신 실제 결과로 닫힌다.</summary>
    [ReactFact]
    public async Task Card_AlreadyAnswered_ShowsRealResult()
    {
        var room = CommandRoom("이미 답함");
        await using var page = await OpenAsync(room);
        Hub.Send(room.Id, "approve please");
        await page.WaitForAsync("document.querySelector('[data-card]')", "카드", ChatPage.TurnWait);
        var card = await page.EvalAsync<string>("document.querySelector('[data-card]').dataset.card");
        // 누른 요청을 붙잡아 두고 그 사이 다른 곳에서 거절한다
        await page.EvalAsync("(() => { const real = fetch; window.fetch = async (u, o) => { if (String(u).includes('Approve')) { window.held = true; await new Promise(r => window.release = r); " +
            "const res = await real(u, o); window.status409 = res.status; return res; } return real(u, o); }; })()");
        await ClickAsync(page, ".acts .btn", "허용");
        await page.WaitForAsync("window.held && window.release", "붙잡은 요청");
        Assert.Null(Hub.Decide(room.Id, card, ApprovalChoice.Deny, null));
        await page.EvalAsync("window.release()");
        await page.WaitForAsync("window.status409 === 409 && " + Done("승인 거절", denied: true), "실제 결과");
        Assert.False(await page.EvalAsync<bool>("!!document.querySelector('.error-line')"));
    }

    [ReactFact]
    public async Task Changes_CommentDraftSurvives_Inserts_AndGoesStale()
    {
        var room = app.Room("변경");
        var next = app.Room("옆방");
        await using var page = await OpenChangesAsync(room);
        const string file = "[data-change=\"f.txt\"]";
        await page.WaitForAsync($"document.querySelector('{file}')", "파일 줄");
        await ClickAsync(page, file);
        await page.WaitForAsync("document.querySelector('.dl.add .code')?.textContent === '+B'", "diff");
        await ClickAsync(page, ".dl.add .dc");
        await page.WaitForAsync("document.activeElement?.tagName === 'TEXTAREA'", "코멘트 칸 초점");
        await TypeAsync(page, ".diff-form textarea", "쓰던 글");

        // 줄이 밀린 새 diff로 다시 받아도, 다른 방에 다녀와도 쓰던 글이 같은 줄에 남는다
        File.WriteAllText(Path.Combine(_ws, "f.txt"), "0\na\nB\nc\n");
        await ClickAsync(page, ".diff-view .btn", "다시 받기");
        await page.WaitForAsync("document.querySelectorAll('.dl.add').length === 2", "새 diff");
        const string kept = "document.querySelector('.diff-form textarea')?.value === '쓰던 글' && document.querySelector('.diff-form').previousElementSibling.querySelector('.code').textContent === '+B'";
        await page.WaitForAsync(kept, "쓰던 글 (다시 받기)");
        await ClickAsync(page, $"[data-room=\"{next.Id}\"]");
        await page.WaitForAsync("document.querySelector('.hdr-title').textContent === '옆방' && !document.querySelector('.diff-form')", "옆방");
        await page.EvalAsync("history.back()");
        await page.WaitForAsync($"document.querySelector('.hdr-title').textContent === '변경' && document.querySelector('{file}')", "뒤로");
        await ClickAsync(page, file);
        await page.WaitForAsync(kept, "쓰던 글 (방 이동)");

        await ClickAsync(page, ".diff-form .btn", "저장");
        await page.WaitForAsync("document.querySelector('.diff-cmt-text')?.textContent === '쓰던 글' && !document.querySelector('.diff-form')", "코멘트 카드");
        Assert.Equal("f.txt:3", await page.EvalAsync<string>("document.querySelector('[data-comment] .mono').textContent"));
        await TypeAsync(page, "#text", "먼저 쓴 글  ");
        await ClickAsync(page, "[data-comment] .btn", "입력창에 넣기");
        await page.WaitForAsync("document.querySelector('#text').value === '먼저 쓴 글\\n\\nf.txt:3\\n> +B\\n쓰던 글'", "입력칸에 넣은 코멘트");

        // 파일이 바뀌면 옛 코멘트 묶음으로, 지우면 없어진다
        File.WriteAllText(Path.Combine(_ws, "f.txt"), "a\nBB\nc\n");
        await ClickAsync(page, ".diff-view .btn", "다시 받기");
        await page.WaitForAsync("document.querySelector('.diff-stale .diff-cmt-text')", "옛 코멘트");
        Assert.False(await page.EvalAsync<bool>("[...document.querySelectorAll('.diff-stale .btn')].some(b => b.textContent === '입력창에 넣기')")); // 지금 없는 줄
        await ClickAsync(page, ".diff-stale .btn", "지우기");
        await page.WaitForAsync("!document.querySelector('[data-comment]')", "지움");
        Assert.Empty(app.Services.GetRequiredService<DiffComments>().All(room.Id));
        page.AssertNoErrors();
    }

    /// <summary>지운 방 · 틀린 주소: 다른 방으로 갈 목록이 보이고, 없는 방에 계속 다시 붙지 않는다.</summary>
    [ReactFact]
    public async Task MissingRoom_SaysSoAndListsOthers()
    {
        var other = app.Room("다른 방");
        await using var page = await OpenAsync("0123456789ab");
        await page.WaitForAsync($"document.querySelector('[data-room=\"{other.Id}\"]')", "방 목록");
        await page.WaitForAsync("document.querySelector('.hdr-title').textContent === '없는 방' && document.querySelector('.feed').textContent.includes('방을 찾지 못했어요')", "없는 방 안내");
        await page.WaitForAsync("!document.querySelector('.hdr-sub').textContent.includes('연결 끊김')", "끊김으로 보이지 않음");
        Assert.False(await page.EvalAsync<bool>("!!document.querySelector('.dock-btn, .shade.dock')")); // 열 곁칸이 없다
        var late = app.Room("나중 방");
        Hub.Send(late.Id, "hello"); // 목록 신호는 계속 받는다
        await page.WaitForAsync($"document.querySelector('[data-room=\"{late.Id}\"]')", "나중에 생긴 방");
    }

    /// <summary>'이 턴 동안 묻지 않기'는 켜져 있는 동안 보이고 여기서 끌 수 있다. 끝난 줄은 턴이 끝나면 치운다.</summary>
    [ReactFact]
    public async Task TurnAllow_ShowsAndTurnsOff_DoneLinesClearAtEnd()
    {
        var room = CommandRoom("턴 허용");
        await using var page = await OpenAsync(room);
        Hub.Send(room.Id, "approve3");
        await page.WaitForAsync("document.querySelector('.approve-cmd')?.textContent === 'echo one'", "첫 카드", ChatPage.TurnWait);
        Assert.False(await page.EvalAsync<bool>("!!document.querySelector('.trust-line')"));
        await ClickAsync(page, ".acts .btn", "이 턴 동안 묻지 않기");
        await page.WaitForAsync("document.querySelector('.approve-cmd')?.textContent === 'git push' && document.querySelector('.trust-line')", "켜짐 줄", ChatPage.TurnWait);
        await using (var second = await OpenAsync(room)) // 나중에 연 창에도
            await second.WaitForAsync("document.querySelector('.trust-line')", "나중에 연 창");
        await ClickAsync(page, ".trust-line .btn", "끄기");
        await page.WaitForAsync("!document.querySelector('.trust-line')", "꺼짐");
        await using (var third = await OpenAsync(room)) // 서버에서도 꺼졌다 — 새로 연 창에 표시가 없다
        {
            await third.WaitForAsync("document.querySelector('.approve-cmd')", "꺼진 뒤 연 창");
            Assert.False(await third.EvalAsync<bool>("!!document.querySelector('.trust-line')"));
        }
        await ClickAsync(page, ".acts .btn", "거절");
        await page.WaitForAsync("window.done.length === 2 && !document.querySelector('.done-line') && document.querySelector('.hdr-sub').textContent === '실패'", "턴 끝", ChatPage.TurnWait); // 가짜 claude는 거절되면 실패로 끝난다

        Hub.Send(room.Id, "approve please");
        await page.WaitForAsync("document.querySelector('.approve-cmd')?.textContent === 'git status'", "다음 턴 카드", ChatPage.TurnWait);
        Assert.Equal(0, await page.EvalAsync<int>("document.querySelectorAll('.done-line').length"));
        Hub.Stop(room.Id);
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task Card_AlwaysFolder_EndsAsAllowed()
    {
        var outside = app.Dir + "-always";
        Directory.CreateDirectory(outside);
        try
        {
            var room = app.Store.Create("ws", PermissionLevel.App, "opus", "늘 허용");
            await using var page = await OpenAsync(room);
            Hub.Send(room.Id, "writeto " + Path.Combine(outside, "note.txt"));
            await page.WaitForAsync("document.querySelector('.approve-card')", "카드", ChatPage.TurnWait);
            await ClickAsync(page, ".acts .btn", "이 폴더 늘 허용");
            await page.WaitForAsync(Done("늘 허용"), "끝난 줄");
            page.AssertNoErrors();
        }
        finally
        {
            ChatApp.DeleteFolder(outside);
        }
    }

    /// <summary>목록에 없는 파일의 코멘트 둘을 잇달아 지워도 먼저 지운 것이 되살아나지 않는다.</summary>
    [ReactFact]
    public async Task Changes_DeleteTwoOrphans_BothStayGone()
    {
        var room = app.Room("코멘트 둘");
        var comments = app.Services.GetRequiredService<DiffComments>();
        const string gone = "@@ -1 +1 @@\n-a\n+b\n";
        foreach (var text in new[] { "하나", "둘" })
            Assert.Null(comments.Add(room.Id, "gone.txt", gone, false, DiffLines.Token(gone), 1, text).Error);
        await using var page = await OpenChangesAsync(room);
        await page.WaitForAsync("document.querySelectorAll('.diff-stale [data-comment]').length === 2", "코멘트 둘");
        await page.EvalAsync("document.querySelectorAll('.diff-stale [data-comment] .btn').forEach(b => b.click())");
        await page.WaitForAsync("!document.querySelector('.diff-stale [data-comment]')", "둘 다 지움");
        Assert.Empty(comments.All(room.Id));
        page.AssertNoErrors();
    }

    /// <summary>쓰던 줄이 사라진 글은 새로 연 칸으로 옮겨 가고, 버리기 카드가 같은 글을 같이 쥐고 있지 않는다.</summary>
    [ReactFact]
    public async Task Changes_LostDraftMovesToNewForm()
    {
        var room = app.Room("사라진 줄");
        await using var page = await OpenChangesAsync(room);
        const string file = "[data-change=\"f.txt\"]";
        await page.WaitForAsync($"document.querySelector('{file}')", "파일 줄");
        await ClickAsync(page, file);
        await page.WaitForAsync("document.querySelector('.dl.add .code')?.textContent === '+B'", "diff");
        await ClickAsync(page, ".dl.add .dc");
        await page.WaitForAsync("document.querySelector('.diff-form')", "코멘트 칸");
        await TypeAsync(page, ".diff-form textarea", "옮길 글");
        File.WriteAllText(Path.Combine(_ws, "f.txt"), "a\nZ\nc\n");
        await ClickAsync(page, ".diff-view .btn", "다시 받기");
        await page.WaitForAsync("[...document.querySelectorAll('.btn')].some(b => b.textContent === '버리기')", "사라진 줄 카드");
        await ClickAsync(page, ".dl.add .dc");
        await page.WaitForAsync("document.querySelector('.diff-form textarea')?.value === '옮길 글'", "새 칸");
        Assert.False(await page.EvalAsync<bool>("[...document.querySelectorAll('.btn')].some(b => b.textContent === '버리기')"));
        page.AssertNoErrors();
    }

    /// <summary>줄이 사라진 글도 입력창으로 옮길 수 있고, 옮기면 카드가 남지 않는다 (다시 받아도).</summary>
    [ReactFact]
    public async Task Changes_LostDraftGoesToInput()
    {
        var room = app.Room("사라진 줄 옮기기");
        await using var page = await OpenChangesAsync(room);
        const string file = "[data-change=\"f.txt\"]", card = "[...document.querySelectorAll('.btn')].some(b => b.textContent === '버리기')";
        await page.WaitForAsync($"document.querySelector('{file}')", "파일 줄");
        await ClickAsync(page, file);
        await page.WaitForAsync("document.querySelector('.dl.add .code')?.textContent === '+B'", "diff");
        await ClickAsync(page, ".dl.add .dc");
        await page.WaitForAsync("document.querySelector('.diff-form')", "코멘트 칸");
        await TypeAsync(page, ".diff-form textarea", "옮길 글");
        File.WriteAllText(Path.Combine(_ws, "f.txt"), "a\nZ\nc\n");
        await ClickAsync(page, ".diff-view .btn", "다시 받기");
        await page.WaitForAsync(card, "사라진 줄 카드");
        await ClickAsync(page, ".diff-view .btn", "입력창에 넣기");
        await page.WaitForAsync("document.querySelector('#text').value === 'f.txt\\n> +B\\n옮길 글'", "입력칸");
        Assert.False(await page.EvalAsync<bool>(card));
        await page.EvalAsync("performance.clearResourceTimings()");
        await ClickAsync(page, ".diff-view .btn", "다시 받기");
        await page.WaitForAsync("performance.getEntriesByType('resource').some(e => e.name.includes('ChangeDiffJson'))", "다시 받음");
        await page.EvalAsync("new Promise((r) => setTimeout(r, 300))");
        Assert.False(await page.EvalAsync<bool>(card));
        page.AssertNoErrors();
    }

    /// <summary>add 명령이 바뀌면 '복사함'이 풀린다 — 옛 명령을 최신으로 알고 붙여 넣지 않게.</summary>
    [ReactFact]
    public async Task Changes_CopiedLabelResetsWhenCommandChanges()
    {
        File.WriteAllText(Path.Combine(_ws, "g.txt"), "g\n");
        var room = app.Room("복사");
        var edits = app.Services.GetRequiredService<RoomEdits>();
        edits.Add(room.Id, Path.Combine(_ws, "f.txt"), "Edit", DateTimeOffset.Now);
        await using var page = await OpenChangesAsync(room);
        const string add = "[...document.querySelectorAll('.changes-list .btn')].find(b => b.title.includes(' add '))";
        await page.WaitForAsync(add, "명령 단추");
        await page.EvalAsync($"(() => {{ navigator.clipboard.writeText = async t => {{ window.copied = t; }}; {add}.click(); }})()");
        await page.WaitForAsync($"{add}.textContent === '복사함' && window.copied === {add}.title", "복사함");
        edits.Add(room.Id, Path.Combine(_ws, "g.txt"), "Write", DateTimeOffset.Now);
        await ClickAsync(page, ".changes-list .btn", "다시 받기");
        await page.WaitForAsync($"{add}.title.includes('g.txt')", "새 명령");
        Assert.Contains("명령 복사", await page.EvalAsync<string>($"{add}.textContent"));
        page.AssertNoErrors();
    }

    /// <summary>"입력창에 넣기"는 명령만이 아니라 다른 방 파일을 올리지 말라는 부탁까지 넣는다.</summary>
    [ReactFact]
    public async Task Changes_InsertPutsWholeRequest()
    {
        File.WriteAllText(Path.Combine(_ws, "other.txt"), "x\n");
        TestGit.Run(_ws, "add", "other.txt");
        var room = app.Room("부탁");
        app.Services.GetRequiredService<RoomEdits>().Add(room.Id, Path.Combine(_ws, "f.txt"), "Edit", DateTimeOffset.Now);
        await using var page = await OpenChangesAsync(room);
        await page.WaitForAsync("[...document.querySelectorAll('.changes-list .btn')].some(b => b.textContent === '입력창에 넣기')", "넣기 단추");
        await ClickAsync(page, ".changes-list .btn", "입력창에 넣기");
        await page.WaitForAsync("document.querySelector('#text').value !== ''", "입력칸 글");
        var text = await page.EvalAsync<string>("document.querySelector('#text').value");
        Assert.StartsWith("이 방에서 고친 파일만 올려 줘", text);
        Assert.Contains(" add -- \"f.txt\"", text);
        Assert.Contains("고치지 않은 파일 1개", text);
        page.AssertNoErrors();
    }

    /// <summary>저장소 설정에만 있는 필터는 끄고 읽는다 — 그 사실을 목록 위에 보인다.</summary>
    [ReactFact]
    public async Task Changes_SaysWhichFiltersAreOff()
    {
        TestGit.Run(_ws, "config", "filter.mine.clean", "cat");
        try
        {
            await using var page = await OpenChangesAsync(app.Room("필터"));
            await page.WaitForAsync("document.querySelector('.changes-list')?.textContent.includes('이 저장소의 필터(mine)를 끄고 봅니다.')", "필터 안내");
            page.AssertNoErrors();
        }
        finally { TestGit.Run(_ws, "config", "--unset", "filter.mine.clean"); }
    }

    /// <summary>diff를 연 넓은 곁칸이 나란히 있어도 대화 칸은 480px 아래로 줄지 않는다. 1120px부터는 겹쳐 떠서 대화 칸 너비가 그대로다.</summary>
    [ReactFact]
    public async Task WideDock_KeepsChatWidth()
    {
        var room = CommandRoom("긴 이름의 방 — 넓은 곁칸을 열어도 대화 칸이 눌리지 않는지 봅니다");
        var other = CommandRoom("다른 방");
        await using var page = await OpenChangesAsync(room);
        Hub.Send(room.Id, "approve please");
        Hub.Send(other.Id, "approve please"); // 머리글에 배지 둘
        await page.WaitForAsync("document.querySelectorAll('.wait-badge').length === 2", "배지 둘", ChatPage.TurnWait);
        await page.WaitForAsync("document.querySelector('[data-change=\"f.txt\"]')", "파일 줄");
        await ClickAsync(page, "[data-change=\"f.txt\"]");
        await page.WaitForAsync("document.querySelector('.dock-host.wide .dl.add')", "diff");
        var shots = Environment.GetEnvironmentVariable("HB_SHOTS");
        const string box = "(s => Math.round(document.querySelector(s).getBoundingClientRect().width))";
        const string ctrlB = "document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'b', code: 'KeyB', ctrlKey: true, bubbles: true }))";
        var bad = new List<string>();
        foreach (var hidden in new[] { false, true })
        {
            if (hidden) await page.EvalAsync(ctrlB);
            await page.WaitForAsync($"(getComputedStyle(document.querySelector('.sidebar')).display === 'none') === {(hidden ? "true" : "false")}", "방 목록");
            foreach (var width in new[] { 1920, 1500, 1440, 1361, 1360, 1280, 1121, 1120, 1000 })
            {
                await page.ResizeAsync(width, 800);
                await page.WaitForAsync($"innerWidth === {width}", "너비");
                if (width <= 1120)
                {
                    if (width < 1120) await ClickAsync(page, "[aria-label=\"곁칸 닫기\"]"); // 1120으로 좁아질 때는 저절로 닫힌다
                    await page.WaitForAsync("document.querySelector('.dock-host').hidden", $"{width}: 닫힘");
                    var closed = await page.EvalAsync<int>(box + "('.main')");
                    await ClickAsync(page, ".dock-btn");
                    await page.WaitForAsync("document.querySelector('.dock-host.wide .dl.add')?.offsetParent", $"{width}: 겹쳐 열림");
                    Assert.Equal(closed, await page.EvalAsync<int>(box + "('.main')"));
                }
                var main = await page.EvalAsync<int>(box + "('.main')");
                var dock = await page.EvalAsync<int>("Math.round(document.querySelector('.dock-rail').getBoundingClientRect().right - document.querySelector('.dock-host').getBoundingClientRect().left)");
                var rail = await page.EvalAsync<int>(box + "('.dock-rail')");
                var outside = await page.EvalAsync<string>("(() => { const m = document.querySelector('.main').getBoundingClientRect(); return [...document.querySelectorAll('.hdr > *, .acts .btn, .island-acts .btn')].filter(e => e.offsetParent)" +
                    ".filter(e => { const r = e.getBoundingClientRect(); return r.left < m.left || r.right > m.right + 1; }).map(e => e.textContent).join('|'); })()");
                var over = await page.EvalAsync<bool>("document.documentElement.scrollWidth > innerWidth || document.querySelector('.dock-rail').getBoundingClientRect().right > innerWidth + 1");
                if (main < 480 || dock < 380 || rail != 42 || outside != "" || over) bad.Add($"{(hidden ? "목록 접음 " : "")}{width}: 대화 {main} · 곁칸 {dock} (아이콘 줄 {rail}) · 밖 [{outside}] · 넘침 {over}");
                if (shots is not null) await page.ScreenshotAsync(Path.Combine(shots, $"wide-{width}{(hidden ? "-hidden" : "")}.png"));
            }
            await page.ResizeAsync(1440, 800);
            await page.WaitForAsync("innerWidth === 1440", "되돌림");
        }
        await page.EvalAsync(ctrlB); // 접힘은 브라우저가 기억해 다른 시험에도 이어진다
        Hub.Stop(room.Id);
        Hub.Stop(other.Id);
        Assert.True(bad.Count == 0, string.Join("\n", bad));
        page.AssertNoErrors();
    }

    /// <summary>너비마다 가로로 넘치지 않고 승인 단추 · 머리글 단추가 창 안에 있다. HB_SHOTS에 폴더를 주면 그림도 남긴다.</summary>
    [ReactFact]
    public async Task Layout_FitsEveryWidth()
    {
        var room = CommandRoom("긴 이름의 방 — 너비가 줄어도 머리글 단추가 밀려나지 않는지 봅니다");
        await using var page = await OpenChangesAsync(room);
        Hub.Send(room.Id, "approve please");
        await page.WaitForAsync("document.querySelector('.approve-card')", "카드", ChatPage.TurnWait);
        var shots = Environment.GetEnvironmentVariable("HB_SHOTS");
        foreach (var width in new[] { 1440, 1280, 1200, 1000, 760, 380 })
        {
            await page.ResizeAsync(width, 800);
            await page.WaitForAsync($"innerWidth === {width} && !document.querySelector('.dock-host').hidden === {(width > 1120 ? "true" : "false")}", $"{width} 배치");
            var outside = await page.EvalAsync<string>("[...document.querySelectorAll('.hdr > *, .acts .btn, .reason')].filter(e => e.offsetParent)" +
                ".filter(e => { const r = e.getBoundingClientRect(); return r.left < 0 || r.right > innerWidth || r.top < 0 || r.bottom > innerHeight; }).map(e => e.textContent).join('|')");
            Assert.True(outside == "", $"{width}: 창 밖 {outside}");
            Assert.True(await page.EvalAsync<bool>("document.documentElement.scrollWidth <= innerWidth"), $"{width}: 가로로 넘침");
            Assert.Equal(width <= 760, await page.EvalAsync<bool>("!!document.querySelector('.list-btn').offsetParent")); // 방 목록이 접힌 너비에서만
            if (shots is not null) await page.ScreenshotAsync(Path.Combine(shots, $"card-{width}.png"));
            if (width > 1120) continue;
            await ClickAsync(page, ".dock-btn"); // 좁으면 겹쳐 열린다
            await page.WaitForAsync("document.querySelector('[data-change]')", $"{width} 변경 칸");
            Assert.True(await page.EvalAsync<bool>("document.querySelector('.dock-host').getBoundingClientRect().left >= 0"), $"{width}: 변경 칸이 넘침");
            if (shots is not null) await page.ScreenshotAsync(Path.Combine(shots, $"changes-{width}.png"));
            await page.EvalAsync("dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }))");
            await page.WaitForAsync("document.querySelector('.dock-host').hidden", $"{width} Esc로 닫힘");
        }
        await ClickAsync(page, ".list-btn");
        await page.WaitForAsync("getComputedStyle(document.querySelector('.sidebar')).display !== 'none'", "방 목록 열림");
        await page.ResizeAsync(1000, 800); // 목록이 늘 보이는 너비로 넓히면 가림막은 없다
        await page.WaitForAsync("innerWidth === 1000 && getComputedStyle(document.querySelector('.shade.list')).display === 'none'", "넓히면 가림막 없음");
        await page.ResizeAsync(380, 800);
        await page.WaitForAsync("innerWidth === 380 && getComputedStyle(document.querySelector('.shade.list')).display === 'block'", "좁히면 다시 가림막");
        await ClickAsync(page, ".shade.list");
        await page.WaitForAsync("getComputedStyle(document.querySelector('.sidebar')).display === 'none'", "방 목록 닫힘");
        if (shots is not null)
        {
            await page.ResizeAsync(1440, 800);
            await page.EvalAsync("document.documentElement.dataset.theme = 'light'");
            await page.WaitForAsync("document.querySelector('[data-change=\"f.txt\"]')", "파일 줄");
            await ClickAsync(page, "[data-change=\"f.txt\"]");
            await page.WaitForAsync("document.querySelector('.dl.add')", "diff");
            await ClickAsync(page, ".dl.add .dc");
            await page.ScreenshotAsync(Path.Combine(shots, "light-diff.png"));
        }
        page.AssertNoErrors();
    }
}
