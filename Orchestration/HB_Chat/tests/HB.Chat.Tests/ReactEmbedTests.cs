using HB.Chat;
using static HB.Chat.Tests.ReactScreenTests;

namespace HB.Chat.Tests;

/// <summary>
/// 말풍선 속 위젯 · 도표 · 슬라이드(chat.embeds.js)의 경계를 실제 브라우저로: 20만 자 상한 · 높이 자르기 · 보낸 창 확인 · 도표의 링크 막기 · 좁은 창의 슬라이드.
/// </summary>
public sealed class ReactEmbedTests(ChatApp app, ChatBrowser browser) : IClassFixture<ChatApp>, IClassFixture<ChatBrowser>
{
    private const string Said = "document.querySelectorAll('.history .msg.conductor')";

    private Task<ChatPage> OpenAsync(Room room, int width = 1440) => browser.OpenAsync(app.NewUrl("/Room/" + room.Id), width, 800, ".history .msg");

    private static string Block(string kind, string text) => $"```{kind}\n{text}\n```";

    /// <summary>
    /// 좁은 창(미니 창 등)에서도 보통 슬라이드로 그려진다. 고치기 전 실측: 틀 406 · 306px에서 reveal이 스크롤 보기로 바뀌어(scrollActivationWidth 기본 435)
    /// sessionStorage SecurityError, loading-scroll-mode 클래스가 남고 화살표 · 쪽 번호 없는 세로 보기가 됐다(빈 틀은 아님) → scrollActivationWidth:null.
    /// 틀 안 예외는 다른 대상(OOPIF)이라 이 탭의 Errors에 잡히지 않아 틀 안 상태로 본다.
    /// </summary>
    [ReactTheory]
    [InlineData(1280)]
    [InlineData(480)]
    [InlineData(380)]
    public async Task Slides_RenderAtWindowWidth(int width)
    {
        var room = app.Room("슬라이드 " + width, ChatApp.User("q", 0),
            ChatApp.Conductor(Block("slides", "{\"title\":\"Deck\",\"slides\":[{\"title\":\"One\",\"body\":\"hello\"},{\"title\":\"Two\",\"body\":\"world\"}]}"), 1));
        await using var page = await OpenAsync(room, width);
        await page.WaitForAsync("document.querySelector('iframe.slides-frame')", "슬라이드 틀");
        await page.EvalAsync("document.querySelector('iframe.slides-frame').scrollIntoView()"); // loading=lazy
        var frameWidth = await page.EvalAsync<double>("document.querySelector('iframe.slides-frame').getBoundingClientRect().width");

        const string State = "JSON.stringify({ ready: !!document.querySelector('.reveal.ready'), html: document.documentElement.className, " +
                             "reveal: document.querySelector('.reveal')?.className, w: innerWidth, " +
                             "shown: document.querySelector('.reveal .slides section.present')?.textContent.trim() || null })";
        string? state = null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            state = (await page.EvalInFrameAsync(State))?.ToString();
            if (state?.Contains("\"ready\":true") == true) break;
            await Task.Delay(100);
        }
        var message = $"창 {width}px · 틀 {frameWidth}px: {state}\n오류: {string.Join(" | ", page.Errors)}\n틀: {page.LastFrameTree?[..Math.Min(1500, page.LastFrameTree.Length)]}";
        Assert.True(state?.Contains("\"ready\":true") == true && state.Contains("Deck"), message);
        // 보통 슬라이드 보기 — 스크롤 보기 · 로딩 클래스가 없고, 쪽 번호가 보인다
        Assert.DoesNotContain("reveal-scroll", state);
        Assert.DoesNotContain("loading-scroll-mode", state);
        Assert.Equal("visible", (string?)await page.EvalInFrameAsync("getComputedStyle(document.querySelector('.reveal-viewport')).visibility"));
        Assert.True((bool)(await page.EvalInFrameAsync("!!document.querySelector('.reveal .slide-number')?.offsetWidth"))!, message);
        page.AssertNoErrors();
    }

    /// <summary>도표: 그리기 틀은 페이지에 하나, 표시 틀은 스크립트 없이 SVG만, 문법 오류는 이유 한 줄 + 코드.</summary>
    [ReactFact]
    public async Task Mermaid_DrawsSvgInScriptlessFrame_ErrorStaysCode()
    {
        var room = app.Room("도표", ChatApp.User(Block("mermaid", "flowchart LR\n  U --> V"), 0),
            ChatApp.Conductor(Block("mermaid", "mindmap\n  root((중심))\n    가지 A\n    가지 B") + "\n\n" + Block("mermaid", "flowchart LR\n  A[시작] --> B[끝]"), 1),
            ChatApp.Conductor(Block("mermaid", "flowchart LR\n  A -->"), 2),
            // 도표 글의 init으로 securityLevel을 풀어도 strict 그대로 — 링크 · 클릭이 SVG에 남지 않는다
            ChatApp.Conductor(Block("mermaid", "%%{init: {\"securityLevel\": \"loose\"}}%%\nflowchart LR\n  A[누르기] --> B\n  click A \"javascript:alert(1)\"\n  click B call alert(2)"), 3));
        await using var page = await OpenAsync(room);
        await page.WaitForAsync("document.querySelectorAll('.history iframe.mermaid-frame').length === 3 && document.querySelector('.history .widget.mermaid .widget-note')", "도표 틀 셋 · 오류 한 줄");
        // 그리기 틀로 간 focus는 입력칸으로 돌아온다 (뚫린 틀이 입력을 가로채지 않게). 그리기 틀은 곧 치워지므로 먼저 본다
        Assert.True(await page.EvalAsync<bool>("(() => { const f = document.querySelector('iframe.mermaid-renderer'); document.getElementById('text').focus(); f?.focus(); return !!f; })()"), "그리기 틀이 벌써 치워짐");
        await page.WaitForAsync("document.activeElement?.id === 'text'", "focus 되찾음");
        var loose = await page.EvalAsync<string>($"{Said}[2].querySelector('iframe.mermaid-frame').srcdoc");
        Assert.Contains("누르기", loose);
        Assert.DoesNotContain("javascript:", loose);
        Assert.DoesNotContain("alert", loose);

        Assert.False(await page.EvalAsync<bool>("!!document.querySelector('.msg.user .widget, .msg.user iframe')"));
        await page.WaitForAsync("!document.querySelector('iframe.mermaid-renderer')", "그릴 것이 없으면 그리기 틀 치움");
        const string First = "document.querySelector('.history iframe.mermaid-frame')";
        Assert.Equal("", await page.EvalAsync<string>($"{First}.getAttribute('sandbox')"));
        var srcdoc = await page.EvalAsync<string>($"{First}.srcdoc");
        Assert.Contains("<svg", srcdoc);
        Assert.Contains("중심", srcdoc);
        Assert.DoesNotContain("<script", srcdoc);
        Assert.NotEqual("", await page.EvalAsync<string>($"{First}.style.aspectRatio")); // 틀 모양은 도표 비율

        Assert.Contains("Parse error", await page.EvalAsync<string>($"{Said}[1].querySelector('.widget-note').dataset.note"));
        Assert.True(await page.EvalAsync<bool>($"!!{Said}[1].querySelector('.widget.mermaid > pre > code.language-mermaid')"));
        Assert.False(await page.EvalAsync<bool>($"!!{Said}[1].querySelector('iframe, .widget-bar')"));
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task Widget_OversizeStaysCode()
    {
        var room = app.Room("위젯 상한", ChatApp.User("q", 0), ChatApp.Conductor("ok\n\n" + Block("widget", "<b>small</b>"), 1),
            ChatApp.Conductor(Block("widget", "<i>" + new string('a', 200_000) + "</i>"), 2),
            ChatApp.Conductor(Block("widget", new string('b', 199_999)), 3)); // 코드 글이 정확히 상한(200,000자 — 끝 줄바꿈 포함)이면 아직 틀
        await using var page = await OpenAsync(room);
        await page.WaitForAsync("document.querySelectorAll('.history .widget').length === 3", "위젯 셋");
        Assert.True(await page.EvalAsync<bool>($"!!{Said}[0].querySelector('.widget > iframe.widget-frame') && !!{Said}[0].querySelector('.widget .widget-run')"));
        Assert.False(await page.EvalAsync<bool>($"!!{Said}[1].querySelector('iframe')"));
        Assert.Contains("코드로만", await page.EvalAsync<string>($"{Said}[1].querySelector('.widget .widget-note').dataset.note"));
        Assert.True(await page.EvalAsync<bool>($"!!{Said}[1].querySelector('.widget pre > code.language-widget')"));
        Assert.Equal(200_000, await page.EvalAsync<int>($"{Said}[2].querySelector('.widget code.language-widget').textContent.length"));
        Assert.True(await page.EvalAsync<bool>($"!!{Said}[2].querySelector('.widget > iframe.widget-frame')"));
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task Widget_Run_HeightClampedToRange_OnlyFromOwnFrame()
    {
        // body 안쪽 여백 8px이 위아래로 붙는다: 300 → 316, 0 → 16(최소 40), 3000 → 3016(최대 1200)
        var room = app.Room("위젯 높이", ChatApp.User("q", 0), ChatApp.Conductor(Block("widget", "<div style=\"height:3000px\"></div>"), 1),
            ChatApp.Conductor(Block("widget", "<div style=\"height:0\"></div>"), 2), ChatApp.Conductor(Block("widget", "<div style=\"height:300px\"></div>"), 3));
        await using var page = await OpenAsync(room);
        const string Boxes = "document.querySelectorAll('.history .widget')";
        await page.WaitForAsync(Boxes + ".length === 3", "위젯 셋");
        string Frame(int i) => $"{Boxes}[{i}].querySelector('iframe.widget-frame')";

        async Task Run(int i, string height)
        {
            // 틀은 loading=lazy — 보이는 자리로 옮겨야 불러온다
            await page.EvalAsync($"(() => {{ const b = {Boxes}[{i}]; b.scrollIntoView(); b.querySelector('.widget-run').click(); b.scrollIntoView(); }})()");
            await page.WaitForAsync($"{Frame(i)}.style.height === '{height}'", $"위젯 {i} 높이 {height}");
        }

        await Run(0, "1200px");
        Assert.Equal("", await page.EvalAsync<string>($"{Frame(1)}.style.height")); // 다른 틀의 높이는 그대로
        await Run(1, "40px");
        await Run(2, "316px");
        // 틀이 아닌 창(이 페이지)이 보낸 높이 알림은 무시 — 메시지는 보낸 차례로 오므로, 뒤에 보낸 확인용 메시지가 오면 앞 것은 처리가 끝났다
        await page.EvalAsync("new Promise(r => { addEventListener('message', function done(e) { if (e.data && e.data.hbTestDone) { removeEventListener('message', done); r(); } }); " +
                             "postMessage({ hbWidgetHeight: 77 }, '*'); postMessage({ hbTestDone: true }, '*'); })");
        Assert.Equal(["1200px", "40px", "316px"],
            (await page.EvalAsync($"[...{Boxes}].map(b => b.querySelector('iframe').style.height)"))!.AsArray().Select(n => (string)n!).ToArray());
        page.AssertNoErrors();
    }
}
