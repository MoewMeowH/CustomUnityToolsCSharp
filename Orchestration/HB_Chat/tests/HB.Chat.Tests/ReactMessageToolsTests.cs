using System.Net;
using System.Text.Json.Nodes;
using HB.Chat;
using static HB.Chat.Tests.ReactScreenTests;

namespace HB.Chat.Tests;

/// <summary>말풍선의 원문 복사 · cmd 코드 블록 실행 · 파일 경로 누르기 (실제 브라우저).</summary>
public sealed class ReactMessageToolsTests(ChatApp app, ChatBrowser browser) : IClassFixture<ChatApp>, IClassFixture<ChatBrowser>
{
    private string Ws => Path.Combine(app.Dir, "ws");
    private Task<ChatPage> OpenAsync(Room room, int width = 1440) => browser.OpenAsync(new Uri(app.BaseAddress, "/v2/room/" + room.Id), width, 900, ".history .msg");
    private static string Block(string kind, string text) => $"```{kind}\n{text}\n```";
    private static async Task ShotAsync(ChatPage page, string name)
    {
        if (Environment.GetEnvironmentVariable("HB_SHOTS") is { } shots) await page.ScreenshotAsync(Path.Combine(shots, name));
    }

    [ReactFact]
    public async Task Copy_GivesSourceMarkdown_ForEveryKindOfBubble()
    {
        var at = DateTimeOffset.Parse("2026-10-27T00:00:00Z");
        var room = app.Room("복사", ChatApp.User("내 **말**", 0), ChatApp.Conductor("# 제목\n\n- **굵게** `a.cs`\n\n[[icon:완료]]", 1),
            ChatLines.Ask("어느 쪽?", 2), ChatLines.Result("t2", "ok", 3, ChatLines.Answers("어느 쪽?", "파랑")),
            ChatLines.Agent("fg", "Explore", "find", 4), ChatLines.Result("fg", "[Subagent hand-back] x. The report follows:\n  **찾음**\nagentId: a1\n<usage>u</usage>", 5), ChatApp.Conductor("끝", 6));
        await using var page = await OpenAsync(room);
        await page.EvalAsync("window.copied = []; navigator.clipboard.writeText = t => { window.copied.push(t); return Promise.resolve(); }");
        async Task<string> CopyAsync(string bubble)
        {
            await page.EvalAsync($"document.querySelector({Js(bubble + " .copy-raw")}).click()");
            await page.WaitForAsync($"document.querySelector({Js(bubble + " .copy-raw")}).textContent === '복사됨'", "복사됨");
            return await page.EvalAsync<string>("window.copied.at(-1)");
        }
        Assert.Equal("내 **말**", await CopyAsync(".msg.user"));
        Assert.Equal("# 제목\n\n- **굵게** `a.cs`", await CopyAsync(".msg.conductor"));
        Assert.Equal("어느 쪽?\n파랑", await CopyAsync(".msg.answer"));
        Assert.Equal("**찾음**", await CopyAsync(".msg.subagent"));
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task Run_OnlyOneLineCmd_InConductorBubbles()
    {
        var cmd = Block("cmd", "echo no");
        var room = app.Room("실행 자리", ChatApp.User(cmd, 0), ChatLines.Agent("fg", "Explore", "find", 1),
            ChatLines.Result("fg", $"[Subagent hand-back] x. The report follows:\n{cmd}\nagentId: a1\n<usage>u</usage>", 2),
            ChatApp.Conductor($"{Block("cmd", "echo yes")}\n\n{Block("cmd", "echo a\necho b")}\n\n{Block("bash", "echo c")}\n\n{Block("", "echo d")}\n\n> 남의 글\n>\n> ```cmd\n> echo quoted\n> ```", 3));
        await using var page = await OpenAsync(room);
        await page.WaitForAsync("document.querySelector('.run-cmd')", "단추");
        Assert.Equal(["echo yes"], (await page.EvalAsync("[...document.querySelectorAll('.run-cmd')].map(b => b.parentElement.querySelector('code').textContent.trim())"))!.AsArray().Select(n => (string)n!));
        Assert.Equal(5, await page.EvalAsync<int>("document.querySelectorAll('.msg pre code.language-cmd').length")); // 다른 자리에도 cmd 블록은 있다
        Assert.DoesNotContain("실행", await page.EvalAsync<string>("document.querySelector('.msg.conductor .body').innerText")); // 답장 인용에 섞이지 않는다

        app.Store.Update(room.Id, r => r with { DeletedAt = DateTimeOffset.Now });
        await using var trashed = await OpenAsync(room);
        await trashed.WaitForAsync("document.querySelector('.msg.conductor pre .copy') && document.querySelector('.banner')", "휴지통 방");
        Assert.Equal(0, await trashed.EvalAsync<int>("document.querySelectorAll('.run-cmd').length"));
    }

    [ReactFact]
    public async Task Run_OnceForTwoClicks_LockedWhileRunning_ResultGoesToConductor()
    {
        var room = app.Room("실행", ChatApp.User("q", 0), ChatApp.Conductor($"{Block("cmd", "echo run-fast>> ran.txt")}\n\n{Block("cmd", "ping -n 4 127.0.0.1 >nul & echo run-slow")}", 1));
        app.Store.Update(room.Id, r => r with { Level = PermissionLevel.Command });
        await using var page = await OpenAsync(room);
        await page.WaitForAsync("document.querySelectorAll('.run-cmd').length === 2", "단추 둘");
        // 가짜 claude는 이 말을 기록에 쓰지 않아 턴이 끝나면 화면에서 사라진다 — 나타난 말을 모아 둔다
        await page.EvalAsync("window.said = new Set(); new MutationObserver(() => document.querySelectorAll('.msg.user .body').forEach(b => said.add(b.textContent))).observe(document.querySelector('.feed'), { childList: true, subtree: true, characterData: true }); 0");
        const string Free = "[...document.querySelectorAll('.run-cmd')].every(b => !b.disabled)", Locked = "[...document.querySelectorAll('.run-cmd')].every(b => b.disabled)";
        await page.EvalAsync("(() => { const b = document.querySelectorAll('.run-cmd')[0]; b.click(); b.click(); })()");
        await page.WaitForAsync("[...said].some(t => t.includes('! echo run-fast'))", "지휘자에게 간 말", ChatPage.TurnWait);
        await page.WaitForAsync(Free, "풀림", ChatPage.TurnWait);
        Assert.Single(await File.ReadAllLinesAsync(Path.Combine(Ws, "ran.txt")));

        await page.EvalAsync("document.querySelectorAll('.run-cmd')[1].click()");
        await page.WaitForAsync("document.querySelector('.shell-run .btn')", "도는 칸", ChatPage.TurnWait);
        await Task.Delay(1500); // 보낸 뒤 잠그는 시간이 지나도 도는 동안은 둘 다 잠겨 있다
        Assert.True(await page.EvalAsync<bool>(Locked));
        await page.WaitForAsync("[...said].some(t => t.includes('run-slow'))", "느린 결과", ChatPage.TurnWait);
        await page.WaitForAsync(Free, "끝나면 풀림", ChatPage.TurnWait);
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task Run_LongCommandFullyShown_RefusalInBubble()
    {
        var room = app.Room("긴 명령", ChatApp.Conductor($"{Block("cmd", "echo " + new string('x', 600) + " && echo END")}\n\n{Block("cmd", "echo a\u200Bb")}", 0));
        foreach (var width in new[] { 1440, 420 })
        {
            await using var page = await OpenAsync(room, width);
            await page.WaitForAsync("document.querySelectorAll('.run-cmd').length === 2 && document.querySelectorAll('pre.cmd .copy').length === 2", "단추");
            Assert.True(await page.EvalAsync<bool>("(() => { const p = document.querySelector('pre.cmd'); return p.scrollWidth <= p.clientWidth && p.clientHeight > 40; })()"));
            Assert.True(await page.EvalAsync<bool>("(() => { const p = document.querySelector('pre.cmd'), a = p.querySelector('.run-cmd').getBoundingClientRect(), b = p.querySelector('.copy').getBoundingClientRect(); return a.right <= b.left && a.left > p.getBoundingClientRect().left; })()"));
            await ShotAsync(page, $"run-{width}.png");
            if (width != 1440) continue;
            await page.EvalAsync("document.querySelectorAll('.run-cmd')[1].click()");
            await page.WaitForAsync("document.querySelector('.msg.conductor [role=alert]')?.textContent.includes('U+200B')", "거절 글");
            Assert.Equal(0, await page.EvalAsync<int>("document.querySelectorAll('.shell-run').length"));
        }
    }

    [ReactFact]
    public async Task Files_LinkOnlyExisting_OpenAsTextAtLine()
    {
        Directory.CreateDirectory(Path.Combine(Ws, "code"));
        File.WriteAllText(Path.Combine(Ws, "code", "긴.cs"), string.Concat(Enumerable.Range(1, 400).Select(i => i % 2 == 0 ? $"// 줄 {i} 가나다\r\n" : $"line {i};\r\n")));
        File.WriteAllText(Path.Combine(Ws, "code", "run.bat"), "echo ran> \"%~dp0ran.txt\"\r\n");
        File.WriteAllText(Path.Combine(Ws, "code", "page.html"), "<img src=x onerror=\"window.bad = 1\"><script>window.bad = 1</script>");
        File.WriteAllText(Path.Combine(Ws, "code", "글.md"), "# 그린 글\n\n<script>window.bad = 1</script>\n\n[다음](다음.md)\n");
        File.WriteAllText(Path.Combine(Ws, "code", "다음.md"), "# 다음 글\n");
        File.WriteAllBytes(Path.Combine(Ws, "code", "a.exe"), [0x4D, 0x5A, 0, 0]);
        File.WriteAllText(Path.Combine(Ws, "code", ".env"), "KEY=secret");
        var room = app.Room("파일", ChatApp.User("`code/run.bat` 봐", 0), ChatApp.Conductor(
            "`code/긴.cs:300` · `code/긴.cs:9999` · `code/none.cs` · `code/.env` · `../data` · `code/page.html` · `code/글.md` · `code/a.exe` · [링크](code/긴.cs:12) · `" +
            Path.Combine(Ws, "code", "run.bat") + "`\n\n```\ncode/run.bat\n```", 1));
        await using var page = await OpenAsync(room);
        await page.WaitForAsync("document.querySelectorAll('.msg.conductor .file-ref').length === 7 && document.querySelector('.msg.user .file-ref')", "링크");
        Assert.Equal(["code/긴.cs", "code/긴.cs", "code/page.html", "code/글.md", "code/a.exe", "code/긴.cs", "code/run.bat"],
            (await page.EvalAsync("[...document.querySelectorAll('.msg.conductor .file-ref')].map(e => e.dataset.file)"))!.AsArray().Select(n => (string)n!));
        Task Open(string text) => ClickAsync(page, ".msg.conductor .file-ref", text);

        await Open("code/긴.cs:300");
        await page.WaitForAsync("document.querySelector('.file-mark')", "줄 표시");
        await page.WaitForAsync("(() => { const m = document.querySelector('.file-mark').getBoundingClientRect(), s = document.querySelector('.file-text').closest('.scroll').getBoundingClientRect(); return m.top > s.top && m.bottom < s.bottom; })()", "그 줄로");
        // 표시가 정말 300번째 줄 글 위에 있고, 줄 번호 칸과 높이가 같다 (한글이 섞여도)
        Assert.True(await page.EvalAsync<bool>("(() => { const p = document.querySelector('.file-code pre'), t = p.firstChild, i = t.data.indexOf('// 줄 300 '), r = document.createRange(); r.setStart(t, i); r.setEnd(t, i + 5); const a = r.getBoundingClientRect(), m = document.querySelector('.file-mark').getBoundingClientRect(); return a.top + a.height / 2 > m.top && a.top + a.height / 2 < m.bottom && Math.abs(p.offsetHeight - document.querySelector('.file-lines').offsetHeight) <= 18; })()"));
        await ShotAsync(page, "file-line.png");
        await Open("링크");
        await page.WaitForAsync("document.querySelector('.file-mark')?.style.getPropertyValue('--line') === '11'", "Markdown 링크의 줄");
        await Open("code/긴.cs:9999");
        await page.WaitForAsync("document.querySelector('#panel-docs').textContent.includes('9999줄이 없습니다')", "없는 줄");

        await Open("code/page.html");
        await page.WaitForAsync("document.querySelector('.file-code pre')?.textContent.startsWith('<img')", "HTML도 글로");
        await Open("code/글.md");
        await page.WaitForAsync("document.querySelector('#panel-docs .md h1')?.textContent === '그린 글'", "그린 md");
        await ClickAsync(page, "#panel-docs .md a", "다음");
        await page.WaitForAsync("document.querySelector('#panel-docs .md h1')?.textContent === '다음 글'", "md 안 링크");
        await Open("code/a.exe");
        await page.WaitForAsync("document.querySelector('#panel-docs [role=alert]')?.textContent.includes('글 파일이 아니라')", "실행 파일");
        // 곁칸이 닫혀 있어도 · 다른 탭이어도 연다. 키보드로도
        await ClickAsync(page, "[aria-label='곁칸 닫기']");
        await page.EvalAsync("(() => { const e = document.querySelector('.msg.user .file-ref'); e.focus(); e.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })); })()");
        await page.WaitForAsync("document.querySelector('.file-code pre')?.offsetParent && document.querySelector('.file-code pre').textContent.startsWith('echo ran')", "bat도 글로");
        await ClickAsync(page, "#panel-docs .btn", "← 목록");
        await page.WaitForAsync("!document.querySelector('.file-text')", "목록으로");
        Assert.False(File.Exists(Path.Combine(Ws, "code", "ran.txt")));
        Assert.False(await page.EvalAsync<bool>("!!window.bad"));
        page.AssertNoErrors();
    }

    [Fact]
    public async Task FileJson_RefusesWhatIsNotLinked()
    {
        File.WriteAllText(Path.Combine(Ws, "ok.txt"), "ok");
        File.WriteAllText(Path.Combine(Ws, ".env"), "KEY=secret");
        var room = app.Room("주소", ChatApp.User("q", 0));
        using var client = new HttpClient { BaseAddress = app.BaseAddress };
        Task<HttpResponseMessage> Get(string path) => client.GetAsync($"/Room/{room.Id}?handler=FileJson&path={Uri.EscapeDataString(path)}");
        Assert.Equal("ok", (string)JsonNode.Parse(await (await Get("ok.txt")).Content.ReadAsStringAsync())!["text"]!);
        foreach (var bad in new[] { ".env", ".mcp.json", "../data/rooms.json", Path.Combine(Ws, "ok.txt"), "none.txt", "" })
            Assert.Equal(HttpStatusCode.NotFound, (await Get(bad)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync($"/Room/{room.Id}?handler=FileRefs", new FormUrlEncodedContent([new("refs", "ok.txt")]))).StatusCode); // 앱 화면에서 온 요청이 아님
    }

    [Fact]
    public void Rules_TellConductorsToUseCmdBlock()
    {
        foreach (var level in Enum.GetValues<PermissionLevel>())
        {
            Assert.Contains("```cmd 코드 블록", RoomRules.For(level));
            Assert.Contains("인용(>)", RoomRules.For(level));
            Assert.Contains("```cmd 코드 블록", CodexRoomRules.For(level, terminal: true, memory: true, agy: false));
        }
    }
}
