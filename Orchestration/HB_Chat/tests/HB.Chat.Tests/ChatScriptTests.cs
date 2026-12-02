using System.Text.Json.Nodes;
using HB.Chat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HB.Chat.Tests;

/// <summary>
/// 화면 스크립트(chat.js) 시험: 실제 앱 + 실제 Chrome(없으면 Edge)으로 DOM 결과만 본다 — chat.js는 그대로.
/// 위젯 대상 말풍선 · 20만 자 상한 · 높이 자르기 · 보낸 창 확인 (f 리뷰 803e5f13eb R7), 턴 끝 새 말 받기(이어 붙이기 · 쪽 바꾸기 · 기록이 줄면 전체),
/// 맨 뒤 줄(run-trailing) 바꿔 끼우기 (/self-review a9e6066519 C1). 모든 시험은 끝에 페이지 오류(예외 · console.error · 오류 로그)가 없어야 한다.
/// 브라우저가 없는 PC에서는 건너뛴다(통과로 보인다).
/// </summary>
public sealed class ChatScriptTests(ChatApp app, ChatBrowser browser) : IClassFixture<ChatApp>, IClassFixture<ChatBrowser>
{
    /// <summary>지휘자 말풍선 본문이 그 글인 것이 있는지 (#chat 안만 — 진행 칸 말풍선은 빼고).</summary>
    private static string HasConductor(string text) =>
        $"[...document.querySelectorAll('#chat .msg.conductor .body')].some(b => b.textContent.trim() === '{text}')";

    private static string Widget(string html) => "```widget\n" + html + "\n```";

    /// <summary>지휘자 답의 "# text" · "# send" 제목이 입력칸 · 보내기 단추 id를 가리지 않는다 — 보내기가 그대로 된다.</summary>
    [Fact]
    public async Task ConductorHeadings_DoNotShadowComposerIds()
    {
        if (!browser.Available) return;
        var room = app.Room("heading-ids", ChatApp.User("q", 0), ChatApp.Conductor("# text\n\n# send\n\n# send-form\n\n본문", 1));
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        Assert.Equal(1, await page.EvalAsync<int>("document.querySelectorAll('#text, #send, #send-form').length === 3 ? 1 : 0"));
        Assert.Equal(0, await page.EvalAsync<int>("document.querySelectorAll('#chat #text, #chat #send, #chat #send-form').length"));
        await page.SendAsync("say 1");
        await page.WaitForAsync(HasConductor("say-1"), "보낸 말의 답", ChatPage.TurnWait);
        page.AssertNoErrors();
    }

    /// <summary>두 말풍선에 같은 제목(id md-text)이 있으면 #앵커는 누른 말풍선 안의 제목으로 간다 — 위쪽 말풍선이 아니라.</summary>
    [Fact]
    public async Task AnchorLink_StaysInsideItsBubble()
    {
        if (!browser.Available) return;
        var room = app.Room("anchor-scope", ChatApp.User("q", 0), ChatApp.Conductor("# text\n\n위 말풍선", 1),
            ChatApp.User("q2", 2), ChatApp.Conductor("# text\n\n[제목으로](#text) [없는 곳](#nowhere)", 3));
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        Assert.Equal(2, await page.EvalAsync<int>("document.querySelectorAll('#chat [id=\"md-text\"]').length"));
        // 이동 대상만 기록한다 (실제 스크롤은 창 크기에 따라 다르다)
        await page.EvalAsync("window.__into = []; Element.prototype.scrollIntoView = function () { window.__into.push(this); }");
        await page.EvalAsync("document.querySelector('#chat a[href=\"#md-text\"]').click()");
        Assert.True(await page.EvalAsync<bool>(
            "window.__into.length === 1 && window.__into[0].closest('.msg') === document.querySelector('#chat a[href=\"#md-text\"]').closest('.msg')"));
        await page.EvalAsync("document.querySelector('#chat a[href=\"#md-nowhere\"]').click()");
        Assert.Equal(1, await page.EvalAsync<int>("window.__into.length")); // 그 말풍선에 없으면 움직이지 않는다
        Assert.Equal("", await page.EvalAsync<string>("location.hash"));
        page.AssertNoErrors();
    }

    /// <summary>
    /// 왼쪽 방 목록 접기 · 펴기 (넓은 폭): 단추 · Ctrl+B(입력칸 · 한글 입력 포함, 곁칸 터미널 안은 넘김), 방 전환 뒤 방 머리 펴기 단추,
    /// 새로 읽어도 기억(그리기 전 클래스), 첫 화면 펴기 단추. 좁은 폭은 목록 ↔ 방 규칙 그대로 — 접힘 기억이 목록 화면을 비우지 않는다.
    /// </summary>
    [Fact]
    public async Task RoomList_HideShow_ButtonsCtrlB_Remembered()
    {
        if (!browser.Available) return;
        const string ListShown = "getComputedStyle(document.querySelector('.sidebar')).display !== 'none'";
        const string HeadShowBtn = "getComputedStyle(document.querySelector('.room-head .rooms-show')).display !== 'none'";
        static string CtrlB(string target, string key = "b", bool repeat = false) =>
            $"{target}.dispatchEvent(new KeyboardEvent('keydown', {{ code: 'KeyB', key: '{key}', ctrlKey: true, repeat: {(repeat ? "true" : "false")}, bubbles: true, cancelable: true }}))";
        var room = app.Room("rooms-toggle", ChatApp.User("q", 0), ChatApp.Conductor("답", 1));
        var other = app.Room("rooms-toggle-2", ChatApp.User("q", 0), ChatApp.Conductor("다른 방", 1));
        await using (var page = await browser.OpenAsync(app.RoomUrl(room)))
        {
            // 시험들이 브라우저 저장을 같이 쓴다 — 펼친 상태에서 시작
            await page.EvalAsync("localStorage.setItem('hbchat.rooms', '1'); document.documentElement.classList.remove('rooms-hidden')");
            Assert.True(await page.EvalAsync<bool>(ListShown));
            Assert.False(await page.EvalAsync<bool>(HeadShowBtn));

            await page.EvalAsync("const b = document.querySelector('.sidebar .rooms-hide'); b.focus(); b.click()");
            Assert.False(await page.EvalAsync<bool>(ListShown));
            Assert.True(await page.EvalAsync<bool>(HeadShowBtn));
            Assert.Equal("0", await page.EvalAsync<string>("localStorage.getItem('hbchat.rooms')"));
            Assert.True(await page.EvalAsync<bool>("document.activeElement === document.querySelector('.room-head .rooms-show')")); // 사라진 단추에 초점이 남지 않음

            // 입력칸에서 Ctrl+B (한글 입력이면 key가 'ㅠ') — 펴지고 초점은 입력칸 그대로
            await page.EvalAsync("document.querySelector('#text').focus(); " + CtrlB("document.querySelector('#text')", "ㅠ"));
            Assert.True(await page.EvalAsync<bool>(ListShown));
            Assert.True(await page.EvalAsync<bool>("document.activeElement === document.querySelector('#text')"));

            // 곁칸 터미널 안의 Ctrl+B는 터미널 입력 — 바꾸지 않는다
            await page.EvalAsync("const h = document.createElement('div'); h.className = 'term-host'; document.body.append(h); " + CtrlB("h") + "; h.remove()");
            Assert.True(await page.EvalAsync<bool>(ListShown));

            await page.EvalAsync(CtrlB("document.body"));
            Assert.False(await page.EvalAsync<bool>(ListShown));
            // 누르고 있어 자동 반복된 keydown은 바꾸지 않는다 (번갈아 깜빡이지 않게)
            await page.EvalAsync(CtrlB("document.body", repeat: true));
            Assert.False(await page.EvalAsync<bool>(ListShown));
            Assert.Equal("0", await page.EvalAsync<string>("localStorage.getItem('hbchat.rooms')"));

            // 접힌 채 다른 방으로 (목록 칸은 숨었어도 항목 클릭은 그대로) — 새로 그린 방 머리의 펴기 단추가 듣는다
            await page.EvalAsync($"document.querySelector('a.room-item[data-room=\"{other.Id}\"]').click()");
            await page.WaitForAsync(HasConductor("다른 방"), "다른 방으로 전환");
            Assert.True(await page.EvalAsync<bool>(HeadShowBtn));
            await page.EvalAsync("document.querySelector('.room-head .rooms-show').click()");
            Assert.True(await page.EvalAsync<bool>(ListShown));
            await page.EvalAsync(CtrlB("document.body"));
            page.AssertNoErrors();
        }
        // 새로 읽어도 접힘 — 스크립트 전에 html에 클래스가 달려 있다
        await using (var page = await browser.OpenAsync(app.RoomUrl(room)))
        {
            Assert.True(await page.EvalAsync<bool>("document.documentElement.classList.contains('rooms-hidden')"));
            Assert.False(await page.EvalAsync<bool>(ListShown));
            page.AssertNoErrors();
        }
        // 좁은 폭: 첫 화면은 목록 화면 그대로, 펴기 단추 없음, Ctrl+B는 아무것도 안 함
        await using (var page = await browser.OpenAsync(new Uri(app.BaseAddress, "/"), width: 600, ready: ".welcome"))
        {
            Assert.True(await page.EvalAsync<bool>(ListShown));
            Assert.Equal("none", await page.EvalAsync<string>("getComputedStyle(document.querySelector('.welcome > .rooms-show')).display"));
            Assert.Equal("none", await page.EvalAsync<string>("getComputedStyle(document.querySelector('.sidebar .rooms-hide')).display"));
            await page.EvalAsync(CtrlB("document.body"));
            Assert.Equal("0", await page.EvalAsync<string>("localStorage.getItem('hbchat.rooms')"));
            page.AssertNoErrors();
        }
        // 넓은 첫 화면: 오른쪽 칸 맨 위 펴기 단추로 편다 (펼친 상태로 끝냄)
        await using (var page = await browser.OpenAsync(new Uri(app.BaseAddress, "/"), ready: ".welcome"))
        {
            Assert.False(await page.EvalAsync<bool>(ListShown));
            await page.EvalAsync("const b = document.querySelector('.welcome > .rooms-show'); b.focus(); b.click()");
            Assert.True(await page.EvalAsync<bool>(ListShown));
            Assert.True(await page.EvalAsync<bool>("document.activeElement === document.querySelector('#search')"));
            Assert.Equal("1", await page.EvalAsync<string>("localStorage.getItem('hbchat.rooms')"));
            page.AssertNoErrors();
        }
    }

    // 곁칸을 열고 그 탭으로. 시험들이 브라우저 프로필(localStorage)을 같이 써서, 앞 시험이 곁칸을 연 채 끝나면 "열림"이 되살아난다
    // — 닫혀 있을 때만 누른다 (무조건 누르면 도로 닫혀 실행 순서에 따라 깨진다)
    private static string OpenSideTab(string tab) =>
        "(() => { const t = document.querySelector('#side-toggle'); if (t.getAttribute('aria-expanded') !== 'true') t.click(); document.querySelector('#side-tab-" + tab + "').click(); })()";

    /// <summary>곁칸 문서 탭: 목록 → 로그 본문 → 본문 속 계획서 링크(같은 칸) → 목록. 턴 끝 곁칸 다시 받기에도 본문이 남는다.</summary>
    [Fact]
    public async Task SideDocs_ListOpenFollowLinkBack()
    {
        if (!browser.Available) return;
        var docs = Path.Combine(app.Dir, "ws", "Proj", "docs");
        Directory.CreateDirectory(Path.Combine(docs, "plans"));
        Directory.CreateDirectory(Path.Combine(docs, "worklog"));
        File.WriteAllText(Path.Combine(docs, "plans", "2026-10-30_곁칸-문서.md"), "# 계획 본문\n\n[아래로](#side-data)\n\n## side-data\n");
        File.WriteAllText(Path.Combine(docs, "worklog", "2026-10-30_곁칸-문서.md"), "[계획서](../plans/2026-10-30_곁칸-문서.md)\n\n# 로그 본문\n");
        var room = app.Room("docs-tab", ChatApp.User("q", 0), ChatApp.Conductor("first", 1));
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        await page.EvalAsync(OpenSideTab("docs"));
        await page.WaitForAsync("!!document.querySelector('#docs-list a.docs-log')", "문서 목록", TimeSpan.FromSeconds(10));
        Assert.Contains("곁칸 문서", await page.EvalAsync<string>("document.querySelector('#docs-list').textContent"));

        await page.EvalAsync("document.querySelector('#docs-list a.docs-log').click()");
        await page.WaitForAsync("document.querySelector('#docs-body h1')?.textContent === '로그 본문'", "로그 본문", TimeSpan.FromSeconds(10));
        Assert.True(await page.EvalAsync<bool>("document.querySelector('#docs-list').hidden"));
        Assert.Equal("Proj/docs/worklog/2026-10-30_곁칸-문서.md", await page.EvalAsync<string>("document.querySelector('#docs-path').textContent"));

        await page.EvalAsync("document.querySelector('#docs-body a').click()");
        await page.WaitForAsync("document.querySelector('#docs-body h1')?.textContent === '계획 본문'", "링크로 연 계획서", TimeSpan.FromSeconds(10));
        Assert.EndsWith(app.RoomUrl(room).AbsolutePath, await page.EvalAsync<string>("location.pathname"));
        // 제목 id는 md- 앞붙이기(SafeMarkdown) — 앱의 #side-data를 가리지 않고, 본문 속 #앵커는 그 제목으로 간다 (주소 · 본문 그대로)
        Assert.Equal(0, await page.EvalAsync<int>("document.querySelectorAll('#docs-body #side-data').length"));
        Assert.Equal(1, await page.EvalAsync<int>("document.querySelectorAll('#docs-body #md-side-data').length"));
        await page.EvalAsync("document.querySelector('#docs-body a[href=\"#md-side-data\"]').click()");
        Assert.Equal("계획 본문", await page.EvalAsync<string>("document.querySelector('#docs-body h1').textContent"));

        // 턴이 끝나 곁칸(#side-data)을 다시 받아도 읽던 본문은 그대로 (256b92a166 C8)
        await page.SendAsync("say 1");
        await page.WaitForAsync(HasConductor("say-1"), "턴 끝", ChatPage.TurnWait);
        await page.WaitForAsync("!!document.querySelector('#side-data .side-sec')", "곁칸 다시 받기", TimeSpan.FromSeconds(10));
        Assert.False(await page.EvalAsync<bool>("document.querySelector('#docs-view').hidden"));
        Assert.Equal("계획 본문", await page.EvalAsync<string>("document.querySelector('#docs-body h1').textContent"));

        await page.EvalAsync("document.querySelector('#docs-back').click()");
        await page.WaitForAsync("!document.querySelector('#docs-list').hidden && document.querySelector('#docs-view').hidden", "목록으로", TimeSpan.FromSeconds(10));
        page.AssertNoErrors();
    }

    /// <summary>곁칸 문서 본문 (2026-11-19): Mermaid · 차트는 말풍선처럼 그리고, 위젯 · 슬라이드는 코드 그대로. 문법 오류는 이유 한 줄 + 코드.</summary>
    [Fact]
    public async Task SideDocs_DrawsMermaidAndChart_WidgetStaysCode()
    {
        if (!browser.Available) return;
        var docs = Path.Combine(app.Dir, "ws", "DocsDraw", "docs");
        Directory.CreateDirectory(Path.Combine(docs, "plans"));
        File.WriteAllText(Path.Combine(docs, "plans", "2026-11-19_문서-도표.md"),
            "# 도표 본문\n\n```mermaid\nflowchart LR\n  A[문서 시작] --> B[끝]\n```\n\n```mermaid\nflowchart LR\n  A -->\n```\n\n" +
            "```chart\n{\"type\":\"bar\",\"data\":{\"labels\":[\"가\",\"나\"],\"datasets\":[{\"label\":\"값\",\"data\":[1,2]}]}}\n```\n\n" +
            "```widget\n<p>위젯</p>\n```\n\n```slides\n{\"slides\":[{\"title\":\"장\"}]}\n```\n");
        var room = app.Room("docs-draw", ChatApp.User("q", 0), ChatApp.Conductor("first", 1));
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        await page.EvalAsync(OpenSideTab("docs"));
        await page.WaitForAsync("!!document.querySelector('#docs-list a[data-doc$=\"2026-11-19_문서-도표.md\"]')", "문서 목록", TimeSpan.FromSeconds(10));
        await page.EvalAsync("document.querySelector('#docs-list a[data-doc$=\"2026-11-19_문서-도표.md\"]').click()");
        await page.WaitForAsync("!!document.querySelector('#docs-body iframe.mermaid-frame') && !!document.querySelector('#docs-body .widget.mermaid .widget-note')" +
            " && !!document.querySelector('#docs-body iframe.chart-frame')", "문서 도표 · 오류 한 줄 · 차트", TimeSpan.FromSeconds(20));

        const string Frame = "document.querySelector('#docs-body iframe.mermaid-frame')";
        Assert.Equal("", await page.EvalAsync<string>($"{Frame}.getAttribute('sandbox')"));
        var srcdoc = await page.EvalAsync<string>($"{Frame}.srcdoc");
        Assert.Contains("문서 시작", srcdoc);
        Assert.DoesNotContain("<script", srcdoc);
        Assert.Contains("Parse error", await page.EvalAsync<string>("document.querySelector('#docs-body .widget.mermaid .widget-note').dataset.note"));
        Assert.Equal("\"문서 글로 앱이 그린 도표\"",
            await page.EvalAsync<string>("getComputedStyle(document.querySelector('#docs-body .widget.mermaid .widget-bar'), '::before').content"));
        Assert.Equal("\"문서 데이터로 앱이 그린 차트\"",
            await page.EvalAsync<string>("getComputedStyle(document.querySelector('#docs-body .widget.chart .widget-bar'), '::before').content"));
        // 위젯 · 슬라이드는 말풍선 전용 — 문서에서는 코드 블록(복사 단추 포함) 그대로
        Assert.Equal(2, await page.EvalAsync<int>("document.querySelectorAll('#docs-body pre > code.language-widget, #docs-body pre > code.language-slides').length"));
        Assert.Equal(0, await page.EvalAsync<int>("document.querySelectorAll('#docs-body .widget.slides, #docs-body iframe:not(.mermaid-frame):not(.chart-frame)').length"));
        Assert.True(await page.EvalAsync<bool>("!!document.querySelector('#docs-body code.language-widget').parentElement.querySelector(':scope > .copy')"));
        page.AssertNoErrors();
    }

    /// <summary>문서 탭을 열어 둔 채 턴이 끝나면 "이 방에서 다룬 문서"를 다시 받는다 (목록 화면일 때만).</summary>
    [Fact]
    public async Task SideDocs_TurnEnd_RefreshesRoomList()
    {
        if (!browser.Available) return;
        var plans = Path.Combine(app.Dir, "ws", "Turn", "docs", "plans");
        Directory.CreateDirectory(plans);
        var plan = Path.Combine(plans, "2026-10-30_턴-끝.md");
        File.WriteAllText(plan, "# 턴 끝");
        var room = app.Room("docs-turn", ChatApp.User("q", 0), ChatApp.Conductor("first", 1));
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        await page.EvalAsync(OpenSideTab("docs"));
        await page.WaitForAsync("(document.querySelector('#docs-list').textContent || '').includes('이 방에서 다룬 계획서 · 로그가 없습니다')", "빈 방 목록", TimeSpan.FromSeconds(10));

        // 이 턴에 지휘자가 그 계획서를 읽은 것으로 — 턴이 끝나며 붙는 줄 앞에 둔다
        File.AppendAllText(app.TranscriptPath(room.SessionId), ChatApp.Tool("Read", new JsonObject { ["file_path"] = plan }, 2) + "\n");
        await page.SendAsync("say 1");
        await page.WaitForAsync(HasConductor("say-1"), "턴 끝", ChatPage.TurnWait);
        await page.WaitForAsync(
            "[...document.querySelectorAll('#docs-list a[data-doc]')].some(a => a.dataset.doc.endsWith('2026-10-30_턴-끝.md') && !a.closest('details'))",
            "턴 끝에 방 목록 갱신", TimeSpan.FromSeconds(10));
        Assert.False(await page.EvalAsync<bool>("document.querySelector('#docs-list details.docs-folder').open")); // 방 목록이 생겨 접힘
        page.AssertNoErrors();
    }

    /// <summary>단톡방 칸: 구성원 칩 · @이름 넣기 · 부른 구성원 답 말풍선 · 방 목록에 자식 방 없음.</summary>
    [Fact]
    public async Task Group_CallMember_ShowsAnswerBubble()
    {
        if (!browser.Available) return;
        var (group, error) = app.Services.GetRequiredService<GroupChat>()
            .Create("ws", PermissionLevel.Read, "opus", null, "팀", [("A", "위험을 찾는다"), ("B", "A에 반박한다")]);
        Assert.Null(error);
        await using var page = await browser.OpenAsync(app.RoomUrl(group!));
        Assert.Equal(2, await page.EvalAsync<int>("document.querySelectorAll('.room.group .member').length"));
        foreach (var m in group!.Members)
            Assert.Equal(0, await page.EvalAsync<int>($"document.querySelectorAll('.sidebar a[href=\"/Room/{m.RoomId}\"]').length"));
        Assert.Equal(1, await page.EvalAsync<int>($"document.querySelectorAll('.sidebar a[href=\"/Room/{group.Id}\"]').length"));

        await page.EvalAsync("document.querySelector('.member-call[data-name=\"A\"]').click()");
        Assert.StartsWith("@A", await page.EvalAsync<string>("document.querySelector('#text').value"));
        await page.SendAsync("@A 안녕"); // 가짜 claude 기본 모드 → "Hello"
        await page.WaitForAsync("[...document.querySelectorAll('#chat .msg.group-member .body')].some(b => b.textContent.trim() === 'Hello')", "A의 답", ChatPage.TurnWait);
        Assert.Contains("@A", await page.EvalAsync<string>("document.querySelector('#chat .msg.user .detail').textContent"));
        Assert.Equal("", await page.EvalAsync<string>("document.querySelector('#text').value"));
        page.AssertNoErrors();

        // ③ @All: 둘 다 동시에 답한다 — 사용자 말 머리에 둘, 말풍선 A · B
        await page.SendAsync("@All 다들");
        await page.WaitForAsync("[...document.querySelectorAll('#chat .msg.group-member')].filter(m => m.querySelector('.body').textContent.trim() === 'Hello').length === 3",
            "@All 답 둘", ChatPage.TurnWait);
        Assert.Equal("→ @A, @B", await page.EvalAsync<string>("[...document.querySelectorAll('#chat .msg.user .detail')].pop().textContent.trim()"));
        Assert.Equal(["A", "B"], (await page.EvalAsync<string>("[...document.querySelectorAll('#chat .msg.group-member .who b')].slice(-2).map(b => b.textContent).sort().join(',')")).Split(','));
        Assert.Equal(0, await page.EvalAsync<int>("[...document.querySelectorAll('#chat .note.denied')].length")); // 답이 없다는 줄 없음
        page.AssertNoErrors();

        // 과정 보기(자식 방): 안내 줄 · 입력칸 숨김, 단계 바꾸기는 서버가 거절 (b8697252eb C1 · Codex 리뷰)
        await using var child = await browser.OpenAsync(app.RoomUrl(app.Store.Get(group.Members[0].RoomId)!));
        Assert.True(await child.EvalAsync<bool>("!!document.querySelector('#group-child-banner') && document.querySelector('.composer').hidden"));
        var refused = await child.EvalAsync<string>(
            "(() => { const d = new FormData(); d.append('__RequestVerificationToken', document.querySelector('input[name=__RequestVerificationToken]').value); " +
            "d.append('model', 'opus'); d.append('level', 'Command'); d.append('expectedLevel', 'Read'); " +
            "return fetch(location.pathname + '?handler=Settings', { method: 'POST', body: d }).then(async r => r.status + ' ' + await r.text()); })()");
        Assert.StartsWith("400", refused);
        Assert.Contains("구성원 방", refused);
        Assert.Equal(PermissionLevel.Read, app.Store.Get(group.Members[0].RoomId)!.Level);
        Assert.All(child.Errors, e => Assert.Contains("handler=Settings", e)); // 일부러 낸 400 말고는 오류 없음
    }

    /// <summary>
    /// 단톡방 ⑤: 명령 구성원의 승인 카드가 단톡방 화면에 구성원 이름으로 나오고, 거기서 허용하면 그 구성원이 이어서 답한다. 쓰는 구성원 칩에 단계 표시.
    /// 다시 열어도(snapshot) 기다리는 카드를 받는다.
    /// </summary>
    [Fact]
    public async Task Group_WriterApproval_CardInGroupPane()
    {
        if (!browser.Available) return;
        var (group, error) = app.Services.GetRequiredService<GroupChat>()
            .Create("ws", PermissionLevel.Read, "opus", null, "작업", [new GroupMemberSpec("A", "코드 작업", Level: PermissionLevel.Command), new GroupMemberSpec("B", "리뷰")]);
        Assert.Null(error);
        await using var page = await browser.OpenAsync(app.RoomUrl(group!));
        Assert.Equal("명령", await page.EvalAsync<string>("document.querySelector('.member[data-member] .member-level').textContent.trim()"));
        await page.SendAsync("approve @A");
        await page.WaitForAsync("!!document.querySelector('#live .approval')", "단톡방 승인 카드", ChatPage.TurnWait);
        Assert.Equal("A의 승인 요청 · Bash", await page.EvalAsync<string>("document.querySelector('#live .approval .head span').textContent"));
        Assert.Equal("git status", await page.EvalAsync<string>("document.querySelector('#live .approval .cmd').textContent"));

        // 다시 열면 기다리는 카드를 서버에서 받는다 (GroupCards)
        await using var again = await browser.OpenAsync(app.RoomUrl(group!));
        await again.WaitForAsync("!!document.querySelector('#live .approval')", "다시 연 화면의 카드", ChatPage.TurnWait);

        await page.EvalAsync("[...document.querySelectorAll('#live .approval button')].find(b => b.textContent === '허용').click()");
        await page.WaitForAsync("[...document.querySelectorAll('#chat .msg.group-member .body')].some(b => b.textContent.trim() === 'allowed')", "A의 답", ChatPage.TurnWait);
        await page.WaitForAsync("!document.querySelector('#live .approval') && !document.querySelector('#live .live-line')", "카드 · 끝난 줄 정리", ChatPage.TurnWait);
        await again.WaitForAsync("!document.querySelector('#live .approval')", "다른 화면의 카드도 닫힘", ChatPage.TurnWait);
        page.AssertNoErrors();
        again.AssertNoErrors();
    }

    /// <summary>턴 도중 질문에 답하면 지휘자의 다음 글은 답 아래 새 말풍선에 나온다 — 답 위 옛 말풍선에 이어 쓰여 화면이 멈춘 것처럼 보였다 (사용자 보고).</summary>
    [Fact]
    public async Task QuestionAnswered_NextTextBelowAnswer()
    {
        if (!browser.Available) return;
        var room = app.Services.GetRequiredService<RoomStore>().Create("ws", PermissionLevel.Command, "opus", null);
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        await page.SendAsync("asktext");
        await page.WaitForAsync("!!document.querySelector('#live .question-card')", "질문 카드", ChatPage.TurnWait);
        await page.EvalAsync("(() => { const c = document.querySelector('#live .question-card'); c.querySelector('input:not([type=radio]):not([type=checkbox])').value = 'Red'; [...c.querySelectorAll('button')].find(b => b.textContent === '답하기').click(); })()");
        await page.WaitForAsync("[...document.querySelectorAll('#live .msg.conductor .body')].some(b => b.textContent === 'after')", "답 뒤 글", ChatPage.TurnWait);
        Assert.True(await page.EvalAsync<bool>("(() => { const bodies = [...document.querySelectorAll('#live .msg.conductor .body')], a = document.querySelector('#live .msg.answer'); " +
            "return bodies[0].textContent === 'before' && !!(a.compareDocumentPosition(bodies.find(b => b.textContent === 'after')) & Node.DOCUMENT_POSITION_FOLLOWING); })()"));
        await page.WaitForAsync("document.querySelector('#live .approval .cmd')?.textContent === 'echo hold'", "다음 명령 카드", ChatPage.TurnWait);
        await page.EvalAsync("[...document.querySelectorAll('#live .approval button')].find(b => b.textContent === '허용').click()");
        await page.WaitForAsync("!document.querySelector('#live .approval')", "카드 닫힘", ChatPage.TurnWait);
        page.AssertNoErrors();
    }

    /// <summary>진행 중 말풍선의 글 블록은 빈 줄로 나뉘어 보인다 — 붙어 있어 긴 작업을 읽기 어려웠다 (사용자 보고).</summary>
    [Fact]
    public async Task TextBlocks_SeparatedInLiveBubble()
    {
        if (!browser.Available) return;
        var room = app.Services.GetRequiredService<RoomStore>().Create("ws", PermissionLevel.Command, "opus", null);
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        await page.SendAsync("commit");
        await page.WaitForAsync("document.querySelector('#live .msg.conductor .body')?.textContent === 'one\\n\\ntwo'", "빈 줄로 나뉜 글", ChatPage.TurnWait);
        Assert.Equal("pre-wrap", await page.EvalAsync<string>("getComputedStyle(document.querySelector('#live .msg.conductor .body')).whiteSpace"));
        await page.WaitForAsync("!!document.querySelector('#live .approval')", "명령 카드", ChatPage.TurnWait);
        await page.EvalAsync("[...document.querySelectorAll('#live .approval button')].find(b => b.textContent === '허용').click()");
        await page.WaitForAsync("!document.querySelector('#live .approval')", "카드 닫힘", ChatPage.TurnWait);
        page.AssertNoErrors();
    }

    /// <summary>
    /// 외부 에이전트 말풍선을 턴 도중에 보인다 (사용자 보고 "다른방 다녀왔다가 오면 대답이 노출돼"): run_mode 결과가 오면 진행 칸에 붙고,
    /// 턴이 끝나면 기록 제자리 말풍선 하나만 남는다 (진행 칸 것은 지움 — 두 번 보이지 않게).
    /// </summary>
    [Fact]
    public async Task ExternalRunBubble_ShownMidTurn_ThenOnceInPlace()
    {
        if (!browser.Available) return;
        await HB.Orchestration.Shared.CallLog.AppendAsync(new HB.Orchestration.Shared.CallRecord
        {
            // 말풍선 시각(호출 끝)이 이 턴 사용자 말보다 뒤 — 실제처럼 맨 뒤(Trailing) 자리 (6b6443f26e C3)
            Id = "c-live", Timestamp = DateTimeOffset.UtcNow.AddSeconds(5), Tool = "run_mode", Mode = "review_main", Model = "gpt-6.1-sol", Agent = "codex_cli_sol",
            Prompt = "p", RunId = "0a1b2c3d4e", Step = 1, Success = true, Response = "live external reply", Reason = "r", ElapsedMs = 100,
        }, Path.Combine(app.Dir, "calls.jsonl"));
        var room = app.Services.GetRequiredService<RoomStore>().Create("ws", PermissionLevel.Command, "opus", null);
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        await page.SendAsync("runbubble");
        await page.WaitForAsync("!!document.querySelector('#live .approval')", "명령 카드 (턴 도중)", ChatPage.TurnWait);
        await page.WaitForAsync("[...document.querySelectorAll('#live .live-run .body')].some(b => b.textContent.includes('live external reply'))", "진행 칸 외부 말풍선", ChatPage.TurnWait);
        await page.EvalAsync("[...document.querySelectorAll('#live .approval button')].find(b => b.textContent === '허용').click()");
        await page.WaitForAsync("!document.querySelector('#live .approval') && !document.querySelector('#live .live-run')", "턴 끝 — 진행 칸 말풍선 지움", ChatPage.TurnWait);
        await page.WaitForAsync("[...document.querySelectorAll('#chat .body')].some(b => b.textContent.includes('live external reply'))", "기록 제자리 말풍선", ChatPage.TurnWait);
        Assert.Equal(1, await page.EvalAsync<int>("[...document.querySelectorAll('.body')].filter(b => b.textContent.includes('live external reply')).length"));
        page.AssertNoErrors();
    }

    /// <summary>
    /// 호출 기록이 턴 끝 뒤에 써진 외부 말풍선: 턴 끝 새 말 받기에는 없고 늦은 다시 받기에서 나온다 — 진행 칸에 남기지 않고 기록 제자리에 보인다
    /// (말풍선 시각이 이미 그린 말보다 앞이라 '새 줄 뒤' 받기로는 못 넣는 자리).
    /// </summary>
    [Fact]
    public async Task ExternalRunBubble_RecordAfterTurnEnd_ShownInPlace()
    {
        if (!browser.Available) return;
        var room = app.Services.GetRequiredService<RoomStore>().Create("ws", PermissionLevel.Command, "opus", null);
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        await page.SendAsync("runlate");
        await page.WaitForAsync("[...document.querySelectorAll('#chat .body')].some(b => b.textContent.includes('after review')) && !document.querySelector('#live .msg.conductor')", "턴 끝", ChatPage.TurnWait);
        await HB.Orchestration.Shared.CallLog.AppendAsync(new HB.Orchestration.Shared.CallRecord
        {
            Id = "c-late", Timestamp = DateTimeOffset.UtcNow.AddSeconds(-30), Tool = "run_mode", Mode = "review_main", Model = "gpt-6.1-sol", Agent = "codex_cli_sol",
            Prompt = "p", RunId = "0f0e0d0c0b", Step = 1, Success = true, Response = "late external reply", Reason = "r", ElapsedMs = 100,
        }, Path.Combine(app.Dir, "calls.jsonl"));
        await page.WaitForAsync("[...document.querySelectorAll('#chat .body')].some(b => b.textContent.includes('late external reply'))", "기록 제자리 말풍선", ChatPage.TurnWait);
        Assert.False(await page.EvalAsync<bool>("!!document.querySelector('#live .live-run')"));
        Assert.Equal(1, await page.EvalAsync<int>("[...document.querySelectorAll('.body')].filter(b => b.textContent.includes('late external reply')).length"));
        // 제자리: 말풍선 시각이 그린 말보다 앞이라 지휘자 말 'after review' 앞에 놓인다 (8f79e1752f C5)
        Assert.True(await page.EvalAsync<bool>("(() => { const b = [...document.querySelectorAll('#chat .body')]; const ext = b.find(x => x.textContent.includes('late external reply')), said = b.find(x => x.textContent.includes('after review')); return !!(ext.compareDocumentPosition(said) & Node.DOCUMENT_POSITION_FOLLOWING); })()"));
        page.AssertNoErrors();
    }

    /// <summary>
    /// 설정 탭: 한 탭만 보이고, 누르면 바뀌고, 다시 열면 마지막 탭 · 방금 저장한 것(done)의 탭 · 섹션 주소(#cli)의 탭이 열린다.
    /// </summary>
    [Fact]
    public async Task SettingsTabs_OneShown_RememberedAndPicked()
    {
        if (!browser.Available) return;
        const string Ready = "nav.settings-tabs:not([hidden])";
        const string Shown = "[...document.querySelectorAll('.settings-tab')].filter(p => !p.hidden).map(p => p.dataset.tab).join()";
        Uri At(string path) => new(app.BaseAddress, path);
        await using (var page = await browser.OpenAsync(At("/Settings#tab-general"), ready: Ready))
        {
            Assert.Equal("general", await page.EvalAsync<string>(Shown));
            Assert.Equal("true", await page.EvalAsync<string>("document.querySelector('#tab-btn-general').getAttribute('aria-selected')"));
            await page.EvalAsync("document.querySelector('#tab-btn-connect').click()");
            Assert.Equal("connect", await page.EvalAsync<string>(Shown));
            Assert.Equal("#tab-connect", await page.EvalAsync<string>("location.hash"));
            page.AssertNoErrors();
        }
        await using (var page = await browser.OpenAsync(At("/Settings"), ready: Ready))
            Assert.Equal("connect", await page.EvalAsync<string>(Shown)); // 마지막에 본 탭
        await using (var page = await browser.OpenAsync(At("/Settings?done=theme"), ready: Ready))
            Assert.Equal("general", await page.EvalAsync<string>(Shown)); // 방금 저장한 것 — 기억보다 먼저
        await using (var page = await browser.OpenAsync(At("/Settings#backup"), ready: Ready))
        {
            Assert.Equal("data", await page.EvalAsync<string>(Shown)); // 섹션 주소면 그 섹션이 든 탭
            // 같은 쪽에서 섹션 주소로 (사이드바 #cli 띠) — 다시 불러오지 않고 hashchange (088647d699 C3)
            await page.EvalAsync("location.hash = 'cli'");
            await page.WaitForAsync("[...document.querySelectorAll('.settings-tab')].filter(p => !p.hidden).map(p => p.dataset.tab).join() === 'connect'", "#cli → 연결 탭");
            page.AssertNoErrors();
        }
        // 깨진 퍼센트 인코딩 해시여도 탭 줄이 켜지고 오류가 없다 (088647d699 C2)
        await using (var page = await browser.OpenAsync(At("/Settings#%E0%A4%A"), ready: Ready))
            page.AssertNoErrors();
    }

    /// <summary>서버 요약 중간 글: 진행 중 칸에 흐린 말풍선 + "요약" 표시, '입력 중' 말풍선은 그 아래에 남는다.</summary>
    [Fact]
    public async Task Narration_ShownInLiveBubble()
    {
        if (!browser.Available) return;
        var room = app.Services.GetRequiredService<RoomStore>().Create("ws", PermissionLevel.Command, "opus", null);
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        await page.SendAsync("narrate");
        await page.WaitForAsync("document.querySelector('#live .msg.narration .body')?.textContent === 'middle summary'", "요약 글", ChatPage.TurnWait);
        Assert.Equal("요약", await page.EvalAsync<string>("document.querySelector('#live .msg.narration .who .detail').textContent"));
        await page.WaitForAsync("!!document.querySelector('#live .approval')", "명령 카드", ChatPage.TurnWait);
        await page.EvalAsync("[...document.querySelectorAll('#live .approval button')].find(b => b.textContent === '허용').click()");
        await page.WaitForAsync("!document.querySelector('#live .approval')", "카드 닫힘", ChatPage.TurnWait);
        page.AssertNoErrors();
    }

    /// <summary>명령 카드의 "이 턴 동안 묻지 않기": 다음 명령 카드가 사라지고 켜짐 줄이 뜨며, 꼭 묻는 명령 카드에는 단추가 없고, 끄기로 줄이 닫힌다.</summary>
    [Fact]
    public async Task TurnAllow_CardButton_LineAndOff()
    {
        if (!browser.Available) return;
        var room = app.Services.GetRequiredService<RoomStore>().Create("ws", PermissionLevel.Command, "opus", null);
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        await page.SendAsync("approve3");
        await page.WaitForAsync("document.querySelector('#live .approval .cmd')?.textContent === 'echo one'", "첫 명령 카드", ChatPage.TurnWait);
        await page.EvalAsync("[...document.querySelectorAll('#live .approval button')].find(b => b.textContent === '이 턴 동안 묻지 않기').click()");
        await page.WaitForAsync("document.querySelector('#live .approval .cmd')?.textContent === 'git push'", "꼭 묻는 명령 카드", ChatPage.TurnWait);
        Assert.False(await page.EvalAsync<bool>("[...document.querySelectorAll('#live .approval button')].some(b => b.textContent === '이 턴 동안 묻지 않기')"));
        await page.WaitForAsync("document.querySelector('#live .bg-wait')?.textContent.includes('이 턴은 명령을 묻지 않습니다')", "켜짐 줄", ChatPage.TurnWait);
        // 허용한 카드는 거절 줄로 보이지 않는다
        Assert.True(await page.EvalAsync<bool>("[...document.querySelectorAll('#live .approval-line')].some(l => l.textContent.includes('이 턴 허용') && !l.classList.contains('denied'))"));
        await page.EvalAsync("[...document.querySelectorAll('#live .bg-wait button')].find(b => b.textContent === '끄기').click()");
        await page.WaitForAsync("!document.querySelector('#live .bg-wait')", "끄기로 줄 닫힘", ChatPage.TurnWait);
        await page.EvalAsync("[...document.querySelectorAll('#live .approval button')].find(b => b.textContent === '허용').click()");
        await page.WaitForAsync("!document.querySelector('#live .approval')", "카드 닫힘", ChatPage.TurnWait);
        page.AssertNoErrors();
    }

    /// <summary>단톡방 구성원 카드에서도 같은 단추 · 구성원 이름의 켜짐 줄 · 끄기 (자식 방으로 보냄).</summary>
    [Fact]
    public async Task Group_TurnAllow_MemberLineAndOff()
    {
        if (!browser.Available) return;
        var (group, error) = app.Services.GetRequiredService<GroupChat>()
            .Create("ws", PermissionLevel.Read, "opus", null, "작업", [new GroupMemberSpec("A", "코드 작업", Level: PermissionLevel.Command), new GroupMemberSpec("B", "리뷰")]);
        Assert.Null(error);
        await using var page = await browser.OpenAsync(app.RoomUrl(group!));
        await page.SendAsync("approve3 @A");
        await page.WaitForAsync("document.querySelector('#live .approval .cmd')?.textContent === 'echo one'", "첫 명령 카드", ChatPage.TurnWait);
        await page.EvalAsync("[...document.querySelectorAll('#live .approval button')].find(b => b.textContent === '이 턴 동안 묻지 않기').click()");
        await page.WaitForAsync("document.querySelector('#live .approval .cmd')?.textContent === 'git push'", "꼭 묻는 명령 카드", ChatPage.TurnWait);
        await page.WaitForAsync("document.querySelector('#live .bg-wait')?.textContent.includes('A: 이 턴은 명령을 묻지 않습니다')", "구성원 켜짐 줄", ChatPage.TurnWait);

        // 다시 열어도 켜짐 줄을 서버에서 받는다 (GroupCards)
        await using var again = await browser.OpenAsync(app.RoomUrl(group!));
        await again.WaitForAsync("!!document.querySelector('#live .bg-wait')", "다시 연 화면의 줄", ChatPage.TurnWait);

        await page.EvalAsync("[...document.querySelectorAll('#live .bg-wait button')].find(b => b.textContent === '끄기').click()");
        await page.WaitForAsync("!document.querySelector('#live .bg-wait')", "끄기로 줄 닫힘", ChatPage.TurnWait);
        await again.WaitForAsync("!document.querySelector('#live .bg-wait')", "다른 화면의 줄도 닫힘", ChatPage.TurnWait);
        await page.EvalAsync("[...document.querySelectorAll('#live .approval button')].find(b => b.textContent === '허용').click()");
        await page.WaitForAsync("[...document.querySelectorAll('#chat .msg.group-member .body')].some(b => b.textContent.trim() === 'allowed')", "A의 답", ChatPage.TurnWait);
        page.AssertNoErrors();
        again.AssertNoErrors();
    }

    /// <summary>
    /// 첨부 그림 칩을 누르면 새 창(데스크톱은 같은 탭으로 가서 닫을 길이 없었다 — 사용자 보고) 대신 화면 위 크게 보기 — ✕로 닫힌다. 그림이 아닌 첨부는 링크 그대로.
    /// </summary>
    [Fact]
    public async Task AttachmentImage_OpensOverlayWithClose()
    {
        if (!browser.Available) return;
        var room = app.Room("attach-view");
        var folder = Attachments.Folder(Path.Combine(app.Dir, "data"), room.Id);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "pic.png"), Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="));
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "x");
        var text = "보세요\n" + Attachments.Marker + Path.Combine(folder, "pic.png") + "\n" + Attachments.Marker + Path.Combine(folder, "notes.txt");
        File.AppendAllText(app.TranscriptPath(room.SessionId), ChatApp.User(text, 0) + "\n" + ChatApp.Conductor("봤어요", 1) + "\n");
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        await page.WaitForAsync("!!document.querySelector('#chat a.attach img')", "첨부 그림 칩", ChatPage.TurnWait);
        var before = await page.EvalAsync<string>("location.href");
        await page.EvalAsync("document.querySelector('#chat a.attach img').click()");
        await page.WaitForAsync("!!document.querySelector('.shot-view img')", "크게 보기", ChatPage.TurnWait);
        Assert.Equal(before, await page.EvalAsync<string>("location.href")); // 화면을 떠나지 않음
        Assert.Contains("pic.png", await page.EvalAsync<string>("document.querySelector('.shot-view img').alt"));
        await page.EvalAsync("document.querySelector('.shot-view .shot-x').click()");
        await page.WaitForAsync("!document.querySelector('.shot-view')", "✕로 닫힘", ChatPage.TurnWait);
        // 그림이 아닌 첨부는 링크 그대로 (크게 보기 없음)
        Assert.Equal(1, await page.EvalAsync<int>("[...document.querySelectorAll('#chat a.attach')].filter(a => !a.querySelector('img') && a.target === '_blank').length"));

        // 곁칸 첨부 탭의 그림 줄도 같은 크게 보기 — Esc로 닫힌다 (사용자 보고: "첨부에서 이미지 클릭하면 x 버튼이 없엉" — 곁칸 첨부 탭)
        await page.EvalAsync(OpenSideTab("files"));
        await page.WaitForAsync("!!document.querySelector('#side-sec-files a.attach-image')", "곁칸 첨부 그림 줄", ChatPage.TurnWait);
        Assert.Equal(1, await page.EvalAsync<int>("document.querySelectorAll('#side-sec-files a.attach-image').length")); // notes.txt는 링크 그대로
        await page.EvalAsync("document.querySelector('#side-sec-files a.attach-image').click()");
        await page.WaitForAsync("!!document.querySelector('.shot-view .shot-x')", "곁칸에서 연 크게 보기 · ✕", ChatPage.TurnWait);
        Assert.Equal(before, await page.EvalAsync<string>("location.href"));
        await page.EvalAsync("document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))");
        await page.WaitForAsync("!document.querySelector('.shot-view')", "Esc로 닫힘", ChatPage.TurnWait);
        page.AssertNoErrors();
    }

    /// <summary>명령 방의 작업 폴더 밖 쓰기 카드: 경로 · 안내 줄 · "쓸 내용" 미리보기, 허용 단추가 있다(잘려도 허용). 거절하면 카드가 닫힌다.</summary>
    [Fact]
    public async Task OutsideWriteCard_ShowsPathPreview()
    {
        if (!browser.Available) return;
        var room = app.Store.Create("ws", PermissionLevel.Command, "opus", "밖 쓰기");
        // 시험 앱 폴더 밖 — 그 폴더는 세션 기록 폴더(projects)의 부모라 "Claude 설정 폴더"로 막힌다. 가짜 claude는 실제로 쓰지 않는다
        var path = Path.Combine(Path.GetTempPath(), "hbchat-outside-" + Guid.NewGuid().ToString("N")[..8], "note.txt");
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        await page.SendAsync("writeto " + path);
        await page.WaitForAsync("!!document.querySelector('#live .approval')", "쓰기 카드", ChatPage.TurnWait);
        Assert.Equal(path, await page.EvalAsync<string>("document.querySelector('#live .approval .cmd').textContent"));
        Assert.Contains("작업 폴더 밖 파일 쓰기", await page.EvalAsync<string>("document.querySelector('#live .approval .warn-line').textContent"));
        Assert.StartsWith("쓸 내용: content=", await page.EvalAsync<string>("document.querySelectorAll('#live .approval .cmd')[1].textContent"));
        var buttons = await page.EvalAsync<string>("[...document.querySelectorAll('#live .approval button')].map(b => b.textContent).join('|')");
        Assert.Contains("허용", buttons);
        await page.EvalAsync("[...document.querySelectorAll('#live .approval button')].find(b => b.textContent === '거절').click()");
        await page.WaitForAsync("!document.querySelector('#live .approval')", "카드 닫힘", ChatPage.TurnWait);
        page.AssertNoErrors();
    }

    /// <summary>
    /// 단톡방 답 실시간 표시: 부른 구성원의 글 조각 · 도구 칩이 진행 칸 임시 말풍선에 흐르고, 새로 연 화면(다시 붙음)도 쌓인 글을 받는다.
    /// 끝나면 임시 말풍선이 사라지고 대화 줄 말풍선 하나만 남는다. 가짜 claude 'stream'은 go 파일을 기다린다.
    /// </summary>
    [Fact]
    public async Task Group_LiveText_StreamsThenAnswer()
    {
        if (!browser.Available) return;
        var (group, error) = app.Services.GetRequiredService<GroupChat>()
            .Create("ws", PermissionLevel.Read, "opus", null, "흐름", [("A", ""), ("B", "")]);
        Assert.Null(error);
        var a = group!.Members[0];
        const string streaming = "#live .msg.group-member.streaming";
        await using var page = await browser.OpenAsync(app.RoomUrl(group));
        await page.SendAsync("stream @A");
        await page.WaitForAsync($"document.querySelector('{streaming} .body')?.textContent === 'Hello'", "A의 흐르는 글", ChatPage.TurnWait);
        Assert.Equal(a.Id, await page.EvalAsync<string>($"document.querySelector('{streaming}').dataset.member"));
        Assert.StartsWith("Read", await page.EvalAsync<string>($"document.querySelector('{streaming} .chips .chip').textContent"));
        Assert.Equal(1, await page.EvalAsync<int>($"document.querySelectorAll('{streaming}').length")); // 부르지 않은 B는 없음

        await using var again = await browser.OpenAsync(app.RoomUrl(group));
        await again.WaitForAsync($"document.querySelector('{streaming} .body')?.textContent === 'Hello'", "다시 연 화면의 쌓인 글", ChatPage.TurnWait);

        Directory.CreateDirectory(Path.Combine(app.Dir, "tasks"));
        File.WriteAllText(Path.Combine(app.Dir, "tasks", "go-" + app.Store.Get(a.RoomId)!.SessionId), "");
        foreach (var p in new[] { page, again })
        {
            await p.WaitForAsync("[...document.querySelectorAll('#chat .msg.group-member .body')].some(b => b.textContent.trim() === 'Hello world')", "A의 답", ChatPage.TurnWait);
            await p.WaitForAsync($"!document.querySelector('{streaming}')", "임시 말풍선 지움", ChatPage.TurnWait);
            p.AssertNoErrors();
        }
    }

    /// <summary>
    /// 단톡방 만들기: Codex 모델 · 강도 칸은 엔진이 Codex일 때만 보인다 (단계 칸 잠금 · 되돌림은 그대로). 구성원 작업 폴더 칸 값이 그 구성원 자식 방 폴더가 되고,
    /// 단톡방 머리에 "작업 폴더 2곳" · 다른 폴더 구성원 칩에 폴더 이름.
    /// </summary>
    [Fact]
    public async Task GroupCreate_CodexFieldsOnlyForCodex_MemberWorkspace()
    {
        if (!browser.Available) return;
        await using var page = await browser.OpenAsync(new Uri(app.BaseAddress, "/?new=1"), ready: "form.group-create");
        const string row = "document.querySelectorAll('form.group-create .group-member-row')[1]";
        static string Codex(string row) => $"[...{row}.querySelectorAll('select[name=codexModels], select[name=codexEfforts]')].map(s => s.hidden ? 'h' : 'v').join('')";
        static string SetEngine(string row, string engine) =>
            $"(() => {{ const e = {row}.querySelector('select[name=engines]'); e.value = '{engine}'; e.dispatchEvent(new Event('change', {{ bubbles: true }})); }})()";
        Assert.Equal("hh", await page.EvalAsync<string>(Codex(row)));
        await page.EvalAsync($"{row}.querySelector('select[name=levels]').value = 'Command'");
        await page.EvalAsync(SetEngine(row, "codex"));
        Assert.Equal("vv", await page.EvalAsync<string>(Codex(row)));
        Assert.Equal("Read", await page.EvalAsync<string>($"{row}.querySelector('select[name=levels]').value"));
        Assert.Equal("hh", await page.EvalAsync<string>(Codex("document.querySelectorAll('form.group-create .group-member-row')[0]"))); // 다른 줄은 그대로
        await page.EvalAsync(SetEngine(row, "claude"));
        Assert.Equal("hh", await page.EvalAsync<string>(Codex(row)));
        Assert.Equal("Command", await page.EvalAsync<string>($"{row}.querySelector('select[name=levels]').value"));

        await page.EvalAsync("(() => { const f = document.querySelector('form.group-create'); f.querySelector('select[name=workspace]').value = 'ws'; " +
                             "f.querySelector('input[name=title]').value = '두 폴더'; const n = f.querySelectorAll('input[name=names]'); n[0].value = 'A'; n[1].value = 'B'; " +
                             "f.querySelectorAll('select[name=memberWorkspaces]')[1].value = 'ToolWithCS'; f.requestSubmit(); })()");
        await page.WaitForAsync("location.pathname.startsWith('/Room/') && !!document.querySelector('.room.group')", "만든 단톡방", ChatPage.TurnWait);
        var group = app.Store.All().Single(r => r.IsGroup && r.Title == "두 폴더");
        Assert.Equal(("ws", "ws", "ToolWithCS"), (group.Workspace, app.Store.Get(group.Members[0].RoomId)!.Workspace, app.Store.Get(group.Members[1].RoomId)!.Workspace));
        Assert.Contains("작업 폴더 2곳", await page.EvalAsync<string>("document.querySelector('.room-head .head-title .muted').textContent"));
        Assert.Equal("ToolWithCS", await page.EvalAsync<string>("[...document.querySelectorAll('.member .member-ws')].map(b => b.textContent.trim()).join(',')"));
        page.AssertNoErrors();

        // 구성원이 모두 단톡방 폴더가 아닌 한 폴더면 머리는 그 폴더 — 칩 배지와 맞게 (/self-review 128de5a971 C1)
        var (moved, error) = app.Services.GetRequiredService<GroupChat>().Create("ws", PermissionLevel.Read, "opus", null, "옮김",
            [new GroupMemberSpec("A", "", Workspace: "ToolWithCS"), new GroupMemberSpec("B", "", Workspace: "ToolWithCS")]);
        Assert.Null(error);
        await using var other = await browser.OpenAsync(app.RoomUrl(moved!));
        Assert.EndsWith("· ToolWithCS", (await other.EvalAsync<string>("document.querySelector('.room-head .head-title .muted').textContent")).Trim());
        other.AssertNoErrors();
    }

    /// <summary>
    /// 좁은 창(미니 창 등)에서도 보통 슬라이드로 그려진다 (/self-review 832f22f583 C1). 고치기 전 실측(2026-10-29): 틀 406 · 306px에서 reveal이
    /// 스크롤 보기로 바뀌어(scrollActivationWidth 기본 435) sessionStorage SecurityError, loading-scroll-mode 클래스가 남고 화살표 · 쪽 번호 없는
    /// 세로 보기가 됐다(빈 틀은 아님) → scrollActivationWidth:null. 틀 안 예외는 다른 대상(OOPIF)이라 이 탭의 Errors에 잡히지 않아 틀 안 상태로 본다.
    /// </summary>
    [Theory]
    [InlineData(1280)]
    [InlineData(480)]
    [InlineData(380)]
    public async Task Slides_RenderAtWindowWidth(int width)
    {
        if (!browser.Available) return;
        var room = app.Room("slides-" + width,
            ChatApp.Conductor("```slides\n{\"title\":\"Deck\",\"slides\":[{\"title\":\"One\",\"body\":\"hello\"},{\"title\":\"Two\",\"body\":\"world\"}]}\n```", 0));
        await using var page = await browser.OpenAsync(app.RoomUrl(room), width, 800);
        await page.WaitForAsync("!!document.querySelector('iframe.slides-frame')", "슬라이드 틀");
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

    /// <summary>Mermaid 도표 (2026-11-07): 지휘자 말풍선만, 그리기 틀은 페이지에 하나, 표시 틀은 스크립트 없이 SVG만, 문법 오류는 이유 한 줄 + 코드.</summary>
    [Fact]
    public async Task Mermaid_DrawsSvgInScriptlessFrame_ErrorStaysCode()
    {
        if (!browser.Available) return;
        var room = app.Room("mermaid",
            ChatApp.User("```mermaid\nflowchart LR\n  U --> V\n```", 0),
            ChatApp.Conductor("```mermaid\nmindmap\n  root((중심))\n    가지 A\n    가지 B\n```\n\n```mermaid\nflowchart LR\n  A[시작] --> B[끝]\n```", 1),
            ChatApp.Conductor("```mermaid\nflowchart LR\n  A -->\n```", 2),
            // 도표 글의 init으로 securityLevel을 풀어도 strict 그대로 — 링크 · 클릭이 SVG에 남지 않는다
            ChatApp.Conductor("```mermaid\n%%{init: {\"securityLevel\": \"loose\"}}%%\nflowchart LR\n  A[누르기] --> B\n  click A \"javascript:alert(1)\"\n  click B call alert(2)\n```", 3));
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        await page.WaitForAsync("document.querySelectorAll('#chat iframe.mermaid-frame').length === 3 && !!document.querySelector('#chat .widget.mermaid .widget-note')",
            "도표 틀 셋 · 오류 한 줄");
        var loose = await page.EvalAsync<string>("document.querySelectorAll('#chat .msg.conductor')[2].querySelector('iframe.mermaid-frame').srcdoc");
        Assert.Contains("누르기", loose);
        Assert.DoesNotContain("javascript:", loose);
        Assert.DoesNotContain("alert", loose);

        Assert.False(await page.EvalAsync<bool>("!!document.querySelector('#chat .msg.user .widget, #chat .msg.user iframe')"));
        // 그리기 틀로 간 focus는 입력칸으로 돌아온다 (뚫린 틀이 입력을 가로채지 않게)
        Assert.True(await page.EvalAsync<bool>("(() => { const f = document.querySelector('iframe.mermaid-renderer'); document.getElementById('text').focus(); f?.focus(); return !!f; })()"),
            "그리기 틀이 벌써 치워짐");
        await page.WaitForAsync("document.activeElement?.id === 'text'", "focus 되찾음");
        // 그릴 것이 없으면 틀을 치운다
        await page.WaitForAsync("!document.querySelector('iframe.mermaid-renderer')", "그리기 틀 치움");
        const string First = "document.querySelector('#chat iframe.mermaid-frame')";
        Assert.Equal("", await page.EvalAsync<string>($"{First}.getAttribute('sandbox')"));
        var srcdoc = await page.EvalAsync<string>($"{First}.srcdoc");
        Assert.Contains("<svg", srcdoc);
        Assert.Contains("중심", srcdoc);
        Assert.DoesNotContain("<script", srcdoc);
        Assert.NotEqual("", await page.EvalAsync<string>($"{First}.style.aspectRatio")); // 틀 모양은 도표 비율

        const string Failed = "document.querySelectorAll('#chat .msg.conductor')[1]";
        Assert.Contains("Parse error", await page.EvalAsync<string>($"{Failed}.querySelector('.widget-note').dataset.note"));
        Assert.True(await page.EvalAsync<bool>($"!!{Failed}.querySelector('.widget.mermaid > pre > code.language-mermaid')"));
        Assert.False(await page.EvalAsync<bool>($"!!{Failed}.querySelector('iframe, .widget-bar')"));
        page.AssertNoErrors();
    }

    [Fact]
    public async Task Widget_OnlyConductorBubbles_OversizeStaysCode()
    {
        if (!browser.Available) return;
        var room = app.Room("widget-scope",
            ChatApp.User(Widget("<b>from user</b>"), 0),
            ChatApp.Conductor("ok\n\n" + Widget("<b>small</b>"), 1),
            ChatApp.Conductor(Widget("<i>" + new string('a', 200_000) + "</i>"), 2),
            // 경계: 코드 글이 정확히 상한(200,000자 — 끝 줄바꿈 포함)이면 아직 틀 (c8752a0b82 C10)
            ChatApp.Conductor(Widget(new string('b', 199_999)), 3));
        await using var page = await browser.OpenAsync(app.RoomUrl(room));

        Assert.False(await page.EvalAsync<bool>("!!document.querySelector('#chat .msg.user .widget, #chat .msg.user iframe')"));
        var conductors = "document.querySelectorAll('#chat .msg.conductor')";
        // 보통 위젯: 틀 + 실행 단추, 스크립트는 꺼진 채 (sandbox 빈 값)
        Assert.Equal("", await page.EvalAsync<string>($"{conductors}[0].querySelector('.widget > iframe.widget-frame').getAttribute('sandbox')"));
        Assert.True(await page.EvalAsync<bool>($"!!{conductors}[0].querySelector('.widget .widget-run')"));
        // 20만 자 넘음: 안내 + 코드, 틀 없음
        Assert.False(await page.EvalAsync<bool>($"!!{conductors}[1].querySelector('iframe')"));
        Assert.Contains("코드로만", await page.EvalAsync<string>($"{conductors}[1].querySelector('.widget .widget-note').dataset.note"));
        Assert.True(await page.EvalAsync<bool>($"!!{conductors}[1].querySelector('.widget pre > code.language-widget')"));
        Assert.Equal(200_000, await page.EvalAsync<int>($"{conductors}[2].querySelector('.widget code.language-widget').textContent.length"));
        Assert.True(await page.EvalAsync<bool>($"!!{conductors}[2].querySelector('.widget > iframe.widget-frame')"));
        page.AssertNoErrors();
    }

    [Fact]
    public async Task Widget_Run_HeightClampedToRange_OnlyFromOwnFrame()
    {
        if (!browser.Available) return;
        // body 안쪽 여백 8px이 위아래로 붙는다: 300 → 316, 0 → 16(최소 40), 3000 → 3016(최대 1200)
        var room = app.Room("widget-height",
            ChatApp.Conductor(Widget("<div style=\"height:3000px\"></div>"), 0),
            ChatApp.Conductor(Widget("<div style=\"height:0\"></div>"), 1),
            ChatApp.Conductor(Widget("<div style=\"height:300px\"></div>"), 2));
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        const string Boxes = "document.querySelectorAll('#chat .msg.conductor .widget')";
        string Frame(int i) => $"{Boxes}[{i}].querySelector('iframe.widget-frame')";

        async Task Run(int i, string height)
        {
            // 틀은 loading=lazy — 보이는 자리로 옮겨야 불러온다
            await page.EvalAsync($"(() => {{ const b = {Boxes}[{i}]; b.scrollIntoView(); b.querySelector('.widget-run').click(); b.scrollIntoView(); }})()");
            Assert.Equal("allow-scripts", await page.EvalAsync<string>($"{Frame(i)}.getAttribute('sandbox')"));
            await page.WaitForAsync($"{Frame(i)}.style.height === '{height}'", $"위젯 {i} 높이 {height}");
        }

        await Run(0, "1200px");
        Assert.Equal("", await page.EvalAsync<string>($"{Frame(1)}.style.height")); // 다른 틀의 높이는 그대로
        await Run(1, "40px");
        await Run(2, "316px");
        // 틀이 아닌 창(이 페이지)이 보낸 높이 알림은 무시 — 메시지는 보낸 차례로 오므로, 뒤에 보낸 확인용 메시지가 오면 앞 것은 처리가 끝났다 (지휘자 K4)
        await page.EvalAsync("new Promise(r => { addEventListener('message', function done(e) { if (e.data && e.data.hbTestDone) { removeEventListener('message', done); r(); } }); " +
                             "postMessage({ hbWidgetHeight: 77 }, '*'); postMessage({ hbTestDone: true }, '*'); })");
        Assert.Equal(["1200px", "40px", "316px"],
            (await page.EvalAsync($"[...{Boxes}].map(b => b.querySelector('iframe').style.height)"))!.AsArray().Select(n => (string)n!).ToArray());
        page.AssertNoErrors();
    }

    [Fact]
    public async Task TurnEnd_AppendsOnlyNewLines()
    {
        if (!browser.Available) return;
        var room = app.Room("append", ChatApp.User("q", 0), ChatApp.Conductor("first", 1));
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        await page.EvalAsync("document.querySelector('#chat').dataset.mark = 'kept'; document.querySelector('#chat .msg.conductor').dataset.mark = 'kept'");

        await page.SendAsync("say 3");
        await page.WaitForAsync(HasConductor("say-3"), "새 말 say-3", ChatPage.TurnWait);

        // 쪽을 다시 그리지 않고 뒤에만 붙였다 — 앞 말풍선 DOM이 그대로, 같은 말이 두 번 없음
        Assert.True(await page.EvalAsync<bool>("!!document.querySelector('#chat[data-mark=kept] .msg.conductor[data-mark=kept]')"));
        Assert.Equal(new[] { "first", "say-1", "say-2", "say-3" },
            (await page.EvalAsync("[...document.querySelectorAll('#chat .msg.conductor .body')].map(b => b.textContent.trim())"))!.AsArray().Select(n => (string)n!).ToArray());
        Assert.Equal(2, await page.EvalAsync<int>("document.querySelectorAll('#chat .msg.user').length"));
        page.AssertNoErrors();
    }

    [Fact]
    public async Task TurnEnd_MoreThanAPage_SwapsToLastPage()
    {
        if (!browser.Available) return;
        var room = app.Room("reset", ChatApp.User("q", 0), ChatApp.Conductor("first", 1));
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        await page.EvalAsync("document.querySelector('#chat').dataset.mark = 'old'");

        await page.SendAsync("say 60"); // 새 말 61개 > 한 쪽 50개
        await page.WaitForAsync(HasConductor("say-60"), "새 말 say-60", ChatPage.TurnWait);

        Assert.False(await page.EvalAsync<bool>("!!document.querySelector('#chat[data-mark=old]')")); // 붙이지 않고 쪽을 바꿈
        Assert.Equal(RoomList.PageSize, await page.EvalAsync<int>("document.querySelectorAll('#chat .msg.conductor').length"));
        Assert.False(await page.EvalAsync<bool>(HasConductor("first")));
        Assert.Equal("1", await page.EvalAsync<string>("document.querySelector('#chat').dataset.hasMore"));
        page.AssertNoErrors();
    }

    [Fact]
    public async Task TurnEnd_ShorterRecord_ReloadsWholePage()
    {
        if (!browser.Available) return;
        var room = app.Room("shrink", ChatApp.User("q", 0), ChatApp.Conductor("old-1", 1), ChatApp.User("q2", 2), ChatApp.Conductor("old-2", 3));
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        await page.EvalAsync("document.querySelector('#chat').dataset.mark = 'old'");

        await page.SendAsync("shrink"); // 기록이 첫 줄 + 새 두 줄로 다시 쓰임 (마지막 줄 번호가 줄어듦)
        await page.WaitForAsync(HasConductor("shrunk"), "다시 쓴 기록", ChatPage.TurnWait);

        Assert.False(await page.EvalAsync<bool>("!!document.querySelector('#chat[data-mark=old]')"));
        Assert.False(await page.EvalAsync<bool>(HasConductor("old-1") + " || " + HasConductor("old-2")));
        Assert.Equal(1, await page.EvalAsync<int>("document.querySelectorAll('#chat .msg.conductor').length"));
        page.AssertNoErrors();
    }

    [Fact]
    public async Task TurnEnd_TrailingLine_ReplacedNotDuplicated()
    {
        if (!browser.Available) return;
        var room = app.Room("trailing", ChatApp.User("q", 0), ChatApp.Conductor("a", 1));
        // 마지막 말보다 늦은 방 기록 줄 — 맨 뒤(run-trailing)에 그려진다
        new ApprovalLog(() => app.Services.GetRequiredService<IOptions<ChatOptions>>().Value.DataFolder).Note(room.Id, RoomNotes.BackgroundTool, "trailing-note");
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        Assert.Equal(1, await page.EvalAsync<int>("document.querySelectorAll('#chat .system.note.run-trailing').length"));

        await page.SendAsync("say 1");
        await page.WaitForAsync(HasConductor("say-1"), "새 말 say-1", ChatPage.TurnWait);

        // 새 말 조각이 그 줄을 다음 말 앞 제자리로 다시 보낸다 — 앞서 그린 맨 뒤 줄은 지워져 하나만
        Assert.Equal(1, await page.EvalAsync<int>("document.querySelectorAll('#chat .system.note').length"));
        Assert.Equal(0, await page.EvalAsync<int>("document.querySelectorAll('#chat .run-trailing').length"));
        Assert.True(await page.EvalAsync<bool>(
            "(() => { const n = document.querySelector('#chat .system.note'); const m = [...document.querySelectorAll('#chat .msg.conductor')].at(-1); " +
            "return n.textContent.includes('trailing-note') && !!(n.compareDocumentPosition(m) & Node.DOCUMENT_POSITION_FOLLOWING); })()"));
        page.AssertNoErrors();
    }

    /// <summary>
    /// 서브에이전트 말풍선 (진행 칸): 도는 동안 중간 글이 쌓이고(모르는 Agent 호출의 글은 없음), 끝 알림의 최종 답으로 바뀌고,
    /// 다시 연 화면도 서버 목록으로 같은 말풍선을 받는다. 턴이 끝나면 진행 칸에서 빠진다 (쉬지 않는 실행).
    /// </summary>
    [Fact]
    public async Task SubagentBubble_LiveWordsThenFinal()
    {
        if (!browser.Available) return;
        var room = app.Store.Create("ws", PermissionLevel.Command, "opus", "sub-live");
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        await page.SendAsync("subsay please");
        await page.WaitForAsync("!!document.querySelector('#live .approval')", "서브에이전트 명령 카드", ChatPage.TurnWait);
        const string lines = "[...document.querySelectorAll('#live .msg.live-sub .sub-line')].map(n => n.textContent).join('|')";
        Assert.Equal("apples are red", await page.EvalAsync<string>(lines));
        Assert.Equal("general-purpose · Check apples — 진행 중", await page.EvalAsync<string>("document.querySelector('#live .msg.live-sub .who').textContent"));

        await using var again = await browser.OpenAsync(app.RoomUrl(room));
        await again.WaitForAsync("!!document.querySelector('#live .msg.live-sub .sub-line')", "다시 연 화면의 서브에이전트 말풍선", ChatPage.TurnWait);
        Assert.Equal("apples are red", await again.EvalAsync<string>(lines));

        await page.EvalAsync("[...document.querySelectorAll('#live .approval button')].find(b => b.textContent === '허용').click()");
        // 끝 알림 뒤 지휘자 자기 명령 카드에서 멈춘다 — 그 사이 말풍선은 최종 답으로 바뀌어 있다
        await page.WaitForAsync("document.querySelector('#live .msg.live-sub .sub-final')?.textContent === 'FINAL apples'", "서브에이전트 최종 답", ChatPage.TurnWait);
        Assert.Equal("general-purpose · Check apples — 끝", await page.EvalAsync<string>("document.querySelector('#live .msg.live-sub .who').textContent"));
        Assert.Equal(0, await page.EvalAsync<int>("document.querySelectorAll('#live .msg.live-sub .sub-line').length"));
        await page.WaitForAsync("!!document.querySelector('#live .approval')", "지휘자 명령 카드", ChatPage.TurnWait);
        await page.EvalAsync("[...document.querySelectorAll('#live .approval button')].find(b => b.textContent === '허용').click()");
        await page.WaitForAsync("!document.querySelector('#live .approval') && !document.querySelector('#live .msg.live-sub')",
            "턴 끝 — 진행 칸 말풍선 정리", ChatPage.TurnWait);
        page.AssertNoErrors();
        again.AssertNoErrors();
    }

    /// <summary>
    /// 기록의 서브에이전트 답: 전경(Agent 결과의 hand-back을 걷은 글) · 백그라운드(알림 &lt;result&gt;) 둘 다 서브에이전트 말풍선 —
    /// 이름은 종류, 설명은 옆에, 중간 보고 표시. 백그라운드 명령 알림은 안내 줄 그대로.
    /// </summary>
    [Fact]
    public async Task SubagentBubble_FromTranscript()
    {
        if (!browser.Available) return;
        static string Agent(string id, string type, string desc, int second) => ChatApp.Tool("Agent", new JsonObject { ["subagent_type"] = type, ["description"] = desc, ["prompt"] = "p" }, second)
            .Replace("\"id\":\"t" + second + "\"", "\"id\":\"" + id + "\"");
        static string Result(string id, string text, int second) => new JsonObject
        {
            ["type"] = "user",
            ["timestamp"] = new DateTimeOffset(2026, 10, 29, 0, 0, second, TimeSpan.Zero).ToString("O"),
            ["message"] = new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = id, ["content"] = text }),
            },
        }.ToJsonString();
        var room = app.Room("sub-history", ChatApp.User("q", 0), Agent("fg", "Explore", "find files", 1),
            Result("fg", "[Subagent hand-back] x. The report follows:\n  찾은 파일 둘\nagentId: a1\n<usage>u</usage>", 2),
            Agent("bg", "Plan", "plan it", 3), Result("bg", "Async agent launched successfully.\nagentId: a2", 4), ChatApp.Conductor("기다려요", 5),
            ChatApp.User("<task-notification>\n<tool-use-id>bg</tool-use-id>\n<summary>Agent \"plan it\" waiting</summary>\n<note>interim</note>\n<result>계획 &amp; 메모</result>\n</task-notification>", 6),
            ChatApp.User("<task-notification>\n<tool-use-id>sh</tool-use-id>\n<summary>빌드 끝</summary>\n</task-notification>", 7));
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        await page.WaitForAsync("document.querySelectorAll('#chat .msg.subagent').length === 2", "기록의 서브에이전트 말풍선 둘", ChatPage.TurnWait);
        Assert.Equal("Explore|find files|찾은 파일 둘", await page.EvalAsync<string>(
            "(() => { const m = document.querySelectorAll('#chat .msg.subagent')[0]; return [m.querySelector('.who b').textContent, m.querySelector('.who .detail').textContent, m.querySelector('.body').textContent.trim()].join('|'); })()"));
        Assert.Equal("Plan|계획 & 메모|1", await page.EvalAsync<string>(
            "(() => { const m = document.querySelectorAll('#chat .msg.subagent')[1]; return [m.querySelector('.who b').textContent, m.querySelector('.body').textContent.trim(), m.classList.contains('interim') ? 1 : 0].join('|'); })()"));
        Assert.Equal(1, await page.EvalAsync<int>("[...document.querySelectorAll('#chat .system .body')].filter(b => b.textContent.includes('빌드 끝')).length"));
        Assert.Equal(0, await page.EvalAsync<int>("[...document.querySelectorAll('#chat')].filter(c => c.textContent.includes('hand-back') || c.textContent.includes('Async agent')).length"));
        page.AssertNoErrors();
    }

    /// <summary>
    /// 새 방 열기 카드: 지휘자 값이 미리 채워지고(읽기 방이라 단계는 읽기로 낮춤 + 안내), 더 높은 단계를 고르면 경고 줄,
    /// 제목 · 단계를 고쳐 허용하면 고친 값이 지휘자 도구 입력으로 간다.
    /// </summary>
    [Fact]
    public async Task RoomOpenCard_PrefilledEditableAllow()
    {
        if (!browser.Available) return;
        var room = app.Room("room-open-card", ChatApp.User("q", 0), ChatApp.Conductor("a", 1));
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        await page.SendAsync("roomopen please");
        await page.WaitForAsync("!!document.querySelector('#live .room-card')", "새 방 열기 카드", ChatPage.TurnWait);
        const string fields = "[...document.querySelectorAll('#live .room-card select, #live .room-card input:not(.reason), #live .room-card textarea')].map(e => e.value).join('|')";
        Assert.Equal("ws|read|opus|handoff|carry on", await page.EvalAsync<string>(fields));
        Assert.Contains("낮춰", await page.EvalAsync<string>("document.querySelector('#live .room-card .warn-line').textContent"));
        const string levelWarn = "document.querySelectorAll('#live .room-card .level-warn:not([hidden])').length";
        Assert.Equal(0, await page.EvalAsync<int>(levelWarn));
        // 첫 말 크기 표시 · 다른 작업 폴더 경고 (같은 폴더면 없음)
        Assert.StartsWith("8자 · 1줄", await page.EvalAsync<string>("document.querySelector('#live .room-card .prompt-size').textContent"));
        Assert.Equal(0, await page.EvalAsync<int>("document.querySelectorAll('#live .room-card .ws-warn:not([hidden])').length"));
        await page.EvalAsync("(() => { const s = document.querySelectorAll('#live .room-card select')[1]; s.value = 'app'; s.dispatchEvent(new Event('change')); " +
            "document.querySelector('#live .room-card input:not(.reason)').value = '바꾼 제목'; })()");
        Assert.Equal(1, await page.EvalAsync<int>(levelWarn));
        await page.EvalAsync("[...document.querySelectorAll('#live .room-card button')].find(b => b.textContent === '허용').click()");
        await page.WaitForAsync("[...document.querySelectorAll('#live .live-line')].some(l => l.textContent.includes('ALLOWED'))", "고친 값으로 허용", ChatPage.TurnWait);
        var allowed = await page.EvalAsync<string>("[...document.querySelectorAll('#live .live-line')].find(l => l.textContent.includes('ALLOWED')).textContent");
        Assert.Contains("\"level\":\"app\"", allowed);
        Assert.Contains("바꾼 제목", allowed);
        page.AssertNoErrors();
    }

    /// <summary>여는 방 기록의 "새 방" 줄: 글 옆 [열기] 링크가 새 방으로 — 휴지통에 간 방이면 링크 없이.</summary>
    [Fact]
    public async Task RoomOpenedNote_LinksToNewRoom()
    {
        if (!browser.Available) return;
        var room = app.Room("room-open-note", ChatApp.User("q", 0), ChatApp.Conductor("a", 1));
        var opened = app.Store.Create("ws", PermissionLevel.Read, "opus", "열린 방");
        var hub = app.Services.GetRequiredService<RoomHub>();
        hub.NoteRoomOpened(room.Id, opened.Id, "열린 방");
        await using var page = await browser.OpenAsync(app.RoomUrl(room));
        await page.WaitForAsync("!!document.querySelector('#chat .system.note .note-room')", "새 방 줄 링크", ChatPage.TurnWait);
        Assert.Equal("/Room/" + opened.Id, await page.EvalAsync<string>("document.querySelector('#chat .system.note .note-room').getAttribute('href')"));
        Assert.Contains("새 방 '열린 방'을 열었습니다", await page.EvalAsync<string>("document.querySelector('#chat .system.note').textContent"));
        page.AssertNoErrors();
    }
}
