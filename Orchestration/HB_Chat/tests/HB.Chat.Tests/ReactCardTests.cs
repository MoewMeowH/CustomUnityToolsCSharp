using System.Text.Json.Nodes;
using HB.Chat;
using Microsoft.Extensions.DependencyInjection;

namespace HB.Chat.Tests;

/// <summary>React 화면의 질문 · 외부 요청 · 새 방 열기 카드 (작업 폴더에 가짜 모드 목록이 있어야 해 앱을 따로 띄운다).</summary>
public sealed class ReactCardTests(ChatApp app, ChatBrowser browser) : IClassFixture<ChatApp>, IClassFixture<ChatBrowser>
{
    private RoomHub Hub => app.Services.GetRequiredService<RoomHub>();
    private Room CommandRoom(string title) => app.Store.Create("ws", PermissionLevel.Command, "opus", title);
    /// <summary>외부 요청 전에 묻는 방 + 가짜 모드 목록 (종류 · 둘째 검토자가 있는 review_main).</summary>
    private Room ModeRoom(string title)
    {
        ModeCardTests.WriteServer(Path.Combine(app.Dir, "srv"), ws: Path.Combine(app.Dir, "ws"));
        File.WriteAllText(Path.Combine(app.Dir, "srv", "modes.json"), ModeCardTests.KindsModes);
        return app.Store.Update(CommandRoom(title).Id, r => r with { AskRunMode = true });
    }

    private Task<ChatPage> OpenAsync(Room room) => ReactScreenTests.OpenRoomAsync(browser, app, room.Id);
    private static Task Click(ChatPage page, string selector, string? text = null) => ReactScreenTests.ClickAsync(page, selector, text);
    private static Task Type(ChatPage page, string selector, string text) => ReactScreenTests.TypeAsync(page, selector, text);

    /// <summary>React select는 값을 바꾸고 change를 알려야 받는다.</summary>
    private static Task Select(ChatPage page, string selector, string value) =>
        page.EvalAsync($"(() => {{ const e = document.querySelector({ReactScreenTests.Js(selector)}); e.value = {ReactScreenTests.Js(value)}; e.dispatchEvent(new Event('change', {{ bubbles: true }})); }})()");

    /// <summary>턴 끝 글 (가짜 claude는 허용된 입력을 'ALLOWED {…}'로 돌려준다).</summary>
    private static async Task<string> EndText(System.Threading.Channels.Channel<LiveEvent> events)
    {
        using var cancel = new CancellationTokenSource(ChatPage.TurnWait);
        LiveEvent ev;
        do ev = await events.Reader.ReadAsync(cancel.Token); while (ev.Kind != "end");
        return ev.Text ?? "";
    }

    private static async Task<JsonObject> AllowedInput(System.Threading.Channels.Channel<LiveEvent> events)
    {
        var text = await EndText(events);
        var at = text.IndexOf("ALLOWED ", StringComparison.Ordinal); // 앞에 "실행 오류 (…): "가 붙는다
        Assert.True(at >= 0, text);
        return JsonNode.Parse(text[(at + "ALLOWED ".Length)..])!.AsObject();
    }

    /// <summary>폴더 밖 파일 보여주기 카드의 안내는 앱이 쓴 글이다 — 지휘자 설명으로 보이지 않게.</summary>
    [ReactFact]
    public async Task FileShow_NoteIsAppsOwn()
    {
        var (outside, asks) = (Path.Combine(app.Dir, "out.txt"), Path.Combine(app.Dir, "asks-show.txt"));
        File.WriteAllText(outside, "x");
        File.WriteAllText(asks, FileTools.ShowTool + "\t" + new JsonObject { ["paths"] = new JsonArray(outside) }.ToJsonString() + "\n");
        var room = CommandRoom("파일 카드");
        await using var page = await OpenAsync(room);
        Hub.Send(room.Id, "asks " + asks);
        await page.WaitForAsync("document.querySelector('.approve-card .desc')", "파일 카드", ChatPage.TurnWait);
        Assert.StartsWith("작업 폴더 밖 파일을", await page.EvalAsync<string>("document.querySelector('.approve-card .desc').textContent"));
        await Click(page, ".acts .btn", "허용");
        await page.WaitForAsync(ReactScreenTests.Done("허용"), "끝난 줄");
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task Question_NeedsEveryAnswer_ThenSendsWhatIsShown()
    {
        var room = CommandRoom("질문");
        var events = Hub.Subscribe(room.Id);
        await using var page = await OpenAsync(room);
        Hub.Send(room.Id, "ask");
        await page.WaitForAsync("document.querySelectorAll('.question').length === 2", "질문 카드", ChatPage.TurnWait);
        Assert.StartsWith("질문: Which color?", await page.EvalAsync<string>("document.querySelector('[role=alert].sr-only').textContent"));
        Assert.True(await page.EvalAsync<bool>("document.querySelector('.hdr-sub').textContent === '답 기다림'"));

        await Click(page, ".question:nth-of-type(1) .opt");
        await Click(page, ".acts .btn", "답하기");
        await page.WaitForAsync("document.querySelector('.approve-card .error-line')?.textContent.includes('모든 질문')", "덜 답함");
        await page.EvalAsync("document.querySelectorAll('.question:nth-of-type(1) .opt input')[1].click()");
        await page.WaitForAsync("!document.querySelector('.approve-card .error-line')", "답을 바꾸면 오류가 사라짐");

        // 하나 고르기: 직접 쓰면 고른 것이 풀리고, 다시 고르면 쓴 글이 비워진다
        await Type(page, ".question:nth-of-type(1) .other", "Green");
        await page.WaitForAsync("!document.querySelector('.question:nth-of-type(1) :checked')", "고른 것 풀림");
        await page.EvalAsync("document.querySelectorAll('.question:nth-of-type(1) .opt input')[1].click()");
        await page.WaitForAsync("document.querySelector('.question:nth-of-type(1) .other').value === ''", "쓴 글 비움");
        // 여러 개: 고른 것과 쓴 글이 함께, 누른 차례가 아니라 보이는 차례로
        await page.EvalAsync("document.querySelectorAll('.question:nth-of-type(2) .opt input')[2].click()");
        await page.EvalAsync("document.querySelectorAll('.question:nth-of-type(2) .opt input')[0].click()");
        await Type(page, ".question:nth-of-type(2) .other", "Rice");
        await Click(page, ".acts .btn", "답하기");
        LiveEvent ev;
        using (var cancel = new CancellationTokenSource(ChatPage.TurnWait))
            do ev = await events.Reader.ReadAsync(cancel.Token); while (ev.Kind != "question-done");
        Assert.Equal(("Blue", "Fries, Soup, Rice"), (ev.Answers!["Which color?"], ev.Answers["Which sides?"]));
        await page.WaitForAsync(ReactScreenTests.Done("Fries, Soup, Rice"), "답 말풍선");
        Assert.DoesNotContain("오류", await EndText(events));
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task Question_Skip()
    {
        var room = CommandRoom("건너뜀");
        await using var page = await OpenAsync(room);
        Hub.Send(room.Id, "ask");
        await page.WaitForAsync("document.querySelector('.question')", "질문 카드", ChatPage.TurnWait);
        await Click(page, ".acts .btn", "답하지 않기");
        await page.WaitForAsync(ReactScreenTests.Done("질문 답하지 않음", denied: true), "건너뛴 줄");
        page.AssertNoErrors();
    }

    /// <summary>종류 · 둘째 검토자 · 에이전트 · 강도를 바꿔 허용하면 그대로 지휘자 입력에 들어간다. 꺼 둔 둘째 줄은 보이지 않는다.</summary>
    [ReactFact]
    public async Task Mode_PicksReachInput()
    {
        var room = ModeRoom("외부");
        var events = Hub.Subscribe(room.Id);
        await using var page = await OpenAsync(room);
        Hub.Send(room.Id, """mcpask run_mode {"mode":"review_main","input":"look","reason":"why","files":["a.cs"]}""");
        await page.WaitForAsync("document.querySelectorAll('.mode-row[data-agent]').length === 1", "한 줄", ChatPage.TurnWait);
        var card = await page.EvalAsync<string>("document.querySelector('.approve-card').textContent");
        foreach (var part in new[] { "외부 에이전트 요청 · review_main", "Claude 이유: why", "요청 글 4자", "보낼 파일: a.cs", "강도 설정값 (medium)" }) Assert.Contains(part, card);

        await Select(page, "select[aria-label=종류]", "perf");
        await page.WaitForAsync("document.querySelector('.mode-roles').textContent === 'PerfReviewer'", "종류에 맞춘 역할");
        await Click(page, ".mode-row input[type=checkbox]");
        await page.WaitForAsync("document.querySelectorAll('.mode-row[data-agent]').length === 2", "둘째 줄");
        await Select(page, "[data-agent=codex_cli_sol] select", "gpt_main_sol");
        await Select(page, "[data-agent=gemini_main_flash] select + select", "low");
        await Click(page, ".acts .btn", "허용");
        await page.WaitForAsync("document.querySelector('.done-line:not(.denied)')?.textContent.includes('codex_cli_sol→gpt_main_sol')", "허용 줄");
        await page.WaitForAsync("document.querySelector('.approve-cmd')?.textContent === 'echo hold'", "다음 카드", ChatPage.TurnWait);
        await Click(page, ".acts .btn", "허용");
        var input = await AllowedInput(events);
        Assert.Equal(("perf", true), ((string)input["kind"]!, (bool)input["second"]!));
        Assert.Contains("codex_cli_sol=gpt_main_sol", input["agents"]!.ToJsonString());
        Assert.Contains("gemini_main_flash=low", input["reasoning"]!.ToJsonString());
        page.AssertNoErrors();
    }

    /// <summary>고를 줄이 없는 외부 요청(목록에 없는 모드)도 그대로 허용할 수 있다.</summary>
    [ReactFact]
    public async Task Mode_UnknownMode_AllowsAsIs()
    {
        var room = ModeRoom("모르는 모드");
        var events = Hub.Subscribe(room.Id);
        await using var page = await OpenAsync(room);
        Hub.Send(room.Id, """mcpask run_mode {"mode":"nope","input":"look"}""");
        await page.WaitForAsync("document.querySelector('.approve-card .warn-line') && !document.querySelector('.mode-rows')", "까닭 줄", ChatPage.TurnWait);
        await Click(page, ".acts .btn", "허용");
        await page.WaitForAsync("document.querySelector('.approve-cmd')?.textContent === 'echo hold'", "다음 카드", ChatPage.TurnWait);
        await Click(page, ".acts .btn", "허용");
        Assert.Equal("nope", (string)(await AllowedInput(events))["mode"]!);
        page.AssertNoErrors();
    }

    /// <summary>종류를 받지 않는 모드에 지휘자가 종류를 넣었으면 빼고 허용한다 — 고칠 칸이 없으므로.</summary>
    [ReactFact]
    public async Task Mode_WithoutKinds_DropsGivenKind()
    {
        var room = ModeRoom("종류 없는 모드");
        File.WriteAllText(Path.Combine(app.Dir, "srv", "modes.json"), """
            { "Modes": { "second_main": { "Description": "둘째만", "Flow": "Concurrent",
              "Steps": [ { "Role": "Reviewer", "Agent": "codex_cli_sol" }, { "Role": "Reviewer", "Agent": "gemini_main_flash", "Second": true } ] } } }
            """);
        var events = Hub.Subscribe(room.Id);
        await using var page = await OpenAsync(room);
        Hub.Send(room.Id, """mcpask run_mode {"mode":"second_main","input":"look","kind":"perf"}""");
        await page.WaitForAsync("document.querySelector('.mode-row input[type=checkbox]') && !document.querySelector('select[aria-label=종류]')", "둘째만 고름", ChatPage.TurnWait);
        await Click(page, ".acts .btn", "허용");
        await page.WaitForAsync("document.querySelector('.approve-cmd')?.textContent === 'echo hold'", "다음 카드", ChatPage.TurnWait);
        await Click(page, ".acts .btn", "허용");
        Assert.Null((await AllowedInput(events))["kind"]);
        page.AssertNoErrors();
    }

    /// <summary>카드가 여럿이면 하나라도 화면 밖일 때 띠가 뜨고, 누르면 안 보이는 첫 카드로 간다. 답한 뒤 남은 카드를 다시 알리지 않는다.</summary>
    [ReactFact]
    public async Task WaitBar_SeveralCards_ShowsFirstHidden_AnnouncesOnlyNew()
    {
        var room = CommandRoom("카드 셋");
        await using var page = await OpenAsync(room);
        Hub.Send(room.Id, "approve please");
        await page.WaitForAsync("document.querySelector('.approve-card')", "첫 카드", ChatPage.TurnWait);
        _ = Hub.RequestApprovalAsync(room.Id, new ApprovalRequest("Bash", "echo two", null), default);
        _ = Hub.RequestApprovalAsync(room.Id, new ApprovalRequest("Bash", "echo three", null), default);
        await page.WaitForAsync("document.querySelectorAll('.approve-card').length === 3", "카드 셋");
        await page.EvalAsync("(() => { const s = document.createElement('div'); s.style.cssText = 'height:3000px;flex:none'; document.querySelector('.approve-card').after(s); })()");
        await page.WaitForAsync("document.querySelector('.feed').scrollTop > 1000", "맨 아래를 따라감");
        await page.EvalAsync("document.querySelector('.feed').scrollTop = 0");
        await page.WaitForAsync("document.querySelector('.wait-bar')?.textContent.includes('echo two') && document.querySelector('.wait-bar').textContent.includes('2개')", "첫 카드가 보여도 띠");
        await Click(page, ".wait-bar");
        await page.WaitForAsync("document.querySelector('.wait-bar')?.textContent.includes('git status')", "이제 첫 카드가 화면 밖");

        const string said = "document.querySelector('[role=alert].sr-only').textContent";
        Assert.Contains("echo three", await page.EvalAsync<string>(said));
        await page.EvalAsync("(() => { document.querySelector('[role=alert].sr-only span').mark = 1; [...document.querySelectorAll('.approve-card:last-child .btn')].find(b => b.textContent === '거절').click(); })()");
        await page.WaitForAsync("document.querySelectorAll('.approve-card').length === 2", "마지막 카드 답함");
        Assert.True(await page.EvalAsync<bool>($"document.querySelector('[role=alert].sr-only span').mark === 1 && {said}.includes('echo three')"));
        Hub.Stop(room.Id);
        page.AssertNoErrors();
    }

    /// <summary>쓰던 거절 이유 · 고른 답은 다른 방에 다녀와도 남는다.</summary>
    [ReactFact]
    public async Task Drafts_SurviveRoomSwitch()
    {
        var command = CommandRoom("명령 카드");
        var ask = CommandRoom("질문 카드");
        await using var page = await OpenAsync(command);
        Hub.Send(command.Id, "approve please");
        Hub.Send(ask.Id, "ask");
        await page.WaitForAsync("document.querySelector('.reason')", "명령 카드", ChatPage.TurnWait);
        await Type(page, ".reason", "쓰던 이유");
        await Click(page, $"[data-room=\"{ask.Id}\"]");
        await page.WaitForAsync("document.querySelectorAll('.question').length === 2", "질문 카드", ChatPage.TurnWait);
        await Click(page, ".question:nth-of-type(1) .opt");
        await Type(page, ".question:nth-of-type(2) .other", "Rice");
        await Click(page, $"[data-room=\"{command.Id}\"]");
        await page.WaitForAsync("document.querySelector('.reason')?.value === '쓰던 이유'", "거절 이유");
        await Click(page, $"[data-room=\"{ask.Id}\"]");
        await page.WaitForAsync("document.querySelector('.question:nth-of-type(1) :checked') && document.querySelector('.question:nth-of-type(2) .other').value === 'Rice'", "고른 답");
        Hub.Stop(command.Id);
        Hub.Stop(ask.Id);
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task RoomOpen_WarnsAndSendsEdits()
    {
        var room = app.Room("새 방", ChatApp.User("q", 0), ChatApp.Conductor("a", 1));
        var events = Hub.Subscribe(room.Id);
        await using var page = await OpenAsync(room);
        Hub.Send(room.Id, "roomopen please");
        await page.WaitForAsync("document.querySelector('.room-fields')", "새 방 카드", ChatPage.TurnWait);
        const string values = "[...document.querySelectorAll('.room-fields .field')].map(e => e.value).join('|')";
        Assert.Equal("ws|read|opus||handoff|carry on", await page.EvalAsync<string>(values)); // 지휘자는 app을 냈지만 읽기 방이라 낮춤
        Assert.Contains("낮춰", await page.EvalAsync<string>("document.querySelector('.warn-line').textContent"));
        Assert.Contains("8자 · 1줄", await page.EvalAsync<string>("document.querySelector('.approve-card').textContent"));
        Assert.False(await page.EvalAsync<bool>("!!document.querySelector('.room-fields .warn-line')"));

        await Select(page, ".room-field:nth-of-type(2) select", "app");
        await page.WaitForAsync("document.querySelector('.room-fields .warn-line')?.textContent.includes('높은 단계')", "단계 경고");
        await Select(page, ".room-field:nth-of-type(1) select", "ToolWithCS");
        await page.WaitForAsync("document.querySelector('.room-fields .warn-line')?.textContent.includes('다른 작업 폴더')", "폴더 경고");
        await Type(page, ".room-fields input.field", "바꾼 제목");
        // 하위 방은 이 방보다 높은 단계로 열 수 없다 — 단계를 내려야 허용이 켜진다
        const string allowOff = "[...document.querySelectorAll('.acts .btn')].find(b => b.textContent === '허용').disabled";
        await Click(page, ".room-fields input[type=checkbox]");
        await page.WaitForAsync(allowOff, "높은 단계 하위 방은 허용 꺼짐");
        await Select(page, ".room-field:nth-of-type(2) select", "read");
        await page.WaitForAsync("!" + allowOff, "단계를 내리면 허용 켜짐");
        await page.EvalAsync("document.querySelectorAll('.room-fields input[type=checkbox]')[1].click()");
        await page.WaitForAsync("document.querySelector('.room-fields').textContent.includes('커밋하지 않은 변경은 따라가지 않아요')", "워크트리 안내");
        await Select(page, ".room-field:nth-of-type(4) select", "high");
        await Click(page, ".acts .btn", "허용");
        var input = await AllowedInput(events);
        Assert.Equal(("ToolWithCS", "read", "바꾼 제목", "carry on"), ((string)input["workspace"]!, (string)input["level"]!, (string)input["title"]!, (string)input["prompt"]!));
        Assert.Equal((true, true, "high"), ((bool)input["sub"]!, (bool)input["worktree"]!, (string)input["effort"]!));
        page.AssertNoErrors();
    }

    /// <summary>카드가 화면 밖이면 아래 띠로 알리고, 다른 방의 카드는 머리글 배지로 알린다.</summary>
    [ReactFact]
    public async Task WaitBar_WhenCardIsOutOfView_AndOtherRoomBadge()
    {
        var room = CommandRoom("띠");
        var other = CommandRoom("다른 방");
        await using var page = await OpenAsync(room);
        Hub.Send(room.Id, "approve please");
        await page.WaitForAsync("document.querySelector('.approve-card')", "카드", ChatPage.TurnWait);
        Assert.False(await page.EvalAsync<bool>("!!document.querySelector('.wait-bar')"));
        await page.EvalAsync("(() => { const f = document.querySelector('.feed'), s = document.createElement('div'); s.style.height = '3000px'; f.append(s); f.scrollTop = 3000; })()");
        await page.WaitForAsync("document.querySelector('.wait-bar')?.textContent.includes('git status')", "띠");
        await Click(page, ".wait-bar");
        await page.WaitForAsync("!document.querySelector('.wait-bar')", "카드가 보이면 띠가 사라짐");

        Hub.Send(other.Id, "approve please");
        await page.WaitForAsync("document.querySelector('.wait-badge.other')?.textContent === '다른 방 1'", "다른 방 배지", ChatPage.TurnWait);
        await Click(page, ".wait-badge.other");
        await page.WaitForAsync("document.querySelector('.hdr-title').textContent === '다른 방' && document.querySelector('.approve-card')", "그 방으로");
        Hub.Stop(room.Id);
        Hub.Stop(other.Id);
        page.AssertNoErrors();
    }

    /// <summary>모든 카드가 좁은 창에서도 넘치지 않는다. HB_SHOTS를 주면 그림을 남긴다.</summary>
    [ReactTheory]
    [InlineData("ask", ".question")]
    [InlineData("roomopen", ".room-fields")]
    [InlineData("""mcpask run_mode {"mode":"review_main","input":"look","second":true,"reason":"고친 카드 코드에서 놓친 결함을 찾으려고"}""", ".mode-row[data-agent]")]
    public async Task Cards_FitNarrow(string prompt, string ready)
    {
        var room = ModeRoom("좁은 창");
        await using var page = await OpenAsync(room);
        Hub.Send(room.Id, prompt);
        await page.WaitForAsync($"document.querySelector('{ready}')", "카드", ChatPage.TurnWait);
        foreach (var width in new[] { 1440, 380 })
        {
            await page.ResizeAsync(width, 900);
            await page.WaitForAsync($"innerWidth === {width}", "너비");
            var outside = await page.EvalAsync<string>("(() => { const c = document.querySelector('.approve-card').getBoundingClientRect(); return [...document.querySelectorAll('.approve-card *')]" +
                ".filter(e => { const r = e.getBoundingClientRect(); return r.width && (r.left < c.left || r.right > c.right + 1); }).map(e => e.outerHTML.slice(0, 80)).join('|'); })()");
            Assert.True(outside == "", $"{width}: 카드 밖 {outside}");
            if (Environment.GetEnvironmentVariable("HB_SHOTS") is { } shots) await page.ScreenshotAsync(Path.Combine(shots, $"{prompt.Split(' ')[0]}-{width}.png"));
        }
        Hub.Stop(room.Id);
        page.AssertNoErrors();
    }
}
