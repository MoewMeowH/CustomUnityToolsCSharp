using HB.Chat;
using Microsoft.Extensions.DependencyInjection;
using static HB.Chat.Tests.ReactScreenTests;

namespace HB.Chat.Tests;

/// <summary>데스크톱 미니 창이 여는 화면 (?view=mini). 크기는 창 안쪽 — 기본 380×560과 최소 300×320에서 틀을 뺀 값.</summary>
public sealed class ReactMiniTests(ChatApp app, ChatBrowser browser) : IClassFixture<ChatApp>, IClassFixture<ChatBrowser>
{
    private RoomHub Hub => app.Services.GetRequiredService<RoomHub>();

    private Room CommandRoom(string title, params string[] lines)
    {
        var room = app.Room(title, lines);
        app.Store.Update(room.Id, r => r with { Level = PermissionLevel.Command });
        return room;
    }

    private Task<ChatPage> OpenAsync(Room room, int width = 364, int height = 491) =>
        browser.OpenAsync(app.NewUrl($"/Room/{room.Id}?view=mini"), width, height, ".hdr-title");

    /// <summary>요소가 대화 칸 · 창 안에 온전히 보인다.</summary>
    private static string Inside(string selector) => $"(() => {{ const r = document.querySelector('{selector}')?.getBoundingClientRect(), f = document.querySelector('.feed').getBoundingClientRect(); " +
        "return !!r && r.height > 0 && r.top >= f.top - 1 && r.bottom <= f.bottom + 1 && r.left >= 0 && r.right <= innerWidth; })()";

    [ReactTheory]
    [InlineData(364, 491)]
    [InlineData(284, 251)]
    public async Task Card_AndInputFit(int width, int height)
    {
        var room = CommandRoom("미니 창에서 보는 이름이 꽤 긴 방");
        await using var page = await OpenAsync(room, width, height);
        Hub.Send(room.Id, "approve please");
        await page.WaitForAsync("document.querySelector('.approve-card')", "카드", ChatPage.TurnWait);
        await page.WaitForAsync(Inside(".approve-card .btn.primary") + " && " + Inside(".approve-card .btn.danger"), "허용 · 거절이 스크롤 없이 보임");
        await page.WaitForAsync(Inside(".approve-cmd"), "명령도 함께 보임");
        await TypeAsync(page, "#text", string.Join("\n", Enumerable.Range(1, 12).Select(i => $"{i}번째 줄")));
        await page.WaitForAsync("document.querySelectorAll('.island-acts .btn').length === 3", "중지 · 끼어들기 · 보내기");
        var outside = await page.EvalAsync<string>("[...document.querySelectorAll('.hdr *, .island *, .approve-card *')].filter(e => { const r = e.getBoundingClientRect(); " +
            "return r.width && (r.left < 0 || r.right > innerWidth + 1 || (e.closest('.island') && r.bottom > innerHeight)); }).map(e => e.outerHTML.slice(0, 60)).join('|')");
        Assert.Equal("", outside);
        Assert.True(await page.EvalAsync<double>("document.querySelector('.feed').clientHeight") >= height * 0.4, "긴 글을 써도 대화 자리가 남는다");
        Assert.Equal("중지|끼어들기|보내기", await page.EvalAsync<string>("[...document.querySelectorAll('.island-acts .btn')].map(b => b.ariaLabel).join('|')"));
        if (Environment.GetEnvironmentVariable("HB_SHOTS") is { } shots)
        {
            await page.ScreenshotAsync(Path.Combine(shots, $"mini-{width}-long.png"));
            await TypeAsync(page, "#text", "");
            await page.ScreenshotAsync(Path.Combine(shots, $"mini-{width}.png"));
        }
        await ClickAsync(page, ".approve-card .btn.primary");
        await page.WaitForAsync("!document.querySelector('.approve-card')", "허용하면 카드가 닫힘", ChatPage.TurnWait);
        Hub.Stop(room.Id);
        page.AssertNoErrors();
    }

    /// <summary>입력칸 위에 뜨는 것(기다리는 말 · 명령 목록 · 외부 요청 고르기)이 입력칸을 창 밖으로 밀지 않고, + 메뉴가 잘리지 않는다.</summary>
    [ReactTheory]
    [InlineData(364, 491)]
    [InlineData(284, 251)]
    public async Task PopUps_StayInWindow(int width, int height)
    {
        const string inWindow = "(s => { const r = document.querySelector(s).getBoundingClientRect(); return r.height > 0 && r.top >= 0 && r.left >= 0 && r.right <= innerWidth && r.bottom <= innerHeight ? '' : `${s} ${JSON.stringify(r)}`; })";
        var room = CommandRoom("뜨는 것");
        for (var i = 0; i < 8; i++) app.Services.GetRequiredService<Snippets>().Save(null, $"상용구 {i}", "시험 글"); // '/' 명령과 같은 목록
        await using var page = await OpenAsync(room, width, height);
        try
        {
            Hub.Send(room.Id, "approve please");
            await page.WaitForAsync("document.querySelector('.approve-card')", "카드", ChatPage.TurnWait);
            for (var i = 1; i <= 8; i++) Hub.Send(room.Id, $"{i}번째로 기다리는 꽤 긴 말이에요. 한 줄을 다 차지해요");
            await page.WaitForAsync("document.querySelectorAll('.queued').length === 8", "기다리는 말");
            Assert.Equal("", await page.EvalAsync<string>(inWindow + "('#text')"));

            await TypeAsync(page, "#text", ";");
            await page.WaitForAsync("document.querySelectorAll('.cmd-item').length === 8", "목록");
            foreach (var part in new[] { "#text", ".cmd-list", ".queue", ".island-acts" })
                Assert.Equal("", await page.EvalAsync<string>($"{inWindow}('{part}')"));
            // 화살표로 고른 항목은 늘 목록 안에 보인다 (끝까지 내려갔다가 한 번 더 누르면 맨 위로)
            for (var i = 1; i <= 8; i++)
            {
                await page.EvalAsync("document.querySelector('#text').dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true, cancelable: true }))");
                await page.WaitForAsync($"document.querySelector('.cmd-item[aria-selected=true]').id === 'cmd-{i % 8}'", "↓");
                await page.WaitForAsync("(() => { const r = document.querySelector('.cmd-item[aria-selected=true]').getBoundingClientRect(), l = document.querySelector('.cmd-list').getBoundingClientRect(); return r.top >= l.top && r.bottom <= l.bottom; })()", $"{i}번째 ↓ 뒤 고른 항목이 보임");
            }
            await TypeAsync(page, "#text", "");

            await ClickAsync(page, ".island .menu > button");
            await page.WaitForAsync("document.querySelector('.menu-items.up')", "+ 메뉴");
            Assert.Equal("", await page.EvalAsync<string>(inWindow + "('.menu-items.up')"));
            await ClickAsync(page, ".menu-items.up button", "외부 에이전트 요청");
            await page.WaitForAsync("document.querySelector('.mode-pick')", "외부 요청 고르기");
            foreach (var part in new[] { "#text", ".mode-pick" })
                Assert.Equal("", await page.EvalAsync<string>($"{inWindow}('{part}')"));
            page.AssertNoErrors();
        }
        finally { Hub.Stop(room.Id); } // 남으면 다른 시험의 '다른 방' 배지에 센다
    }

    /// <summary>방을 옮겨도 view=mini가 남는다 — 빠지면 데스크톱이 화면을 다시 연다. 목록 · 곁칸은 만들지 않는다.</summary>
    [ReactFact]
    public async Task MovesBetweenRooms_KeepsMini_AndBuildsNoPanels()
    {
        var room = CommandRoom("첫 방", ChatApp.Conductor("`f.txt`를 보세요", 0));
        var other = CommandRoom("다른 방");
        var opened = app.Room("열린 방");
        Hub.NoteRoomOpened(room.Id, opened.Id, "열린 방");
        await using var page = await OpenAsync(room);
        await page.EvalAsync("window.same = true");
        Assert.Equal("", await page.EvalAsync<string>("[...document.querySelectorAll('.sidebar, .dock-wrap, .dock-rail, .dock-btn, .list-btn, .hdr-facts, .switch-chip, .hint')].map(e => e.className).join('|')"));

        await page.WaitForAsync("document.querySelector('[data-open]')", "열기 줄");
        await ClickAsync(page, "[data-open]");
        await page.WaitForAsync($"document.querySelector('.hdr-title').textContent === '열린 방' && location.href.endsWith('/{opened.Id}?view=mini')", "열기로 옮김");
        Hub.Send(other.Id, "approve please");
        await page.WaitForAsync("document.querySelector('.wait-badge.other')", "다른 방 배지", ChatPage.TurnWait);
        await ClickAsync(page, ".wait-badge.other");
        await page.WaitForAsync($"document.querySelector('.approve-card') && location.href.endsWith('/{other.Id}?view=mini')", "배지로 옮김");
        await page.EvalAsync("history.back()");
        await page.WaitForAsync("document.querySelector('.hdr-title').textContent === '열린 방'", "뒤로");
        Assert.True(await page.EvalAsync<bool>("window.same === true && location.search === '?view=mini'"));
        Hub.Stop(other.Id);
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task FileInChat_SaysToUseMainWindow()
    {
        File.WriteAllText(Path.Combine(app.Dir, "ws", "f.txt"), "x");
        await using var page = await OpenAsync(app.Room("파일", ChatApp.Conductor("`f.txt`를 보세요", 0)));
        await page.WaitForAsync("document.querySelector('.file-ref')", "파일 표시");
        await ClickAsync(page, ".file-ref");
        await page.WaitForAsync("document.querySelector('.mini-file')?.textContent.includes('f.txt')", "안내");
        page.AssertNoErrors();
    }
}
