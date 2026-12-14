using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HB.Chat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HB.Chat.Tests;

/// <summary>변경 탭 diff 줄 나누기 · 줄 번호 · 줄 코멘트 저장소.</summary>
public sealed class DiffCommentsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-diffc-" + Guid.NewGuid().ToString("N")[..8]);
    private const string Room = "abc123def456";

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private const string TwoHunks = """
        diff --git a/f.txt b/f.txt
        index 1111111..2222222 100644
        --- a/f.txt
        +++ b/f.txt
        @@ -1,3 +1,3 @@
         one
        -two
        +TWO
         three
        @@ -10,2 +10,3 @@ ctx
         ten
        +---- 내용이 대시로 시작
        --- 지운 줄도 대시로
        \ No newline at end of file

        """;

    [Fact]
    public void Parse_NumbersLinesAcrossHunks_AndKeepsDashContentAsAddDel()
    {
        var lines = DiffLines.Parse(TwoHunks.Replace("\r\n", "\n"), untracked: false);
        Assert.All(lines.Take(4), l => Assert.Equal(DiffKind.Meta, l.Kind));
        Assert.Equal(DiffKind.Hunk, lines[4].Kind);
        Assert.Equal((DiffKind.Ctx, 1, 1), (lines[5].Kind, lines[5].Old!.Value, lines[5].New!.Value));
        Assert.Equal((DiffKind.Del, (int?)2, (int?)null), (lines[6].Kind, lines[6].Old, lines[6].New));
        Assert.Equal((DiffKind.Add, (int?)null, (int?)2), (lines[7].Kind, lines[7].Old, lines[7].New));
        Assert.Equal((3, 3), (lines[8].Old!.Value, lines[8].New!.Value));
        Assert.Equal((10, 10), (lines[10].Old!.Value, lines[10].New!.Value)); // 두 번째 hunk 머리에서 다시 셈
        Assert.Equal((DiffKind.Add, (int?)11), (lines[11].Kind, lines[11].New)); // '+----'는 머리줄이 아니라 더한 줄
        Assert.Equal((DiffKind.Del, (int?)11), (lines[12].Kind, lines[12].Old)); // '----'도 지운 줄
        Assert.Equal(DiffKind.Note, lines[13].Kind);
        Assert.False(lines[13].Anchored);
        Assert.Equal(DiffKind.None, lines[^1].Kind); // 끝 줄바꿈 뒤 빈 줄
        Assert.Equal(Enumerable.Range(0, lines.Count), lines.Select(l => l.Row));
    }

    [Fact]
    public void Parse_Untracked_CountsFromOne()
    {
        var lines = DiffLines.Parse("+a\n+---\n+c", untracked: true);
        Assert.Equal([1, 2, 3], lines.Select(l => l.New!.Value));
        Assert.All(lines, l => Assert.Equal(DiffKind.Add, l.Kind));

        // 줄바꿈으로 끝난 파일: 끝의 '+' 하나는 없는 줄 (빈 줄이 정말 있으면 그 줄은 센다)
        var ended = DiffLines.Parse("+a\n+\n+", untracked: true);
        Assert.Equal([DiffKind.Add, DiffKind.Add, DiffKind.None], ended.Select(l => l.Kind));
        Assert.Equal((int?)2, ended[1].New);
    }

    [Fact]
    public void Parse_SecondFileHeader_IsMetaAgain()
    {
        var text = "diff --git a/o b/o\n--- a/o\n+++ /dev/null\n@@ -1 +0,0 @@\n-x\ndiff --git a/n b/n\n--- /dev/null\n+++ b/n\n@@ -0,0 +1 @@\n+x";
        var lines = DiffLines.Parse(text, untracked: false);
        Assert.Equal([DiffKind.Meta, DiffKind.Meta, DiffKind.Meta], lines.Skip(5).Take(3).Select(l => l.Kind));
        Assert.Equal((DiffKind.Add, (int?)1), (lines[^1].Kind, lines[^1].New));
    }

    [Fact]
    public void Store_AddRemove_TokenRowAndLimits()
    {
        var store = new DiffComments(() => _dir);
        var text = TwoHunks.Replace("\r\n", "\n");
        var token = DiffLines.Token(text);

        var (error, c) = store.Add(Room, "f.txt", text, false, token, 7, "  대문자로 바꾼 까닭?  ");
        Assert.Null(error);
        Assert.Equal(("f.txt", (int?)null, (int?)2, "+TWO", "대문자로 바꾼 까닭?"), (c!.Path, c.OldLine, c.NewLine, c.Line, c.Text));
        Assert.Single(new DiffComments(() => _dir).All(Room)); // 파일에 남는다

        Assert.Contains("바뀌었습니다", store.Add(Room, "f.txt", text + "x", false, token, 7, "a").Error); // 화면이 옛 diff
        Assert.Contains("달 수 없는", store.Add(Room, "f.txt", text, false, token, 4, "a").Error); // hunk 머리
        Assert.Contains("달 수 없는", store.Add(Room, "f.txt", text, false, token, 999, "a").Error);
        Assert.Contains("비었", store.Add(Room, "f.txt", text, false, token, 5, "  ").Error);
        Assert.Contains("너무 깁니다", store.Add(Room, "f.txt", text, false, token, 5, new string('a', DiffComments.MaxText + 1)).Error);

        Assert.Null(store.Remove(Room, c.Id));
        Assert.Empty(store.All(Room));
        Assert.False(File.Exists(Path.Combine(_dir, "diff-comments", Room + ".json"))); // 다 지우면 파일도
    }

    [Fact]
    public void Store_CapsPerRoom_AndDeleteRemovesFile()
    {
        var store = new DiffComments(() => _dir);
        var text = "+a";
        var token = DiffLines.Token(text);
        for (var i = 0; i < DiffComments.MaxPerRoom; i++) Assert.Null(store.Add(Room, "n.txt", text, true, token, 0, "c" + i).Error);
        Assert.Contains("찼습니다", store.Add(Room, "n.txt", text, true, token, 0, "넘침").Error);
        store.Delete(Room);
        Assert.Empty(store.All(Room));
    }

    /// <summary>파일을 읽지 못하면 더하기 · 지우기가 덮어쓰지 않는다, 빈 · 깨진 항목은 뺀다, 종류는 이름으로 저장.</summary>
    [Fact]
    public void Store_UnreadableFileIsNotOverwritten_NullEntriesSkipped_KindByName()
    {
        var store = new DiffComments(() => _dir);
        var file = Path.Combine(_dir, "diff-comments", Room + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "[{\"id\":\"x\""); // 깨진 JSON
        var text = "+a";
        Assert.Contains("읽지 못해", store.Add(Room, "n.txt", text, true, DiffLines.Token(text), 0, "c").Error);
        Assert.Contains("읽지 못해", store.Remove(Room, "x"));
        Assert.Equal("[{\"id\":\"x\"", File.ReadAllText(file));

        File.WriteAllText(file, "[null,{}]");
        Assert.Empty(store.All(Room));
        Assert.Null(store.Add(Room, "n.txt", text, true, DiffLines.Token(text), 0, "c").Error);
        Assert.Contains("\"kind\":\"Add\"", File.ReadAllText(file));
        Assert.Single(store.All(Room));
    }
}

/// <summary>실제 앱: diff 화면의 줄 정보 · 코멘트 달기 · 지우기 · 방 완전 삭제 때 파일 지움.</summary>
public sealed class DiffCommentPageTests(ChatApp app) : IClassFixture<ChatApp>
{
    [Fact]
    public async Task DiffComment_PostRenderDeleteAndPurge()
    {
        var ws = Path.Combine(app.Dir, "ws");
        TestGit.Init(ws);
        File.WriteAllText(Path.Combine(ws, "f.txt"), "a\n--x\n");
        TestGit.Run(ws, "add", "f.txt");
        TestGit.Run(ws, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "first");
        File.WriteAllText(Path.Combine(ws, "f.txt"), "a\nb\n");
        var room = app.Room("줄 코멘트");

        using var client = new HttpClient(new HttpClientHandler()) { BaseAddress = app.BaseAddress };
        var token = Regex.Match(await client.GetStringAsync($"/Room/{room.Id}"), "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;
        var diff = WebUtility.HtmlDecode(await client.GetStringAsync($"/Room/{room.Id}?handler=ChangeDiff&path=f.txt"));
        Assert.Matches("<span class=\"del\" data-row=\"\\d+\">.*?--x</span>", diff); // '---x'는 머리줄이 아니라 지운 줄
        var row = Regex.Match(diff, "<span class=\"add\" data-row=\"(\\d+)\"><span class=\"dc\"[^>]*></span><span class=\"ln\"></span><span class=\"ln\">2</span>\\+b</span>").Groups[1].Value;
        Assert.NotEmpty(row);
        var diffToken = Regex.Match(diff, "data-token=\"([0-9a-f]{64})\"").Groups[1].Value;

        async Task<HttpResponseMessage> Post(string handler, params (string, string)[] form)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"/Room/{room.Id}?handler={handler}")
            {
                Content = new FormUrlEncodedContent([new("__RequestVerificationToken", token), .. form.Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2))]),
            };
            req.Headers.Add("Origin", app.BaseAddress.GetLeftPart(UriPartial.Authority));
            return await client.SendAsync(req);
        }

        var stale = await Post("DiffComment", ("path", "f.txt"), ("token", new string('0', 64)), ("row", row), ("text", "옛 diff"));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Contains("바뀌었습니다", await stale.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await Post("DiffComment", ("path", "../x"), ("token", diffToken), ("row", row), ("text", "a"))).StatusCode);

        var ok = await Post("DiffComment", ("path", "f.txt"), ("token", diffToken), ("row", row), ("text", "b가 왜?"));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var id = JsonNode.Parse(await ok.Content.ReadAsStringAsync())!["id"]!.GetValue<string>();

        // 다시 받으면 data-comments에 실려 온다
        var raw = await client.GetStringAsync($"/Room/{room.Id}?handler=ChangeDiff&path=f.txt"); // 속성 안 따옴표는 인코딩된 채로 잘라 낸 뒤 푼다
        Assert.Contains("b가 왜?", raw); // 한글은 &#x…;로 늘리지 않는다
        var comments = JsonNode.Parse(WebUtility.HtmlDecode(Regex.Match(raw, "data-comments=\"([^\"]*)\"").Groups[1].Value))!.AsArray();
        Assert.Equal(("b가 왜?", "+b", 2), (comments[0]!["text"]!.GetValue<string>(), comments[0]!["line"]!.GetValue<string>(), comments[0]!["newLine"]!.GetValue<int>()));

        // 되돌려 변경 목록에서 빠지면 목록 아래 "목록에 없는 파일" 묶음에 실려 온다 (지울 길)
        File.WriteAllText(Path.Combine(ws, "f.txt"), "a\n--x\n");
        var list = await client.GetStringAsync($"/Room/{room.Id}?handler=Changes");
        Assert.Contains("id=\"changes-orphans\"", list);
        Assert.Contains("b가 왜?", WebUtility.HtmlDecode(Regex.Match(list, "id=\"changes-orphans\" data-comments=\"([^\"]*)\"").Groups[1].Value));
        File.WriteAllText(Path.Combine(ws, "f.txt"), "a\nb\n");
        Assert.DoesNotContain("changes-orphans", await client.GetStringAsync($"/Room/{room.Id}?handler=Changes"));

        Assert.Equal(HttpStatusCode.OK, (await Post("DiffCommentDelete", ("commentId", id))).StatusCode);
        Assert.Empty(app.Services.GetRequiredService<DiffComments>().All(room.Id));

        // 방을 완전히 지우면 코멘트 파일도
        Assert.Equal(HttpStatusCode.OK, (await Post("DiffComment", ("path", "f.txt"), ("token", diffToken), ("row", row), ("text", "남김"))).StatusCode);
        var data = app.Services.GetRequiredService<IOptions<ChatOptions>>().Value.DataFolder;
        var file = Path.Combine(data, "diff-comments", room.Id + ".json");
        Assert.True(File.Exists(file), file);
        app.Store.Update(room.Id, r => r with { DeletedAt = DateTimeOffset.Now });
        Assert.Equal([room.Id], Trash.DeleteNow(app.Store, data, [room.Id]));
        Assert.False(File.Exists(file));
    }
}

/// <summary>화면: 줄 코멘트 달기 → 입력창에 넣기 형식 → 파일이 바뀐 뒤 다시 받으면 "이전 변경 내용"으로 (넣기 단추 없음). 브라우저가 없으면 건너뜀.</summary>
public sealed class DiffCommentScriptTests(ChatApp app, ChatBrowser browser) : IClassFixture<ChatApp>, IClassFixture<ChatBrowser>
{
    [Fact]
    public async Task Comment_InsertFormat_AndStaleAfterRefresh()
    {
        if (!browser.Available) return;
        var ws = Path.Combine(app.Dir, "ws");
        TestGit.Init(ws);
        File.WriteAllText(Path.Combine(ws, "f.txt"), "a\nb\n");
        TestGit.Run(ws, "add", "f.txt");
        TestGit.Run(ws, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "first");
        File.WriteAllText(Path.Combine(ws, "f.txt"), "a\nB\n");
        var room = app.Room("줄 코멘트 화면");
        await using var page = await browser.OpenAsync(app.RoomUrl(room));

        await page.EvalAsync("document.querySelector('#text').value = '먼저 쓴 글  '");
        await page.EvalAsync("document.querySelector('#side-toggle').click(); document.querySelector('#side-tab-changes').click()");
        await page.WaitForAsync("!!document.querySelector('[data-change=\"f.txt\"]')", "변경 목록");
        await page.EvalAsync("document.querySelector('[data-change=\"f.txt\"]').click()");
        await page.WaitForAsync("!!document.querySelector('#changes-body pre.diff span.add[data-row]')", "diff");
        await page.EvalAsync("document.querySelector('#changes-body pre.diff span.add[data-row] .dc').click()");
        await page.EvalAsync("document.querySelector('.diff-form textarea').value = '대문자 까닭?'; document.querySelector('.diff-form .btn.primary').click()");
        await page.WaitForAsync("!!document.querySelector('pre.diff .diff-card')", "저장된 코멘트 카드");
        await page.EvalAsync("[...document.querySelectorAll('.diff-card button')].find(b => b.textContent === '입력창에 넣기').click()");
        Assert.Equal("먼저 쓴 글\n\nf.txt:2\n> +B\n대문자 까닭?", await page.EvalAsync<string>("document.querySelector('#text').value"));

        // 파일이 바뀐 뒤 다시 받기 → 이전 변경 내용 (넣기 단추 없음)
        File.WriteAllText(Path.Combine(ws, "f.txt"), "a\nBB\n");
        await page.EvalAsync("document.querySelector('#changes-refresh').click()");
        await page.WaitForAsync("!!document.querySelector('.diff-stale .diff-card')", "이전 변경 묶음");
        Assert.Equal(0, await page.EvalAsync<int>("document.querySelectorAll('pre.diff .diff-card').length"));
        Assert.False(await page.EvalAsync<bool>("[...document.querySelectorAll('.diff-stale button')].some(b => b.textContent === '입력창에 넣기')"));

        // 쓰던 폼 글은 다시 받기 뒤 같은 줄에 되살린다 (문맥 줄 ' a'는 그대로 있음)
        await page.EvalAsync("[...document.querySelectorAll('#changes-body pre.diff [data-row]')].find(r => r.lastChild.textContent === ' a').querySelector('.dc').click()");
        await page.EvalAsync("document.querySelector('.diff-form textarea').value = '쓰던 글'");
        File.WriteAllText(Path.Combine(ws, "f.txt"), "a\nBBB\n");
        await page.EvalAsync("document.querySelector('#changes-refresh').click()");
        await page.WaitForAsync("document.querySelector('.diff-form textarea')?.value === '쓰던 글'", "되살린 폼");
        Assert.Equal(" a", await page.EvalAsync<string>("document.querySelector('.diff-form').dataset.line"));
        page.AssertNoErrors();
    }
}
