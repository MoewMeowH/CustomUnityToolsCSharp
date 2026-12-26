using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HB.Chat;
using HB.Orchestration.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using static HB.Chat.Tests.ReactScreenTests;

namespace HB.Chat.Tests;

/// <summary>기록 줄 · 호출 기록 만들기 (대화 JSON · 화면 시험이 같이 쓴다).</summary>
internal static class ChatLines
{
    public static string Agent(string id, string type, string desc, int second) =>
        ChatApp.Tool("Agent", new JsonObject { ["subagent_type"] = type, ["description"] = desc, ["prompt"] = "p" }, second).Replace($"\"id\":\"t{second}\"", $"\"id\":\"{id}\"");

    public static string Result(string id, string text, int second, JsonObject? extra = null, bool error = false)
    {
        var line = JsonNode.Parse(ChatApp.User("", second))!.AsObject();
        line["message"]!["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = id, ["content"] = text, ["is_error"] = error });
        if (extra is not null) line["toolUseResult"] = extra;
        return line.ToJsonString();
    }

    public static string Ask(string question, int second) =>
        ChatApp.Tool("AskUserQuestion", new JsonObject { ["questions"] = new JsonArray(new JsonObject { ["question"] = question, ["header"] = "h" }) }, second);

    public static JsonObject Answers(string question, string answer) => new()
    {
        ["questions"] = new JsonArray(new JsonObject { ["question"] = question, ["header"] = "h" }), ["answers"] = new JsonObject { [question] = answer },
    };

    public static Task RunRecordAsync(ChatApp app, string runId, string response, DateTimeOffset at) => CallLog.AppendAsync(new CallRecord
    {
        Id = "c-" + runId, Timestamp = at, Tool = "run_mode", Mode = "review_main", Model = "gpt-6.1-sol", Agent = "codex_cli_sol",
        Prompt = "p", RunId = runId, Step = 1, Success = true, Response = response, Reason = "r", ElapsedMs = 100,
    }, Path.Combine(app.Dir, "calls.jsonl"));

    public static void Note(ChatApp app, Room room, string text) =>
        new ApprovalLog(() => app.Services.GetRequiredService<IOptions<ChatOptions>>().Value.DataFolder).Note(room.Id, RoomNotes.BackgroundTool, text);

    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    /// <summary>지휘자가 file_show로 작업 폴더의 파일들을 보인 것 — 사본 · 기록 줄 · 알림까지 도구와 같은 길.</summary>
    public static ShownView Show(ChatApp app, Room room, string? note, params string[] names) => Show(app, room, note, [.. names.Select(n => (n, Png))]);

    public static ShownView ShowText(ChatApp app, Room room, string? note, params (string Name, string Text)[] files) =>
        Show(app, room, note, [.. files.Select(f => (f.Name, Encoding.UTF8.GetBytes(f.Text)))]);

    private static ShownView Show(ChatApp app, Room room, string? note, (string Name, byte[] Bytes)[] put)
    {
        var ws = Path.Combine(app.Dir, "ws");
        foreach (var (name, bytes) in put) File.WriteAllBytes(Path.Combine(ws, name), bytes);
        string[] names = [.. put.Select(p => p.Name)];
        var data = app.Services.GetRequiredService<IOptions<ChatOptions>>().Value.DataFolder;
        var (files, error) = ShownFiles.Check(names, note, ws, room.SessionId, data);
        Assert.Null(error);
        var view = ShownFiles.View(data, room.Id, ShownFiles.Save(data, room.Id, files, note, DateTimeOffset.Now));
        app.Services.GetRequiredService<RoomHub>().FilesShown(room.Id, view);
        return view;
    }
}

/// <summary>대화 칸이 쓰는 JSON 주소.</summary>
public sealed class ReactChatApiTests(ChatApp app) : IClassFixture<ChatApp>
{
    private async Task<JsonNode> GetAsync(string path)
    {
        using var client = new HttpClient { BaseAddress = app.BaseAddress };
        var res = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.True(res.Headers.CacheControl!.NoStore, path);
        return JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
    }

    private Task<JsonNode> MessagesAsync(Room room, string query = "") => GetAsync($"/Room/{room.Id}?handler=MessagesJson{query}");
    private static string[] Kinds(JsonNode list) => [.. list.AsArray().Select(m => (string)m!["kind"]!)];

    /// <summary>방 안 찾기: 최근 것부터 상한까지. 질문 카드 답은 바로 뒤 말의 줄과 말풍선 이름을, 뒤에 말이 없으면 이름만 준다.</summary>
    [Fact]
    public async Task Find_NewestFirst_AnswersAndCap()
    {
        var room = app.Room("안에서 찾기", ChatApp.User("Mango 하나", 0), ChatApp.Conductor("No response requested.", 1), ChatLines.Ask("mango?", 2),
            ChatLines.Result("t2", "ok", 3, ChatLines.Answers("mango?", "네")), ChatApp.Conductor("다른 말", 4), ChatLines.Ask("또?", 5), ChatLines.Result("t5", "ok", 6, ChatLines.Answers("또?", "MANGO")));
        Task<JsonNode> Find(string q, Room? r = null) => GetAsync($"/Room/{(r ?? room).Id}?handler=FindJson&q={Uri.EscapeDataString(q)}");
        var found = await Find(" mango ");
        var hits = found["hits"]!.AsArray().Select(h => h!).ToList();
        Assert.Equal(["또? → MANGO", "mango? → 네", "Mango 하나"], hits.Select(h => (string)h["snippet"]!));
        var shown = await MessagesAsync(room);
        Assert.Contains((string)hits[0]["key"]!, shown["trailing"]!.AsArray().Select(m => (string)m!["key"]!));
        Assert.Null(hits[0]["line"]);
        var after = shown["items"]!.AsArray().Select(m => m!).Last(m => (string)m["kind"]! == "conductor");
        Assert.Equal((int)after["line"]!, (int)hits[1]["line"]!);
        Assert.Contains((string)hits[1]["key"]!, shown["items"]!.AsArray().Select(m => (string)m!["key"]!));
        Assert.Null(hits[2]["key"]);
        Assert.Empty((await Find("No response"))["hits"]!.AsArray()); // 중지된 턴의 자리표시
        Assert.Empty((await Find(" "))["hits"]!.AsArray());
        var many = await Find("포도", app.Room("많은 말", [.. Enumerable.Range(0, 205).Select(i => ChatApp.User($"포도 {i}", i))]));
        Assert.Equal((200, 205, 200), (many["hits"]!.AsArray().Count, (int)many["total"]!, (int)many["max"]!));
        Assert.Equal("포도 204", (string)many["hits"]![0]!["snippet"]!);
        using var client = new HttpClient { BaseAddress = app.BaseAddress };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/Room/{room.Id}?handler=FindJson&q={new string('a', 101)}")).StatusCode);
    }

    /// <summary>갖가지 줄이 든 방: 줄마다 말풍선 하나씩, 정해 둔 차례로 (도구 칩은 모아서 거절 · 서브에이전트 뒤에).</summary>
    [Fact]
    public async Task Messages_KindsAndOrder()
    {
        var room = app.Room("갖가지", ChatApp.User("q", 0), ChatApp.Tool("Read", new() { ["file_path"] = "a.txt" }, 1), ChatApp.Conductor("답 **굵게**", 2),
            ChatLines.Ask("어느 쪽?", 3), ChatLines.Result("t3", "ok", 4, ChatLines.Answers("어느 쪽?", "파랑")), ChatApp.Conductor("파랑으로", 5),
            ChatLines.Ask("또?", 6), ChatLines.Result("t6", "답하지 않음", 7, error: true),
            ChatLines.Agent("fg", "Explore", "find files", 8), ChatLines.Result("fg", "[Subagent hand-back] x. The report follows:\n  찾은 파일 둘\nagentId: a1\n<usage>u</usage>", 9),
            ChatApp.Tool("Read", new() { ["file_path"] = "b.txt" }, 10), ChatApp.Conductor("No response requested.", 11), ChatApp.User("끝 말", 12));
        ChatLines.Note(app, room, "맨 뒤 줄");
        var page = await MessagesAsync(room);
        var all = page["items"]!.AsArray().Concat(page["trailing"]!.AsArray()).Select(n => n!).ToList();
        Assert.Equal(["user", "conductor", "answer", "conductor", "declined", "subagent", "tools", "stopped", "user", "note"], all.Select(m => (string)m["kind"]!));
        Assert.Equal(all.Count, all.Select(m => (string)m["key"]!).Distinct().Count()); // 화면은 key로 앞 말풍선을 알아본다

        var said = all.First(m => (string)m["kind"]! == "conductor");
        Assert.Contains("<strong>굵게</strong>", (string)said["html"]!);
        Assert.Contains("a.txt", (string)said["chips"]![0]!["label"]!);
        Assert.Equal("파랑", (string)all.First(m => (string)m["kind"]! == "answer")["answers"]![0]!["answer"]!);
        var sub = all.First(m => (string)m["kind"]! == "subagent");
        Assert.Equal(("Explore", "find files"), ((string)sub["who"]!["name"]!, (string)sub["detail"]!));
        Assert.Equal(["note"], Kinds(page["trailing"]!));
    }

    /// <summary>보여 준 파일: 대화 줄 하나로, 그림만 화면에 그리는 형식으로 주고 나머지(SVG · HTML 포함)는 원래 이름으로 내려받는다. 다른 방에서는 못 연다.</summary>
    [Fact]
    public async Task ShownFiles_InChatAndServed()
    {
        var room = app.Room("파일", ChatApp.User("q", 0), ChatApp.Conductor("a", 1));
        string[] names = ["그림.PNG", "벡터.svg", "쪽.html", "이름이 아주 긴 파일 " + new string('가', 150) + ".zip"];
        var shown = ChatLines.Show(app, room, "시안 넷", names);
        var line = Assert.Single((await MessagesAsync(room))["trailing"]!.AsArray())!;
        Assert.Equal(("files", "files:" + shown.Id, "시안 넷"), ((string)line["kind"]!, (string)line["key"]!, (string)line["text"]!));
        var files = line["files"]!.AsArray().Select(f => f!).ToList();
        Assert.Equal(names, files.Select(f => (string)f["name"]!));
        Assert.Equal([true, false, false, false], files.Select(f => (bool)f["image"]!));
        using var client = new HttpClient { BaseAddress = app.BaseAddress };
        foreach (var (file, i) in files.Select((f, i) => (f, i)))
        {
            var res = await client.GetAsync((string)file["url"]!);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal("nosniff", res.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Equal(i == 0 ? "image/png" : "application/octet-stream", res.Content.Headers.ContentType!.MediaType);
            Assert.Equal(i == 0 ? null : names[i], res.Content.Headers.ContentDisposition?.FileNameStar);
            Assert.Equal((long)file["bytes"]!, (await res.Content.ReadAsByteArrayAsync()).Length);
        }
        var other = app.Room("다른 방", ChatApp.User("q", 0));
        foreach (var bad in new[] { $"/Room/{other.Id}?handler=Shown&batch={shown.Id}&file=0", $"/Room/{room.Id}?handler=Shown&batch={shown.Id}&file=4", $"/Room/{room.Id}?handler=Shown&batch=..&file=0" })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(bad)).StatusCode);
        // 사본이 지워지면 이름만 남는다
        File.Delete(Path.Combine(ShownFiles.Folder(Path.Combine(app.Dir, "data"), room.Id), shown.Id, "1"));
        Assert.Null((await MessagesAsync(room))["trailing"]![0]!["files"]![1]!["url"]);
        Assert.Contains("그림.PNG", await client.GetStringAsync($"/Room/{room.Id}?handler=Export"));
    }

    /// <summary>보여 준 문서의 글: 종류마다 맞는 모양으로, 문서가 아닌 것 · 다른 방 · 지워진 사본은 404. 읽지 못하면 까닭을 준다.</summary>
    [Fact]
    public async Task ShownDocs_ServedByKind()
    {
        var room = app.Room("문서", ChatApp.User("q", 0));
        var shown = ChatLines.ShowText(app, room, null, ("계획서.md", "# 제목\n\n<b>글</b>"), ("메모.txt", "<b>첫 줄</b>\n둘째"), ("표.csv", "이름,값\n가,1"), ("쪽.html", "<b>x</b>"), ("깨진.docx", "x"));
        var files = (await MessagesAsync(room))["trailing"]![0]!["files"]!.AsArray().Select(f => (string?)f!["doc"]).ToList();
        Assert.Equal(shown.Files.Select(f => f.Doc), files);
        Assert.Equal([true, true, true, false, true], files.Select(f => f is not null));
        var md = await GetAsync(files[0]!);
        Assert.Contains(">제목</h1>", (string)md["html"]!);
        Assert.DoesNotContain("<b>", (string)md["html"]!);
        Assert.Equal("<b>첫 줄</b>\n둘째", (string?)(await GetAsync(files[1]!))["text"]); // 화면이 글자 그대로 넣는다
        Assert.Contains("<td>가</td>", (string)(await GetAsync(files[2]!))["html"]!);
        Assert.Contains("워드 문서로 열지 못했어요", (string)(await GetAsync(files[4]!))["why"]!);

        using var client = new HttpClient { BaseAddress = app.BaseAddress };
        var other = app.Room("다른 방", ChatApp.User("q", 0));
        foreach (var bad in new[] { files[0]!.Replace(room.Id, other.Id), files[0]!.Replace("file=0", "file=3"), files[0]!.Replace("file=0", "file=9") })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(bad)).StatusCode);
        File.Delete(Path.Combine(ShownFiles.Folder(Path.Combine(app.Dir, "data"), room.Id), shown.Id, "0"));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(files[0]!)).StatusCode);
        Assert.Null((await MessagesAsync(room))["trailing"]![0]!["files"]![0]!["doc"]);
    }

    /// <summary>Head는 이모지 가운데를 자르지 않고, Codex 방의 중지 표시는 흐르던 글에 없으니 뺀다 (보이는 글에는 남는다).</summary>
    [Fact]
    public async Task Messages_Head_WholeEmoji_WithoutCodexStoppedMark()
    {
        var emoji = await MessagesAsync(app.Room("이모지", ChatApp.User(new string('a', 79) + "😀끝", 0)));
        Assert.Equal(new string('a', 79), (string)emoji["items"]![0]!["head"]!);

        var room = app.Store.Create("ws", PermissionLevel.Read, "", "코덱스", shape: r => r with { Engine = RoomEngines.Codex });
        var log = new CodexChatLog(() => app.Services.GetRequiredService<IOptions<ChatOptions>>().Value.DataFolder);
        Assert.Null(log.Append(room.SessionId, CodexChatLog.User, "q"));
        Assert.Null(log.Append(room.SessionId, CodexChatLog.Partial, "쓰던 글"));
        var said = (await MessagesAsync(room))["items"]!.AsArray()[^1]!;
        Assert.Equal(("쓰던 글", 4), ((string)said["head"]!, (int)said["chars"]!));
        Assert.Contains("(중지됨)", (string)said["html"]!);
    }

    [Fact]
    public async Task Messages_BeforeAfterReset_NotFound()
    {
        var room = app.Room("쪽", [.. Enumerable.Range(0, 120).Select(i => i % 2 == 0 ? ChatApp.User($"u{i}", i) : ChatApp.Conductor($"c{i}", i))]);
        ChatLines.Note(app, room, "뒤");
        var last = await MessagesAsync(room);
        Assert.Equal((RoomList.PageSize, true, false), (last["items"]!.AsArray().Count, (bool)last["hasMore"]!, (bool)last["reset"]!));
        var first = (int)last["items"]![0]!["line"]!;
        var before = await MessagesAsync(room, $"&before={first}");
        Assert.Equal(first - 1, (int)before["items"]!.AsArray()[^1]!["line"]!);
        Assert.Empty(before["trailing"]!.AsArray()); // 앞 쪽에는 맨 뒤 줄이 없다
        var end = (int)last["lastLine"]!;
        var after = await MessagesAsync(room, $"&after={end - 2}");
        Assert.Equal([end - 1, end], after["items"]!.AsArray().Select(m => (int)m!["line"]!));
        Assert.Single(after["trailing"]!.AsArray());
        Assert.True((bool)(await MessagesAsync(room, "&after=5"))["reset"]!); // 새 말이 한 쪽을 넘으면 통째로

        using var client = new HttpClient { BaseAddress = app.BaseAddress };
        foreach (var handler in new[] { "MessagesJson", "RunsJson&after=0", "ChatJson" })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/Room/000000000000?handler={handler}")).StatusCode);
    }

    /// <summary>기록을 못 읽으면 빈 대화가 아니라 오류로 답한다 — 화면이 보던 말을 지우지 않게.</summary>
    [Fact]
    public async Task Messages_UnreadableRecord_Is503WithReason()
    {
        var room = app.Room("잠김", ChatApp.User("q", 0));
        using var client = new HttpClient { BaseAddress = app.BaseAddress };
        using (new FileStream(app.TranscriptPath(room.SessionId), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var res = await client.GetAsync($"/Room/{room.Id}?handler=MessagesJson");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
            Assert.StartsWith("세션 기록을 읽지 못했습니다", await res.Content.ReadAsStringAsync());
        }
        Assert.Equal(["user"], Kinds((await MessagesAsync(room))["items"]!));
    }

    [Fact]
    public async Task Chat_SwitchesFollowLevelAndTrash()
    {
        async Task<string> Switches(Room room)
        {
            var chat = await GetAsync($"/Room/{room.Id}?handler=ChatJson");
            return string.Join(",", new[] { "planNext", "askRunMode", "chrome", "peers" }.Where(k => chat[k] is not null));
        }
        var command = app.Store.Create("ws", PermissionLevel.Command, "opus", "명령");
        var full = app.Store.Create("ws", PermissionLevel.App, "opus", "앱");
        Assert.DoesNotContain("chrome", await Switches(command));
        Assert.Contains("planNext", await Switches(command));
        Assert.Contains("chrome,peers", await Switches(full));
        app.Store.Update(full.Id, r => r with { DeletedAt = DateTimeOffset.Now });
        Assert.Equal("", await Switches(full));
        Assert.InRange((int)(await GetAsync($"/Room/{full.Id}?handler=ChatJson"))["trashDays"]!, 29, 30);
    }
}

/// <summary>방 · 대화 검색 JSON (다른 시험의 방과 섞이지 않게 앱을 따로 띄운다).</summary>
public sealed class ReactSearchApiTests(ChatApp app) : IClassFixture<ChatApp>
{
    [Fact]
    public async Task Search_WordsTitlesAndCap()
    {
        var room = app.Room("사과 방", ChatApp.User("바나나 하나", 0), ChatApp.Conductor("바나나 둘", 1));
        app.Room("많음", [.. Enumerable.Range(0, RoomList.SearchMax + 5).Select(i => ChatApp.User($"포도 {i}", i))]);
        using var client = new HttpClient { BaseAddress = app.BaseAddress };
        async Task<JsonNode> Find(string q) => JsonNode.Parse(await client.GetStringAsync("/?handler=SearchJson&q=" + Uri.EscapeDataString(q)))!;
        var words = (await Find("바나나"))["hits"]!.AsArray();
        Assert.Equal([(room.Id, 2, "지휘자"), (room.Id, 1, "나")], words.Select(h => ((string)h!["roomId"]!, (int)h["line"]!, (string)h["who"]!)));
        Assert.Null(Assert.Single((await Find("사과"))["hits"]!.AsArray())!["line"]); // 방 이름
        var many = await Find("포도");
        Assert.Equal((RoomList.SearchMax, RoomList.SearchMax), (many["hits"]!.AsArray().Count, (int)many["max"]!));
        Assert.Empty((await Find(" "))["hits"]!.AsArray());
    }
}

/// <summary>대화 칸의 모양과 턴의 흐름 (실제 브라우저 + 가짜 claude).</summary>
public sealed class ReactChatTests(ChatApp app, ChatBrowser browser) : IClassFixture<ChatApp>, IClassFixture<ChatBrowser>
{
    private const string Ready = ".history .msg, .history .system, .empty";
    private RoomHub Hub => app.Services.GetRequiredService<RoomHub>();
    private Room CommandRoom(string title) => app.Store.Create("ws", PermissionLevel.Command, "opus", title);
    private Task<ChatPage> OpenAsync(Room room, string ready = Ready, int width = 1440) => browser.OpenAsync(app.NewUrl("/Room/" + room.Id), width, 900, ready);

    /// <summary>입력칸에 쓰고 보내기 단추로 보낸다.</summary>
    private static async Task SendAsync(ChatPage page, string text)
    {
        await TypeAsync(page, "#text", text);
        await ClickAsync(page, ".island-acts .btn", "보내기");
    }

    /// <summary>그 칸들의 본문 글 (진행 칸 포함, 보이는 차례).</summary>
    private static async Task<string[]> TextsAsync(ChatPage page, string selector) =>
        [.. (await page.EvalAsync($"[...document.querySelectorAll({Js(selector)})].map(e => e.textContent.trim())"))!.AsArray().Select(n => (string)n!)];

    private const string Said = ".history .msg.conductor .body";
    private static string Has(string selector, string text) => $"[...document.querySelectorAll({Js(selector)})].some(e => e.textContent.trim() === {Js(text)})";
    private static string Count(string selector, int n) => $"document.querySelectorAll({Js(selector)}).length === {n}";
    private const string TurnOver = "!document.querySelector('.island-acts .danger') && !document.querySelector('.feed-in > .msg.pending')";
    private static Task OverAsync(ChatPage page) => page.WaitForAsync(TurnOver, "턴 끝", ChatPage.TurnWait);

    private static Task KeyAsync(ChatPage page, string key, string init = "") =>
        page.EvalAsync($"document.querySelector('#text').dispatchEvent(new KeyboardEvent('keydown', {{ key: {Js(key)}, bubbles: true, cancelable: true{init} }}))");

    // ---- 보내기 ----

    [ReactFact]
    public async Task Enter_SendsOnce_NotWhileComposingOrShift_DraftKept()
    {
        var room = app.Room("엔터", ChatApp.User("q", 0));
        var other = app.Room("옆", ChatApp.User("q", 0));
        await using var page = await OpenAsync(room);
        await page.WaitForAsync("document.querySelector('.room.on')", "방 목록");
        await TypeAsync(page, "#text", "say 1");
        await KeyAsync(page, "Enter", ", isComposing: true");
        await KeyAsync(page, "Enter", ", shiftKey: true");
        await page.EvalAsync("new Promise(r => setTimeout(r, 100))");
        Assert.Equal(("say 1", false), (await page.EvalAsync<string>("document.querySelector('#text').value"), Hub.IsBusy(room.Id)));

        // 쓰던 글은 방을 옮겨도 그 방에 남는다
        await ClickAsync(page, $"[data-room=\"{other.Id}\"]");
        await page.WaitForAsync("document.querySelector('.hdr-title').textContent === '옆' && document.querySelector('#text').value === ''", "옆 방");
        await ClickAsync(page, $"[data-room=\"{room.Id}\"]");
        await page.WaitForAsync("document.querySelector('#text').value === 'say 1'", "돌아온 초안");
        await page.WaitForAsync("document.querySelector('.history .msg')", "기록");
        await KeyAsync(page, "Enter");
        await page.WaitForAsync(Has(Said, "say-1"), "답", ChatPage.TurnWait);
        await OverAsync(page);
        Assert.Equal(["q", "say 1"], await TextsAsync(page, ".msg.user .body"));
        Assert.Equal("", await page.EvalAsync<string>("document.querySelector('#text').value"));
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task Quote_GoesWithNextMessage()
    {
        var room = app.Room("인용", ChatApp.User("q", 0), ChatApp.Conductor("고를 답", 1));
        await using var page = await OpenAsync(room);
        await ClickAsync(page, ".history .msg.conductor .reply");
        await page.WaitForAsync("document.querySelector('.tag')?.textContent.includes('고를 답')", "인용 칩");
        // 보내기 전에 서버로 가는 글을 본다
        await page.EvalAsync("(() => { const real = fetch; window.fetch = (u, o) => { if (String(u).includes('handler=Send')) window.sent = o.body.get('text'); return real(u, o); }; })()");
        await SendAsync(page, "이건?");
        await page.WaitForAsync("window.sent", "보낸 글");
        Assert.Matches(@"\A> 지휘자 \(.+\):\n> 고를 답\n\n이건\?\z", await page.EvalAsync<string>("window.sent"));
        await page.WaitForAsync("!document.querySelector('.tag')", "칩 비움");
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task Attach_UploadSendAndOpenImage()
    {
        var room = app.Room("첨부", ChatApp.User("q", 0));
        await using var page = await OpenAsync(room);
        await page.WaitForAsync("document.querySelector('.island .menu')", "+ 단추"); // 방 값을 받은 뒤
        await page.EvalAsync("(() => { const c = document.createElement('canvas'); c.width = c.height = 4; c.getContext('2d').fillRect(0, 0, 4, 4); c.toBlob(b => { const d = new DataTransfer(); " +
            "d.items.add(new File([b], 'pic.png', { type: 'image/png' })); document.querySelector('.main').dispatchEvent(new DragEvent('drop', { dataTransfer: d, bubbles: true, cancelable: true })); }); })()");
        await page.WaitForAsync("document.querySelector('.attach-chip img')", "올린 첨부");
        await SendAsync(page, "say 1");
        await page.WaitForAsync("document.querySelector('.history .msg.user a.attach img')", "기록의 첨부 그림", ChatPage.TurnWait);
        Assert.False(await page.EvalAsync<bool>("!!document.querySelector('.attach-chip')"));
        await ClickAsync(page, ".history a.attach img");
        await page.WaitForAsync("document.querySelector('dialog.shot[open] img')", "크게 보기");
        await ClickAsync(page, ".shot-x");
        await page.WaitForAsync("!document.querySelector('dialog.shot')", "닫힘");
        Assert.EndsWith(room.Id, await page.EvalAsync<string>("location.pathname"));
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task CommandList_PicksCommandAndSnippet()
    {
        Assert.Null(app.Services.GetRequiredService<Snippets>().Save(null, "인사", "안녕하세요"));
        var folder = Directory.CreateDirectory(Path.Combine(app.Dir, "ws", ".claude", "commands")).FullName;
        File.WriteAllText(Path.Combine(folder, "zz-demo.md"), "시험 명령\n");
        await using var page = await OpenAsync(app.Room("목록", ChatApp.User("q", 0)));
        await TypeAsync(page, "#text", "/zz");
        await page.WaitForAsync("document.querySelector('.cmd-item')?.textContent.startsWith('/zz-demo')", "명령 목록");
        await KeyAsync(page, "Enter");
        await page.WaitForAsync("document.querySelector('#text').value === '/zz-demo ' && !document.querySelector('.cmd-item')", "고른 명령은 넣기만");
        await TypeAsync(page, "#text", ";인");
        await page.WaitForAsync("document.querySelector('.cmd-item')", "상용구");
        await KeyAsync(page, "Tab");
        await page.WaitForAsync("document.querySelector('#text').value === '안녕하세요'", "상용구 글");
        await TypeAsync(page, "#text", "/c/Users/x");
        await page.EvalAsync("new Promise(r => setTimeout(r, 100))");
        Assert.False(await page.EvalAsync<bool>("!!document.querySelector('.cmd-item')")); // 경로는 명령이 아니다
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task SlashModelAndClear_BadValueReturnsText()
    {
        var room = app.Room("기본 명령", ChatApp.User("q", 0));
        await using var page = await OpenAsync(room);
        await SendAsync(page, "/model 없는모델");
        await page.WaitForAsync("document.querySelector('.island .error-line') && document.querySelector('#text').value === '/model 없는모델'", "까닭 + 되돌린 글");
        await SendAsync(page, "/model sonnet");
        await page.WaitForAsync("document.querySelector('.hdr-facts').textContent.includes('sonnet')", "머리의 모델");
        await SendAsync(page, "/clear");
        await page.WaitForAsync($"!location.pathname.endsWith({Js(room.Id)}) && document.querySelector('.empty')", "새 방");
        Assert.Contains("sonnet", app.Store.Get((await page.EvalAsync<string>("location.pathname"))["/Room/".Length..])!.Model);
        Assert.All(page.Errors, e => Assert.Contains("400", e)); // 틀린 값의 400만
    }

    [ReactFact]
    public async Task ShellCommand_ShowsOutputLine()
    {
        await using var page = await OpenAsync(CommandRoom("명령"));
        await SendAsync(page, "! echo shell-hello");
        await page.WaitForAsync("document.querySelector('.shell-run')?.textContent.includes('shell-hello')", "명령 칸", ChatPage.TurnWait);
        // 끝난 결과는 지휘자에게 말로 간다
        await page.WaitForAsync("[...document.querySelectorAll('.msg.user')].some(m => m.textContent.includes('! echo shell-hello'))", "보낸 말", ChatPage.TurnWait);
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task Unsent_ShowsAfterRestart_SendAndDrop()
    {
        var room = app.Room("보내지 못한 말", ChatApp.User("q", 0));
        var file = Path.Combine(app.Dir, "data", "room-queue", room.Id + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var longText = string.Concat(Enumerable.Repeat("길게 남은 말 ", 40));
        File.WriteAllText(file, $$"""{"version":1,"items":[{"id":"a1","text":"{{longText}}","unsure":true},{"id":"a2","text":"say 2"},{"id":"a3","text":"지울 말"}]}""");
        await using var page = await OpenAsync(room);
        await page.WaitForAsync(Count(".unsent li", 3), "보내지 못한 말");
        Assert.Equal("보냈는지 확실하지 않아요", await page.EvalAsync<string>("[...document.querySelectorAll('.unsure')].map(e => e.textContent).join()"));
        Assert.True(await page.EvalAsync<bool>("(() => { const t = document.querySelector('.unsent .cut'), b = document.querySelector('.unsent'); return t.scrollWidth > t.clientWidth && b.scrollWidth <= b.clientWidth; })()"));
        if (Environment.GetEnvironmentVariable("HB_SHOTS") is { } shots) await page.ScreenshotAsync(Path.Combine(shots, "unsent.png"));

        await page.EvalAsync("[...document.querySelectorAll('.unsent li')][2].querySelectorAll('button')[1].click()");
        await page.WaitForAsync(Count(".unsent li", 2), "지우기");
        await page.EvalAsync("[...document.querySelectorAll('.unsent li')][1].querySelectorAll('button')[0].click()");
        await page.WaitForAsync(Has(Said, "say-2"), "보낸 말의 답", ChatPage.TurnWait);
        await OverAsync(page);
        Assert.Equal(["q", "say 2"], await TextsAsync(page, ".msg.user .body"));
        await page.WaitForAsync(Count(".unsent li", 1), "남은 하나");
        page.AssertNoErrors();
    }

    /// <summary>시작하지 못한 말: 보낸 탭은 입력칸에 돌려받고 목록에서는 빠진다. 목록에서 보낸 것이 또 막히면 목록에 남는다.</summary>
    [ReactFact]
    public async Task Blocked_BackToInput_OrStaysInList()
    {
        var room = app.Store.Create("없는폴더", PermissionLevel.Read, "opus", "막힌 방");
        await using var page = await OpenAsync(room);
        await SendAsync(page, "막힌 말");
        await page.WaitForAsync("document.querySelector('#text').value === '막힌 말' && document.querySelector('.msg.user.failed')", "입력칸으로", ChatPage.TurnWait);
        await page.WaitForAsync(Count(".unsent li", 0), "목록에는 없음");

        await TypeAsync(page, "#text", "");
        app.Services.GetRequiredService<RoomHub>().Send(room.Id, "다른 곳의 말"); // 이 탭이 보낸 것이 아니다
        await page.WaitForAsync("document.querySelector('.unsent li')?.textContent.includes('다른 곳의 말')", "목록에 남음", ChatPage.TurnWait);
        await ClickAsync(page, ".unsent li button", "보내기");
        await page.WaitForAsync("document.querySelectorAll('.msg.user.failed').length === 3 && document.querySelectorAll('.unsent li').length === 1", "또 막혀도 남음", ChatPage.TurnWait);
        Assert.Equal("", await page.EvalAsync<string>("document.querySelector('#text').value"));
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task Queue_LongText_CutsTextNotButton()
    {
        var room = app.Room("긴 기다리는 말", ChatApp.User("q", 0));
        await using var page = await OpenAsync(room);
        await SendAsync(page, "sleep");
        await page.WaitForAsync(Has(".msg.conductor .body", "wait"), "흐르는 글", ChatPage.TurnWait);
        await SendAsync(page, string.Concat(Enumerable.Repeat("길게 이어지는 말 ", 30)));
        await page.WaitForAsync(Count(".queued", 1), "기다리는 말");
        // 단추 글자가 한 줄이고, 글은 …로 잘린다
        Assert.Equal(1, await page.EvalAsync<int>("(() => { const r = document.createRange(); r.selectNodeContents(document.querySelector('.queued .link')); return new Set([...r.getClientRects()].map(b => Math.round(b.top))).size; })()"));
        Assert.True(await page.EvalAsync<bool>("(() => { const q = document.querySelector('.queued'), t = q.querySelector('.cut'); return q.offsetWidth <= 320 && q.offsetHeight < 30 && t.scrollWidth > t.clientWidth; })()"));
        if (Environment.GetEnvironmentVariable("HB_SHOTS") is { } shots) await page.ScreenshotAsync(Path.Combine(shots, "queued.png"));
        app.Services.GetRequiredService<RoomHub>().Stop(room.Id);
    }

    [ReactFact]
    public async Task Queue_CancelAndSendNow_InterruptStops()
    {
        var room = app.Room("큐", ChatApp.User("q", 0));
        await using var page = await OpenAsync(room);
        await SendAsync(page, "sleep");
        await page.WaitForAsync(Has(".msg.conductor .body", "wait"), "흐르는 글", ChatPage.TurnWait);
        await SendAsync(page, "say 7");
        await SendAsync(page, "say 1");
        await page.WaitForAsync(Count(".queued", 2), "기다리는 말 둘");
        await page.EvalAsync("[...document.querySelectorAll('.queued')].find(q => q.textContent.includes('say 7')).querySelector('.chip-x').click()");
        await page.WaitForAsync(Count(".queued", 1), "취소");
        await ClickAsync(page, ".queued .link", "지금");
        await page.WaitForAsync(Has(Said, "say-1"), "지금 보낸 말의 답", ChatPage.TurnWait);
        await OverAsync(page);
        // 멈춘 턴의 말과 글은 그 자리에 남고, 취소한 말은 없다
        Assert.Equal(["q", "sleep", "say 1"], await TextsAsync(page, ".msg.user .body"));
        Assert.Equal(["wait", "say-1"], await TextsAsync(page, ".msg.conductor .body"));
        Assert.True(await page.EvalAsync<bool>("!!document.querySelector('.msg.unsaved')?.textContent.includes('기록에 없음')"));

        await SendAsync(page, "sleep");
        await page.WaitForAsync("document.querySelector('.island-acts .danger')", "도는 중", ChatPage.TurnWait);
        await TypeAsync(page, "#text", "say 2");
        await ClickAsync(page, ".island-acts .btn", "끼어들기");
        await page.WaitForAsync(Has(Said, "say-2"), "끼어든 말의 답", ChatPage.TurnWait);
        await OverAsync(page);
        Assert.Equal(["q", "sleep", "say 1", "sleep", "say 2"], await TextsAsync(page, ".msg.user .body"));
        page.AssertNoErrors();
    }

    // ---- 턴 끝 ----

    [ReactFact]
    public async Task TurnEnd_KeepsOldBubbles_AndRepeatsSameWords()
    {
        var room = app.Room("이어", ChatApp.User("q", 0), ChatApp.Conductor("first", 1));
        ChatLines.Note(app, room, "맨 뒤 줄");
        await using var page = await OpenAsync(room);
        await page.EvalAsync("document.querySelector('.history .msg.conductor').dataset.mark = 'kept'");
        await SendAsync(page, "say 3");
        await SendAsync(page, "say 1");
        await SendAsync(page, "say 1"); // 같은 말 두 번 — 하나로 합치거나 겹치지 않는다
        await page.WaitForAsync($"[...document.querySelectorAll({Js(Said)})].filter(b => b.textContent.trim() === 'say-1').length === 3", "세 턴의 답", ChatPage.TurnWait);
        await OverAsync(page);
        Assert.Equal(["first", "say-1", "say-2", "say-3", "say-1", "say-1"], await TextsAsync(page, ".msg.conductor .body"));
        Assert.Equal(["q", "say 3", "say 1", "say 1"], await TextsAsync(page, ".msg.user .body"));
        Assert.True(await page.EvalAsync<bool>("document.querySelector('.history .msg.conductor').dataset.mark === 'kept'"));
        // 맨 뒤 줄은 새 말 앞 제자리로 옮겨 하나만
        Assert.True(await page.EvalAsync<bool>("(() => { const n = document.querySelectorAll('.system.note'); return n.length === 1 && n[0].previousElementSibling.dataset.mark === 'kept'; })()"));
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task TurnEnd_MoreThanAPage_AndShorterRecord()
    {
        var room = app.Room("쪽 넘음", ChatApp.User("q", 0), ChatApp.Conductor("first", 1));
        await using var page = await OpenAsync(room);
        await SendAsync(page, "say 60");
        await page.WaitForAsync(Has(Said, "say-60"), "새 말", ChatPage.TurnWait);
        await OverAsync(page);
        var said = await TextsAsync(page, Said);
        Assert.Equal(said.Distinct(), said);
        Assert.Equal("say-60", said[^1]);

        var shrink = app.Room("줄어듦", ChatApp.User("q", 0), ChatApp.Conductor("old-1", 1), ChatApp.User("q2", 2), ChatApp.Conductor("old-2", 3));
        await using var second = await OpenAsync(shrink);
        await SendAsync(second, "shrink");
        await second.WaitForAsync(Has(Said, "shrunk"), "다시 쓴 기록", ChatPage.TurnWait);
        await OverAsync(second);
        Assert.Equal(["shrunk"], await TextsAsync(second, ".msg.conductor .body"));
        Assert.Equal(["q", "shrink"], await TextsAsync(second, ".msg.user .body"));
        page.AssertNoErrors();
        second.AssertNoErrors();
    }

    [ReactFact]
    public async Task Stop_KeepsMyWordsAndUnsavedText_UntilReopened()
    {
        var room = app.Room("중지", ChatApp.User("q", 0));
        await using var page = await OpenAsync(room);
        await SendAsync(page, "sleep");
        await page.WaitForAsync(Has(".msg.conductor .body", "wait"), "흐르는 글", ChatPage.TurnWait);
        await ClickAsync(page, ".island-acts .btn", "중지");
        await page.WaitForAsync("document.querySelector('.msg.unsaved')", "남긴 글", ChatPage.TurnWait);
        await OverAsync(page);
        Assert.Equal(["q", "sleep"], await TextsAsync(page, ".msg.user .body"));
        await SendAsync(page, "say 1"); // 다음 턴은 그 아래
        await page.WaitForAsync(Has(Said, "say-1"), "다음 답", ChatPage.TurnWait);
        await OverAsync(page);
        Assert.Equal(["q", "sleep", "wait", "say 1", "say-1"], await TextsAsync(page, ".msg .body"));
        page.AssertNoErrors();
        await using var again = await OpenAsync(room);
        Assert.Equal(["q", "say 1", "say-1"], await TextsAsync(again, ".msg .body"));
    }

    /// <summary>SSE를 끊어 볼 수 있게(<see cref="DropAsync"/>) 연 방.</summary>
    private async Task<ChatPage> OpenDroppableAsync(Room room)
    {
        var page = await browser.OpenAsync(app.NewUrl("/"), 1440, 900, $"[data-room=\"{room.Id}\"]");
        await page.EvalAsync("(() => { const Real = EventSource; window.EventSource = class extends Real { constructor(u) { super(u); window.es = this; } }; })()");
        await ClickAsync(page, $"[data-room=\"{room.Id}\"]");
        await page.WaitForAsync("document.querySelector('.history .msg') && window.es?.readyState === 1 && window.es.url.includes('/events/')", "붙음");
        return page;
    }

    private static async Task DropAsync(ChatPage page)
    {
        await page.EvalAsync("(() => { es.close(); es.onerror(); })()");
        await page.WaitForAsync("document.querySelector('.hdr-sub.err')", "끊김 표시");
    }

    /// <summary>SSE가 끊긴 사이 끝난 턴 · 새로 시작한 턴이 다시 붙은 뒤 한 번씩만 보인다.</summary>
    [ReactFact]
    public async Task Reconnect_CatchesUpWithoutDuplicates()
    {
        var room = app.Room("다시 붙기", ChatApp.User("q", 0));
        await using var page = await OpenDroppableAsync(room);
        await DropAsync(page);
        Assert.Null(Hub.Send(room.Id, "say 2"));
        await page.WaitForAsync(Has(Said, "say-2"), "그 사이 끝난 턴", ChatPage.TurnWait);
        Assert.Null(Hub.Send(room.Id, "sleep"));
        await page.WaitForAsync(Has(".msg.conductor .body", "wait"), "도는 턴", ChatPage.TurnWait);
        await DropAsync(page);
        await page.WaitForAsync("!document.querySelector('.hdr-sub.err')", "다시 붙음");
        await page.EvalAsync("new Promise(r => setTimeout(r, 300))");
        Assert.Equal(["q", "say 2", "say-1", "say-2", "sleep", "wait"], await TextsAsync(page, ".msg .body"));
        Hub.Stop(room.Id);
        await OverAsync(page);
        Assert.Equal(["q", "say 2", "say-1", "say-2", "sleep", "wait"], await TextsAsync(page, ".msg .body"));
        page.AssertNoErrors();
    }

    // ---- 진행 칸 ----

    [ReactFact]
    public async Task Live_BlocksNarrationAndAnswerOrder()
    {
        await using var ask = await OpenAsync(CommandRoom("질문 뒤 글"));
        await SendAsync(ask, "asktext");
        await ask.WaitForAsync("document.querySelector('.approve-card input, .approve-card [role=radio], .ask-card, [data-card]')", "질문", ChatPage.TurnWait);
        var card = await ask.EvalAsync<string>("document.querySelector('[data-card]').dataset.card");
        await ask.EvalAsync("window.canQuote = []; new MutationObserver(() => document.querySelectorAll('.msg.answer').forEach(m => canQuote.push(!!m.querySelector('.reply')))).observe(document.body, { childList: true, subtree: true }); 0");
        Assert.Null(Hub.Answer(app.Store.All().First(r => r.Title == "질문 뒤 글").Id, card, new Dictionary<string, string> { ["Which color?"] = "Blue" }));
        await ask.WaitForAsync(Has(".msg .body", "after"), "답 뒤의 글", ChatPage.TurnWait);
        Assert.Equal(["asktext", "before", "Which color?Blue", "after"], await TextsAsync(ask, ".msg .body"));
        Assert.True(await ask.EvalAsync<bool>("canQuote.length > 0 && canQuote.every(Boolean)")); // 방금 답한 것도 턴이 끝나기 전부터 인용할 수 있다

        await using var blocks = await OpenAsync(CommandRoom("글 블록"));
        await SendAsync(blocks, "commit");
        await blocks.WaitForAsync("document.querySelector('.approve-card')", "카드", ChatPage.TurnWait);
        await blocks.WaitForAsync("[...document.querySelectorAll('.msg.conductor .body > p')].map(p => p.textContent).join('|') === 'one|two'", "두 글 블록은 문단 둘");

        await using var narrate = await OpenAsync(CommandRoom("요약"));
        await SendAsync(narrate, "narrate");
        await narrate.WaitForAsync("document.querySelector('.approve-card') && document.querySelector('.msg.narration')", "카드와 요약", ChatPage.TurnWait);
        Assert.Equal("middle summary", await narrate.EvalAsync<string>("document.querySelector('.msg.narration .body').textContent.trim()"));
        Assert.Contains("요약", await narrate.EvalAsync<string>("document.querySelector('.msg.narration .who').textContent"));
        foreach (var page in new[] { ask, blocks, narrate }) page.AssertNoErrors();
    }

    /// <summary>도는 'flow' 턴에 글 조각을 흘려보낸다.</summary>
    private void Feed(Room room, params string[] pieces) =>
        File.AppendAllText(app.TranscriptPath(room.SessionId) + ".flow", string.Concat(pieces.Select(p => JsonSerializer.Serialize(p) + "\n")));
    private void EndFlow(Room room) => File.AppendAllText(app.TranscriptPath(room.SessionId) + ".flow", "end\n");

    private const string Live = ".feed-in > .msg.conductor .live-text";
    private async Task<ChatPage> StartFlowAsync(Room room, string first)
    {
        var page = await OpenAsync(room);
        await SendAsync(page, "flow");
        Feed(room, first);
        await page.WaitForAsync($"document.querySelector({Js(Live)})?.textContent.trim()", "흐르는 글", ChatPage.TurnWait);
        return page;
    }

    /// <summary>답하는 중에도 끝난 답처럼 그려지고, 반쯤 온 기호는 안 보인다. 중간에 연 화면도 같고, 끝나면 기록의 말 하나로 바뀐다.</summary>
    [ReactFact]
    public async Task Flow_DrawnWhileAnswering_ThenOnceFromRecord()
    {
        var room = app.Room("흐르는 글", ChatApp.User("q", 0));
        await using var page = await StartFlowAsync(room, "첫 **굵은 글");
        await page.EvalAsync($"window.marks = 0; new MutationObserver(() => {{ if (/[*|]/.test(document.querySelector({Js(Live)})?.textContent)) marks++; }}).observe(document.body, {{ childList: true, subtree: true, characterData: true }}); 0");
        await page.WaitForAsync(Has(Live + " strong", "굵은 글"), "닫기 전의 굵은 글씨");
        Feed(room, "씨**예요. [파일](src/a.cs)\n\n| 가 |", " 나 |\n|---|", "---|\n| 1 | **둘** |\n| 2 | 셋");
        await page.WaitForAsync(Has(Live + " td strong", "둘") + " && " + Count(Live + " tbody tr:not([hidden])", 2), "다 풀린 표");
        Assert.Equal(["첫 굵은 글씨예요. 파일"], await TextsAsync(page, Live + " > p"));
        Assert.Equal(0, await page.EvalAsync<int>("marks"));

        var at = await page.EvalAsync<string>("location.href");
        await page.EvalAsync($"document.querySelector({Js(Live + " a")}).click()"); // 아직 확인하지 않은 파일 — 다른 주소로 가면 안 된다
        await using var again = await OpenAsync(room, Live + " td strong");
        Assert.Equal(at, await page.EvalAsync<string>("location.href"));

        Feed(room, " |\n\n끝.");
        EndFlow(room);
        foreach (var p in new[] { page, again })
        {
            await p.WaitForAsync(Has(Said + " > p", "끝."), "기록의 답", ChatPage.TurnWait);
            await OverAsync(p);
            Assert.True(await p.EvalAsync<bool>($"{Count(".msg.conductor", 1)} && {Count(".live-text", 0)} && {Count(Said + " tbody tr", 2)}"));
            p.AssertNoErrors();
        }
    }

    /// <summary>글이 왔는데 아직 그려진 것이 없으면 빈 말풍선 대신 입력 중 점이 남고, 첫 글자가 보이면 사라진다. 중간 설명은 끝까지 보인다.</summary>
    [ReactFact]
    public async Task Flow_DotsUntilFirstWord_NarrationShownWhole()
    {
        const string Dots = "[...document.querySelectorAll('.feed-in .typing')].filter(e => e.checkVisibility()).length";
        var room = app.Room("첫 글자", ChatApp.User("q", 0));
        await using var page = await OpenAsync(room);
        await page.EvalAsync("(() => { const real = fetch; const held = new Promise((go) => { window.letGo = go; }); window.fetch = (url, init) => (String(url).includes('LiveHtml') ? held.then(() => real(url, init)) : real(url, init)); })()");
        await SendAsync(page, "flow");
        Feed(room, "첫 글자");
        await page.WaitForAsync($"document.querySelector({Js(Live)})", "빈 말풍선", ChatPage.TurnWait);
        Assert.Equal(1, await page.EvalAsync<int>(Dots));
        await page.EvalAsync("letGo(); 0");
        await page.WaitForAsync(Has(Live + " > p", "첫 글자"), "첫 글자");
        Assert.Equal(0, await page.EvalAsync<int>(Dots));

        // 중간 설명은 한 번에 다 온다 — 맨 끝 칸이어도 끝의 [ ]를 링크로 기다리지 않는다
        File.AppendAllText(app.TranscriptPath(room.SessionId) + ".flow", """{"type":"assistant","message":{"content":[{"type":"thinking","thinking":"다 봤어요 [확정]\n\n","signature":"CAQSDQoLQgluYXJyYXRpb24="}]}}""" + "\n");
        await page.WaitForAsync(Has(Live, "다 봤어요 [확정]"), "끝까지 보이는 중간 설명");
        Hub.Stop(room.Id);
        await OverAsync(page);
        page.AssertNoErrors();
    }

    /// <summary>한꺼번에 온 글도 조금씩 늘고 줄지 않으며 맨 아래를 따라간다. 앞 덩어리에서 끌어 고른 글은 풀리지 않는다. 움직임을 줄인 화면은 바로 다 보인다.</summary>
    [ReactFact]
    public async Task Flow_GrowsSmoothly_KeepsSelection_AtOnceWithReducedMotion()
    {
        var room = app.Room("고르게", ChatApp.User("q", 0));
        await using var page = await StartFlowAsync(room, "고른 글이 있는 문단\n\n둘째");
        await page.EvalAsync($$"""
            (() => {
              const live = document.querySelector({{Js(Live)}});
              getSelection().setBaseAndExtent(live.querySelector('p').firstChild, 0, live.querySelector('p').firstChild, 4);
              window.sizes = [];
              const look = () => {
                const n = [...live.querySelectorAll('p, li')].filter(e => !e.closest('[hidden]')).reduce((sum, e) => sum + e.textContent.length, 0);
                if (sizes.at(-1) !== n) sizes.push(n);
                requestAnimationFrame(look);
              };
              look();
            })()
            """);
        var long1 = " 문단\n\n" + string.Concat(Enumerable.Range(1, 60).Select(i => $"- 목록 줄 {i}\n")) + "\n끝 하나";
        Feed(room, long1);
        await page.WaitForAsync(Has(Live + " > p", "끝 하나"), "한꺼번에 온 글");
        var sizes = (await page.EvalAsync("sizes"))!.AsArray().Select(n => (int)n!).ToArray();
        Assert.True(sizes.Length >= 5, "몇 번에 나눠 보였나: " + string.Join(" ", sizes));
        Assert.Equal(sizes.Order(), sizes);
        Assert.Equal("고른 글", await page.EvalAsync<string>("getSelection().toString()"));
        await page.WaitForAsync("(() => { const f = document.querySelector('.feed'); return f.scrollHeight > f.clientHeight + 300 && f.scrollTop + f.clientHeight >= f.scrollHeight - 5; })()", "맨 아래");

        await page.EvalAsync("(() => { const real = matchMedia; window.matchMedia = (q) => (q.includes('reduced-motion') ? { matches: true } : real(q)); sizes.length = 0; })()");
        Feed(room, "\n\n" + string.Concat(Enumerable.Repeat("움직임 없이 ", 80)) + "\n\n끝 둘");
        await page.WaitForAsync(Has(Live + " > p", "끝 둘"), "바로 보이는 글");
        Assert.InRange(await page.EvalAsync<int>("sizes.length"), 1, 2);
        page.AssertNoErrors();
        Hub.Stop(room.Id);
        await OverAsync(page);
    }

    /// <summary>이미 보이던 표 줄이 길어지면서 표 뒤의 글까지 한꺼번에 와도 그 글이 겹쳐 보이지 않는다.</summary>
    [ReactFact]
    public async Task Flow_TextAfterGrownTableRow_ShownOnce()
    {
        const string After = "표 뒤에 이어지는 문단은 한 번만 보여야 해요. 겹치면 안 돼요.";
        var room = app.Room("길어진 표", ChatApp.User("q", 0));
        await using var page = await StartFlowAsync(room, "| 가 | 나 |\n|---|---|\n| 1 | 둘");
        await page.WaitForAsync(Count(Live + " tbody tr:not([hidden])", 1), "보이는 표 줄");
        Feed(room, "째 칸이 길어졌어요 |\n\n" + After + "\n\n끝");
        await page.WaitForAsync(Has(Live + " > p", "끝"), "다 풀린 글");
        Assert.Equal([After, "끝"], await TextsAsync(page, Live + " > p"));
        Hub.Stop(room.Id);
        await OverAsync(page);
        page.AssertNoErrors();
    }

    /// <summary>서버가 못 그려 주면 온 그대로 보이고 다음 글에서 다시 그린다. 중지한 글은 그려진 채 남는다.</summary>
    [ReactFact]
    public async Task Flow_RawWhenServerFails_DrawnAgain_AndAfterStop()
    {
        var room = app.Room("못 그림", ChatApp.User("q", 0));
        await using var page = await StartFlowAsync(room, "하나\n\n**둘**");
        await page.WaitForAsync(Has(Live + " strong", "둘"), "그려진 글");
        await page.EvalAsync("(() => { window.real = fetch; window.fetch = (url, init) => (String(url).includes('LiveHtml') ? Promise.reject(new TypeError('끊김')) : real(url, init)); })()");
        Feed(room, " 셋\n\n[[icon:완료]]");
        await page.WaitForAsync($"document.querySelector({Js(Live + ".stream")})?.textContent.trim() === '하나\\n\\n**둘** 셋'", "온 그대로의 글");
        Assert.Equal("pre-wrap", await page.EvalAsync<string>($"getComputedStyle(document.querySelector({Js(Live)})).whiteSpace"));
        await page.EvalAsync("window.fetch = real; 0");
        Feed(room, "\n\n- 넷");
        await page.WaitForAsync(Has(Live + ":not(.stream) li", "넷"), "다시 그린 글");
        Assert.Equal(["하나", "둘 셋"], await TextsAsync(page, Live + " > p"));

        await ClickAsync(page, ".island-acts .btn", "중지");
        await page.WaitForAsync(Has(".msg.unsaved .body:not(.stream) li", "넷"), "남긴 글", ChatPage.TurnWait);
        await OverAsync(page);
        Assert.Equal(["하나", "둘 셋"], await TextsAsync(page, ".msg.conductor .body > p"));
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task ExternalRun_ShownMidTurnThenOnceInPlace_AndLateRecord()
    {
        await ChatLines.RunRecordAsync(app, "0a1b2c3d4e", "live external reply", DateTimeOffset.UtcNow.AddSeconds(5));
        var room = CommandRoom("외부");
        await using var page = await OpenAsync(room);
        await SendAsync(page, "runbubble");
        await page.WaitForAsync(Has(".feed-in > .msg.external .body", "live external reply"), "진행 칸의 외부 응답", ChatPage.TurnWait);
        // 답하는 중에도 보이는 실행 줄로 간다 — 그 줄의 자리(다음 말)는 아직 화면에 없다
        var said = JsonNode.Parse(ChatApp.Conductor("지나가는 말", 0))!;
        said["timestamp"] = DateTimeOffset.UtcNow.AddSeconds(20).ToString("O"); // 위 호출 기록보다 뒤
        File.AppendAllText(app.TranscriptPath(app.Store.Get(room.Id)!.SessionId), said.ToJsonString() + "\n");
        await ClickAsync(page, ".feed-in > .run-start [data-run]");
        await page.WaitForAsync("document.querySelector('.judged header .link')", "비교 화면");
        await ClickAsync(page, ".judged header .link");
        await page.WaitForAsync("document.querySelector('.feed-in > .run-start.hit') && !document.querySelector('.reach-fail')", "진행 칸의 실행 줄");
        await ClickAsync(page, ".acts .btn", "허용");
        await page.WaitForAsync(Has(".history .msg.external .body", "live external reply"), "기록의 외부 응답", ChatPage.TurnWait);
        await OverAsync(page);
        Assert.Single(await TextsAsync(page, ".msg.external .body"));

        await using var late = await OpenAsync(CommandRoom("늦은 외부"));
        await SendAsync(late, "runlate");
        await late.WaitForAsync(Has(Said, "after review"), "턴 끝", ChatPage.TurnWait);
        await ChatLines.RunRecordAsync(app, "0f0e0d0c0b", "late external reply", DateTimeOffset.UtcNow.AddSeconds(-30));
        await late.WaitForAsync(Has(".history .msg.external .body", "late external reply"), "늦게 온 응답", ChatPage.TurnWait);
        Assert.Equal(["late external reply", "runlate", "after review"], await TextsAsync(late, ".msg .body")); // 시각으로 제자리에
        page.AssertNoErrors();
        late.AssertNoErrors();
    }

    /// <summary>보여 준 파일: 답하는 중에 바로 보이고 턴이 끝나면 기록에 한 번만. 그림은 눌러 크게 → 원본 크기, 나머지는 내려받기 단추.</summary>
    [ReactFact]
    public async Task ShownFiles_LiveThenOnce_ZoomAndDownload()
    {
        var room = app.Store.Update(app.Room("보여주기", ChatApp.User("q", 0)).Id, r => r with { Level = PermissionLevel.Command });
        await using var page = await OpenAsync(room);
        await SendAsync(page, "approve please");
        await page.WaitForAsync("document.querySelector('.approve-card')", "카드", ChatPage.TurnWait);
        var shown = ChatLines.Show(app, room, "시안 둘", "하나.png", "표.xlsx");
        await page.WaitForAsync("document.querySelector('.feed-in > .msg.files .shown-pic img')?.naturalWidth === 1", "진행 칸의 그림");
        Assert.Equal(["시안 둘"], await TextsAsync(page, ".feed-in > .msg.files .body"));
        Assert.Equal(["하나.png"], await TextsAsync(page, ".feed-in > .msg.files .shown-pic")); // 그림이 여럿이면 어느 것인지 알게
        // 다시 연 화면은 기록에서 한 번만 받는다
        await using (var again = await OpenAsync(room, ".msg.files"))
            Assert.Single(await TextsAsync(again, ".msg.files .body"));
        await ClickAsync(page, ".msg.files .shown-pic img");
        await page.WaitForAsync("document.querySelector('dialog.shot[open]:not(.full) img')", "크게 보기");
        await ClickAsync(page, ".shot-frame img");
        await page.WaitForAsync("getComputedStyle(document.querySelector('dialog.shot.full img')).maxHeight === 'none'", "원본 크기");
        await ClickAsync(page, ".shot-frame img");
        await page.WaitForAsync("document.querySelector('dialog.shot[open]:not(.full)')", "화면 맞춤");
        foreach (var (key, shot) in new[] { ("Enter", "dialog.shot.full"), (" ", "dialog.shot[open]:not(.full)") }) // 키보드로도
        {
            await page.EvalAsync($"(() => {{ document.querySelector('.shot-frame img').focus(); document.activeElement.dispatchEvent(new KeyboardEvent('keydown', {{ key: {Js(key)}, bubbles: true, cancelable: true }})); }})()");
            await page.WaitForAsync($"document.querySelector({Js(shot)})", $"키 '{key}'");
        }
        await ClickAsync(page, ".shot-x");
        await page.WaitForAsync("!document.querySelector('dialog.shot')", "닫힘");
        Assert.Equal(shown.Files[1].Url + "|표.xlsx", await page.EvalAsync<string>("(a => a.getAttribute('href') + '|' + a.download)(document.querySelector('.shown-files a'))"));

        await ClickAsync(page, ".acts .btn", "허용");
        await page.WaitForAsync("document.querySelector('.history .msg.files')", "기록의 파일", ChatPage.TurnWait);
        await OverAsync(page);
        Assert.Single(await TextsAsync(page, ".msg.files"));
        // 턴이 끝난 뒤(백그라운드 작업)에 보인 것도 바로
        ChatLines.Show(app, room, null, "둘.png");
        await page.WaitForAsync(Count(".history .msg.files", 2), "턴 밖의 파일");
        Assert.Empty(await TextsAsync(page, ".feed-in > .msg.files"));
        page.AssertNoErrors();
    }

    /// <summary>보여 준 문서: 앞부분만 보이고 펼친다. 펼쳐도 끝으로 끌려가지 않고, 턴이 끝나 기록으로 옮겨져도 펼친 채 · 다시 받지 않는다. 문서 속 명령 · 위젯 · 파일 이름은 글일 뿐이고 링크는 앱을 옮기지 않는다.</summary>
    [ReactFact]
    public async Task ShownDoc_PeekOpenAndStay()
    {
        const string Card = ".doc-card", Got = "performance.getEntriesByType('resource').filter(r => r.name.includes('handler=ShownDoc')).length";
        const string AtEnd = "(f => f.scrollHeight - f.scrollTop - f.clientHeight < 120)(document.querySelector('.feed'))";
        var room = app.Store.Update(app.Room("문서 보기", ChatApp.User("q", 0)).Id, r => r with { Level = PermissionLevel.Command });
        File.WriteAllText(Path.Combine(app.Dir, "ws", "있는파일.cs"), "x");
        var md = "# 계획서\n\n[끝으로](#끝) · [옆 문서](other.md) · `있는파일.cs`\n\n```cmd\necho no\n```\n\n```widget\n<b>w</b>\n```\n\n"
            + string.Concat(Enumerable.Range(0, 80).Select(i => $"문단 {i}\n\n")) + "## 끝\n\n마지막";
        await using var page = await OpenAsync(room);
        await SendAsync(page, "approve please");
        await page.WaitForAsync("document.querySelector('.approve-card')", "카드", ChatPage.TurnWait);
        ChatLines.ShowText(app, room, "계획이에요", ("계획서.md", md), ("깨진.docx", "x"), ("자료.xlsx", "x"));
        await page.WaitForAsync(Count(".feed-in > .msg.files .doc-card h1", 1), "문서 글");
        await page.WaitForAsync(Count(".shown-files a", 2), "내려받기 단추"); // 읽지 못한 문서와 문서가 아닌 것
        Assert.Contains("워드 문서로 열지 못했어요", await page.EvalAsync<string>("document.querySelector('.msg.files').textContent"));
        Assert.Equal("1 220 0", await page.EvalAsync<string>($"[document.querySelectorAll('{Card}').length, document.querySelector('.doc-peek').offsetHeight, document.querySelectorAll('{Card} :is(.run-cmd, .widget, .file-ref)').length].join(' ')"));

        await page.WaitForAsync(AtEnd, "맨 아래");
        await ClickAsync(page, ".doc-more", "펼치기");
        await page.WaitForAsync($"document.querySelector('{Card}.open').offsetHeight > 1500", "펼침");
        await Task.Delay(200);
        Assert.False(await page.EvalAsync<bool>(AtEnd));
        var at = await page.EvalAsync<string>("location.href");
        await ClickAsync(page, Card + " .md a", "옆 문서");
        await ClickAsync(page, ".doc-more", "접기");
        await page.WaitForAsync($"document.querySelector('{Card}:not(.open)').getBoundingClientRect().top >= document.querySelector('.feed').getBoundingClientRect().top - 1", "접은 카드가 보임");
        await ClickAsync(page, Card + " .md a", "끝으로");
        await page.WaitForAsync($"(h => h.top > 0 && h.top < innerHeight)([...document.querySelectorAll('{Card}.open h2')].at(-1).getBoundingClientRect())", "접힌 채 누른 제목으로");
        Assert.Equal(at, await page.EvalAsync<string>("location.href"));

        await ClickAsync(page, ".acts .btn", "허용");
        await page.WaitForAsync($"document.querySelector('.history {Card}.open h1')", "기록의 문서도 펼친 채", ChatPage.TurnWait);
        await OverAsync(page);
        Assert.Equal(2, await page.EvalAsync<int>(Got));
        page.AssertNoErrors();
    }

    /// <summary>맨 아래에서 펼쳤다 접으면 다시 새 말을 따라간다. 막힌 링크는 펼치지 않고, 접힌 글 속으로 키보드 초점이 들어가면 펼쳐 그 자리를 보인다.</summary>
    [ReactFact]
    public async Task ShownDoc_FollowsAfterClosing_KeyboardOpens()
    {
        const string Left = "(f => f.scrollHeight - f.scrollTop - f.clientHeight)(document.querySelector('.feed'))";
        static string Lines(int n) => string.Concat(Enumerable.Range(0, n).Select(i => $"문단 {i}\n\n"));
        var room = app.Room("문서 따라가기", ChatApp.User("q", 0), ChatApp.Conductor(Lines(40), 1)); // 스크롤이 생기게
        await using var page = await OpenAsync(room);
        ChatLines.ShowText(app, room, null, ("막힌.md", "[막힌 링크](javascript:alert(1))\n\n" + Lines(60)));
        await page.WaitForAsync($"document.querySelector('.doc-more') && {Left} < 5", "문서");
        await ClickAsync(page, ".doc-card .md a", "막힌 링크");
        await Task.Delay(100);
        Assert.False(await page.EvalAsync<bool>("!!document.querySelector('.doc-card.open')"));

        await ClickAsync(page, ".doc-more", "펼치기");
        await page.WaitForAsync($"document.querySelector('.doc-card.open') && {Left} > 1000", "펼침");
        await ClickAsync(page, ".doc-more", "접기");
        await page.WaitForAsync($"!document.querySelector('.doc-card.open') && {Left} < 5", "접음");
        ChatLines.ShowText(app, room, null, ("아래.md", Lines(40) + "[아래 링크](https://example.invalid/)\n\n" + Lines(40)));
        await page.WaitForAsync(Count(".doc-more", 2), "다음 문서");
        await page.WaitForAsync($"{Left} < 5", "접은 뒤에도 새 말을 따라간다");

        await page.EvalAsync("[...document.querySelectorAll('.doc-head .link')].at(-1).focus()");
        await page.PressTabAsync();
        Assert.Equal("아래 링크", await page.EvalAsync<string>("document.activeElement.textContent"));
        await Task.Delay(200);
        Assert.True(await page.EvalAsync<bool>("(r => document.elementFromPoint(r.left + 5, r.top + 2) === document.activeElement && document.elementFromPoint(r.left + 5, r.bottom - 2) === document.activeElement)(document.activeElement.getBoundingClientRect())"), "초점 자리가 보인다 (접기 단추에 가리지 않고)");
        Assert.True(await page.EvalAsync<bool>("[...document.querySelectorAll('.doc-card')].at(-1).matches('.open')"), "펼친다");
        page.AssertNoErrors();
    }

    /// <summary>펼친 문서의 '접기'는 창 폭이 달라도 대화 칸 맨 아래에 꼭 맞게 붙는다.</summary>
    [ReactTheory]
    [InlineData("", 1440, 900)]
    [InlineData("", 400, 800)]
    [InlineData("?view=mini", 380, 560)]
    public async Task ShownDoc_CloseButtonSitsAtBottom(string view, int width, int height)
    {
        var room = app.Room("접기 자리", ChatApp.User("q", 0));
        ChatLines.ShowText(app, room, null, ("긴.md", string.Concat(Enumerable.Range(0, 80).Select(i => $"문단 {i}\n\n"))));
        await using var page = await browser.OpenAsync(app.NewUrl("/Room/" + room.Id + view), width, height, ".doc-more");
        await ClickAsync(page, ".doc-more", "펼치기");
        await page.WaitForAsync("document.querySelector('.doc-card.open')", "펼침");
        Assert.InRange(await page.EvalAsync<double>("document.querySelector('.feed').getBoundingClientRect().bottom - document.querySelector('.doc-more').getBoundingClientRect().bottom"), -1, 1);
        page.AssertNoErrors();
    }

    /// <summary>답하는 중에 끊겼다 다시 붙음: 흐르는 글이 이미 기록에 있어 그 줄을 가려도, 그 앞뒤에 보인 파일은 남는다 (알림이 다시 오지 않는다).</summary>
    [ReactFact]
    public async Task ShownFiles_StayAfterReconnectMidTurn()
    {
        var room = app.Room("다시 붙은 파일", ChatApp.User("q", 0));
        await using var page = await OpenDroppableAsync(room);
        await SendAsync(page, "sleep");
        await page.WaitForAsync(Has(".msg.conductor .body", "wait"), "흐르는 글", ChatPage.TurnWait);
        void Record(string line)
        {
            var said = JsonNode.Parse(line)!;
            said["timestamp"] = DateTimeOffset.UtcNow.ToString("O");
            File.AppendAllText(app.TranscriptPath(room.SessionId), said.ToJsonString() + "\n");
        }
        Record(ChatApp.User("sleep", 0));
        ChatLines.Show(app, room, "앞 파일", "앞.csv");
        Record(ChatApp.Conductor("wait", 0));
        ChatLines.Show(app, room, "뒤 파일", "뒤.csv");
        await page.WaitForAsync(Count(".msg.files", 2), "보인 파일");
        await DropAsync(page);
        await page.WaitForAsync("!document.querySelector('.hdr-sub.err')", "다시 붙음");
        await page.EvalAsync("new Promise(r => setTimeout(r, 300))");
        Assert.Equal(["q", "sleep", "앞 파일", "뒤 파일", "wait"], await TextsAsync(page, ".msg .body"));
        Hub.Stop(room.Id);
        await OverAsync(page);
        Assert.Equal(["q", "sleep", "앞 파일", "wait", "뒤 파일"], await TextsAsync(page, ".msg .body"));
        page.AssertNoErrors();
    }

    /// <summary>열리지 않는 그림은 내려받기 단추로 바뀌고, 긴 이름은 가운데를 줄여 확장자가 늘 보인다.</summary>
    [ReactFact]
    public async Task ShownFiles_BrokenPictureAndLongName()
    {
        var room = app.Room("깨진 그림", ChatApp.User("q", 0));
        var name = new string('가', 100) + ".pdf.exe";
        var shown = ChatLines.Show(app, room, null, "성한.png", "깨진.png", name);
        File.WriteAllText(Path.Combine(ShownFiles.Folder(Path.Combine(app.Dir, "data"), room.Id), shown.Id, "1"), "그림 아님");
        await using var page = await OpenAsync(room, ".msg.files");
        await page.WaitForAsync(Count(".shown-files a", 2), "내려받기 단추로");
        Assert.Equal(["성한.png"], await TextsAsync(page, ".shown-pic"));
        Assert.Equal(["깨진.png", name], (await page.EvalAsync("[...document.querySelectorAll('.shown-files a')].map(a => a.download)"))!.AsArray().Select(n => (string)n!));
        // 잘리는 것은 앞쪽뿐이고 끝의 확장자는 단추 안에 다 보인다
        Assert.Equal(".exe", await page.EvalAsync<string>("""
            (() => {
              const a = [...document.querySelectorAll('.shown-files a')][1], cut = a.querySelector('.cut'), ext = cut.nextSibling, r = document.createRange();
              if (!ext || cut.scrollWidth <= cut.clientWidth) return '안 잘림';
              r.selectNodeContents(ext);
              const at = r.getBoundingClientRect(), box = a.getBoundingClientRect();
              return at.width > 0 && at.right <= box.right && box.right <= document.querySelector('.msg.files').getBoundingClientRect().right ? ext.textContent : '밖으로 나감';
            })()
            """));
        if (Environment.GetEnvironmentVariable("HB_SHOTS") is { } shots) await page.ScreenshotAsync(Path.Combine(shots, "shown-files.png"));
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task Subagent_LiveWordsThenFinal_SameAfterReopen()
    {
        var room = CommandRoom("서브");
        await using var page = await OpenAsync(room);
        await SendAsync(page, "subsay please");
        await page.WaitForAsync("document.querySelector('.approve-card') && document.querySelector('.live-sub .sub-line')", "서브에이전트 카드와 글", ChatPage.TurnWait); // 글은 카드보다 한 박자 늦게 그려진다
        Assert.Equal(["apples are red"], await TextsAsync(page, ".live-sub .sub-line"));
        await using var again = await OpenAsync(room, ".live-sub .sub-line");
        Assert.Equal(["apples are red"], await TextsAsync(again, ".live-sub .sub-line"));
        await ClickAsync(page, ".acts .btn", "허용");
        await page.WaitForAsync("document.querySelector('.live-sub.sub-done .body')?.textContent === 'FINAL apples'", "최종 답", ChatPage.TurnWait);
        await page.WaitForAsync("document.querySelector('.approve-card')", "지휘자 카드", ChatPage.TurnWait);
        await ClickAsync(page, ".acts .btn", "허용");
        await page.WaitForAsync("!document.querySelector('.live-sub')", "진행 칸 정리", ChatPage.TurnWait);
        page.AssertNoErrors();
        again.AssertNoErrors();
    }

    [ReactFact]
    public async Task BackgroundJob_LineWhileRunning_ThenAutomaticTurn()
    {
        var room = CommandRoom("백그라운드");
        await using var page = await OpenAsync(room);
        await SendAsync(page, "bgbash");
        await page.WaitForAsync("document.querySelector('.approve-card')", "카드", ChatPage.TurnWait);
        await ClickAsync(page, ".acts .btn", "허용");
        await page.WaitForAsync("document.querySelector('.bg-wait')?.textContent.includes('Run job')", "도는 작업 줄", ChatPage.TurnWait);
        Assert.NotEqual("rgba(0, 0, 0, 0)", await page.EvalAsync<string>("getComputedStyle(document.querySelector('.bg-wait')).backgroundColor"));
        await page.WaitForAsync("!document.querySelector('.bg-wait')", "끝난 뒤 줄 사라짐", ChatPage.TurnWait);
        await OverAsync(page);
        page.AssertNoErrors();
    }

    /// <summary>상한이 지나 꺼진 작업: 안내 줄이 바로 뜨고, 뒤늦은 진행 알림이 "진행 중" 줄을 다시 만들지 않는다.</summary>
    [ReactFact]
    public async Task BackgroundCap_SaysClosed_NoGhostLine()
    {
        const string notes = "[...document.querySelectorAll('.system')].filter(e => e.textContent.includes(\"모두 껐어요: 서브에이전트 'Fresh review'\")).length";
        var hub = app.Services.GetRequiredService<RoomHub>();
        var before = hub.SessionTimings;
        hub.SessionTimings = new() { Cap = TimeSpan.FromSeconds(4), CloseGrace = TimeSpan.FromSeconds(3), ControlTimeout = TimeSpan.FromSeconds(1) };
        try
        {
            var room = app.Room("상한", ChatApp.User("q", 0), ChatApp.Conductor("a", 1));
            await using var page = await OpenAsync(room);
            await SendAsync(page, "bgcap");
            await page.WaitForAsync("/부터 · .*에 꺼요/.test(document.querySelector('.bg-task')?.textContent)", "작업 줄과 끄는 시각", ChatPage.TurnWait);
            await page.WaitForAsync(notes + " === 1", "안내 줄", ChatPage.TurnWait);
            await page.WaitForAsync("!document.querySelector('.bg-wait')", "작업 줄 사라짐", ChatPage.TurnWait);
            await Task.Delay(1500);
            Assert.Equal(0, await page.EvalAsync<int>("document.querySelectorAll('.live-sub, .live-line').length"));
            Assert.Equal(1, await page.EvalAsync<int>(notes));
            await using var again = await OpenAsync(room);
            await again.WaitForAsync(notes + " === 1", "새로 열어도 한 줄");
            page.AssertNoErrors();
        }
        finally { hub.SessionTimings = before; }
    }

    // ---- 기록 ----

    [ReactFact]
    public async Task Record_AnchorsHeadingsNotesSubagents()
    {
        var opened = app.Store.Create("ws", PermissionLevel.Read, "opus", "열린 방");
        var room = app.Room("기록", ChatApp.User("q", 0), ChatApp.Conductor("# text\n\n위 말풍선", 1), ChatApp.User("q2", 2),
            ChatApp.Conductor("# text\n\n## 한글 제목\n\n[제목으로](#text) [한글로](#한글-제목) [없는 곳](#nowhere)", 3), ChatLines.Agent("fg", "Explore", "find files", 4),
            ChatLines.Result("fg", "[Subagent hand-back] x. The report follows:\n  찾은 파일 둘\nagentId: a1\n<usage>u</usage>", 5),
            ChatLines.Agent("bg", "Plan", "plan it", 6), ChatLines.Result("bg", "Async agent launched successfully.\nagentId: a2", 7), ChatApp.Conductor("기다려요", 8),
            ChatApp.User("<task-notification>\n<tool-use-id>bg</tool-use-id>\n<summary>Agent \"plan it\" waiting</summary>\n<note>interim</note>\n<result>계획 &amp; 메모</result>\n</task-notification>", 9),
            ChatApp.User("<task-notification>\n<tool-use-id>sh</tool-use-id>\n<summary>빌드 끝</summary>\n</task-notification>", 10));
        Hub.NoteRoomOpened(room.Id, opened.Id, "열린 방");
        await using var page = await OpenAsync(room);
        Assert.Equal(1, await page.EvalAsync<int>("document.querySelectorAll('#text').length")); // 답의 '# text' 제목이 입력칸을 가리지 않는다
        await page.EvalAsync("window.into = []; Element.prototype.scrollIntoView = function () { window.into.push(this); }");
        await ClickAsync(page, ".history a[href=\"#md-text\"]");
        await ClickAsync(page, ".history a[href=\"#md-nowhere\"]");
        await ClickAsync(page, ".history a", "한글로");
        Assert.Equal("한글 제목", await page.EvalAsync<string>("window.into.splice(1).map(e => e.textContent).join()"));
        Assert.True(await page.EvalAsync<bool>("window.into.length === 1 && window.into[0].closest('.msg') === document.querySelector('a[href=\"#md-text\"]').closest('.msg') && location.hash === ''"));
        Assert.Equal(["Explore", "Plan"], await TextsAsync(page, ".msg.subagent .who b"));
        Assert.Equal(["Plan"], await TextsAsync(page, ".msg.subagent.interim .who b")); // 아직 끝이 아닌 보고
        Assert.Equal([false, true], (await TextsAsync(page, ".msg.subagent .who")).Select(t => t.Contains("중간 보고")));
        Assert.Equal(["찾은 파일 둘", "계획 & 메모"], await TextsAsync(page, ".msg.subagent .body")); // 도구가 붙인 머리 · 꼬리는 걷고, 백그라운드는 알림의 결과로
        Assert.True(await page.EvalAsync<bool>("document.querySelector('.history').textContent.includes('빌드 끝') && !/hand-back|Async agent/.test(document.querySelector('.history').textContent)"));
        Assert.Contains("새 방 '열린 방'을 열었습니다", await page.EvalAsync<string>("document.querySelector('.system.note').textContent"));
        await ClickAsync(page, ".note-room");
        await page.WaitForAsync($"location.pathname === '/Room/{opened.Id}' && document.querySelector('.hdr-title').textContent === '열린 방'", "열린 방으로");
        page.AssertNoErrors();
    }

    [ReactTheory]
    [InlineData(1440)]
    [InlineData(480)]
    public async Task Embeds_OnlyInConductorBubbles_LikeOldScreen(int width)
    {
        static string Block(string kind, string text) => $"```{kind}\n{text}\n```";
        var room = app.Room("꾸미기 " + width, ChatApp.User(Block("widget", "<b>from user</b>"), 0), ChatApp.Conductor(Block("widget", "<div style=\"height:300px\"></div>"), 1),
            ChatApp.Conductor(Block("mermaid", "flowchart LR\n  A[시작] --> B[끝]"), 2), ChatApp.Conductor(Block("mermaid", "flowchart LR\n  A -->"), 3),
            ChatApp.Conductor(Block("slides", "{\"title\":\"Deck\",\"slides\":[{\"title\":\"One\",\"body\":\"hello\"}]}"), 4),
            ChatApp.Conductor(Block("chart", "{\"type\":\"bar\",\"data\":{\"labels\":[\"a\"],\"datasets\":[{\"label\":\"n\",\"data\":[1]}]}}"), 5));
        await using var page = await OpenAsync(room, width: width);
        await page.WaitForAsync("document.querySelector('iframe.slides-frame') && document.querySelector('iframe.mermaid-frame') && document.querySelector('.widget.mermaid .widget-note')", "틀");
        Assert.False(await page.EvalAsync<bool>("!!document.querySelector('.msg.user .widget, .msg.user iframe')"));
        Assert.Equal("", await page.EvalAsync<string>("document.querySelector('iframe.widget-frame').getAttribute('sandbox')")); // 누르기 전에는 스크립트 없음
        await page.EvalAsync("(() => { const b = document.querySelector('.widget-run'); b.scrollIntoView(); b.click(); })()");
        Assert.Equal("allow-scripts", await page.EvalAsync<string>("document.querySelector('iframe.widget-frame').getAttribute('sandbox')"));
        await page.WaitForAsync("document.querySelector('iframe.widget-frame').style.height === '316px'", "위젯 높이");
        // 턴이 끝나 기록을 다시 받아도 돌던 위젯은 그대로다
        await page.EvalAsync("document.querySelector('iframe.widget-frame').dataset.mark = 'kept'");
        await SendAsync(page, "say 1");
        await page.WaitForAsync(Has(Said, "say-1"), "새 말", ChatPage.TurnWait);
        Assert.True(await page.EvalAsync<bool>("(() => { const f = document.querySelector('iframe.widget-frame'); return f.dataset.mark === 'kept' && f.getAttribute('sandbox') === 'allow-scripts'; })()"));
        Assert.True(await page.EvalAsync<bool>("document.documentElement.scrollWidth <= innerWidth"));
        page.AssertNoErrors();
    }

    /// <summary>스크롤 알림이 오기 전에 글이 더 늘어도 맨 아래를 따라간다. 위로 올리면 멈춘다.</summary>
    [ReactFact]
    public async Task Follow_SurvivesGrowthBeforeScrollEvent_StopsWhenScrolledUp()
    {
        var room = app.Room("따라가기", ChatApp.User("q", 0), ChatApp.Conductor(string.Concat(Enumerable.Repeat("줄\n\n", 80)), 1));
        await using var page = await OpenAsync(room);
        await page.WaitForAsync("(() => { const f = document.querySelector('.feed'); return f.scrollHeight > f.clientHeight + 500 && f.scrollTop + f.clientHeight >= f.scrollHeight - 5; })()", "맨 아래");
        // 조금 늘리고, 그 크기 알림이 온 바로 뒤(스크롤 알림보다 먼저) 많이 늘린다
        await page.EvalAsync("""
            (() => {
              const f = document.querySelector('.feed'), inner = document.querySelector('.feed-in');
              window.grow = (px) => { const d = document.createElement('div'); d.style.cssText = `height:${px}px;flex:none`; inner.append(d); };
              window.gap = () => Math.round(f.scrollHeight - f.scrollTop - f.clientHeight);
              window.gaps = [];
              const round = (n) => requestAnimationFrame(() => {
                grow(60);
                const seen = new ResizeObserver(() => { seen.disconnect(); setTimeout(() => grow(300), 0); });
                seen.observe(inner);
                setTimeout(() => { gaps.push(gap()); if (n > 1) round(n - 1); }, 300);
              });
              round(6);
            })()
            """);
        await page.WaitForAsync("window.gaps.length === 6", "여섯 번 늘림");
        Assert.Equal("0 0 0 0 0 0", await page.EvalAsync<string>("gaps.join(' ')"));

        await page.EvalAsync("document.querySelector('.feed').scrollTop -= 500; window.stay = document.querySelector('.feed').scrollTop");
        await page.EvalAsync("new Promise((r) => setTimeout(r, 200))");
        await page.EvalAsync("grow(300)");
        await page.EvalAsync("new Promise((r) => setTimeout(r, 200))");
        Assert.True(await page.EvalAsync<bool>("document.querySelector('.feed').scrollTop === stay && gap() > 700"));
        page.AssertNoErrors();
    }

    /// <summary>위로 올리면 앞 쪽을 이어 받고 보던 말이 그 자리에 있다. 검색 결과를 누르면 멀리 있는 말까지 받아 보인다.</summary>
    [ReactFact]
    public async Task OlderPages_KeepPlace_SearchJumpsToLine()
    {
        var room = app.Room("긴 방", [.. Enumerable.Range(0, 200).Select(i => i % 2 == 0 ? ChatApp.User($"물음 {i}", i) : ChatApp.Conductor(i == 21 ? "찾을낱말 여기" : $"답 {i}", i))]);
        await using var page = await OpenAsync(room);
        Assert.True(await page.EvalAsync<bool>("(() => { const f = document.querySelector('.feed'); return f.scrollTop + f.clientHeight >= f.scrollHeight - 2; })()")); // 맨 아래에서 연다
        await page.EvalAsync("(() => { const f = document.querySelector('.feed'); f.scrollTop = 200; const top = f.getBoundingClientRect().top; " +
            "window.seen = [...document.querySelectorAll('.history > *')].find(e => e.getBoundingClientRect().bottom > top); window.at = seen.getBoundingClientRect().top; })()");
        await page.WaitForAsync("document.querySelectorAll('.history .msg').length >= 100", "앞 쪽");
        Assert.InRange(await page.EvalAsync<double>("Math.abs(seen.getBoundingClientRect().top - at)"), 0, 2);

        await TypeAsync(page, ".search", "찾을낱말");
        await page.WaitForAsync(Count(".hit-row", 1), "검색 결과");
        await ClickAsync(page, ".hit-row");
        await page.WaitForAsync("document.querySelector('.hit')?.textContent.includes('찾을낱말 여기')", "그 말 표시");
        Assert.True(await page.EvalAsync<bool>("(() => { const r = document.querySelector('.hit').getBoundingClientRect(); return r.top > 0 && r.bottom < innerHeight; })()"));
        page.AssertNoErrors();
    }

    private static Task CtrlFAsync(ChatPage page, string target = "document.body") =>
        page.EvalAsync($"(() => {{ const e = new KeyboardEvent('keydown', {{ code: 'KeyF', key: 'ㄹ', ctrlKey: true, bubbles: true, cancelable: true }}); {target}.dispatchEvent(e); window.taken = e.defaultPrevented; }})()");

    /// <summary>방 안 찾기: 최근 것부터, 다음 · 이전으로 멀리 있는 말 · 접힌 답 · 질문 카드 답까지 간다. 터미널 안과 띠 안의 Ctrl+F는 그대로 둔다.</summary>
    [ReactFact]
    public async Task Find_WalksHits_FarFoldedAndAnswered()
    {
        var room = app.Room("찾는 방",
        [
            ChatApp.User("맨 앞 보물 <b>", 0), .. Enumerable.Range(1, 120).Select(i => i % 2 == 0 ? ChatApp.User($"물음 {i}", i) : ChatApp.Conductor($"답 {i}", i)),
            ChatLines.Agent("sub", "self-reviewer", "검토", 130), ChatLines.Result("sub", "[Subagent hand-back] x. The report follows:\n" + string.Concat(Enumerable.Repeat("긴 줄입니다.\n\n", 400)) + "끝의 보물\nagentId: a1\n<usage>u</usage>", 131),
            ChatLines.Ask("어느 색?", 140), ChatLines.Result("t140", "ok", 141, ChatLines.Answers("어느 색?", "보물 파랑")), ChatApp.Conductor("받았어요", 142),
        ]);
        await using var page = await OpenAsync(room);
        const string Painted = "[...(CSS.highlights.get('find') ?? [])].map(String).join()";
        const string Seen = "(() => { const r = [...CSS.highlights.get('find')][0].getBoundingClientRect(), f = document.querySelector('.feed').getBoundingClientRect(); return r.top >= f.top && r.bottom <= f.bottom; })()";
        await CtrlFAsync(page);
        await page.WaitForAsync("document.activeElement?.matches('.find .field')", "찾기 칸");
        Assert.True(await page.EvalAsync<bool>("window.taken"));
        await CtrlFAsync(page, "document.activeElement");
        Assert.False(await page.EvalAsync<bool>("window.taken")); // 띠 안에서 한 번 더 — 브라우저 찾기
        await page.EvalAsync("document.body.insertAdjacentHTML('beforeend', '<div class=\"term-host\"><i></i></div>')");
        await CtrlFAsync(page, "document.querySelector('.term-host i')");
        Assert.False(await page.EvalAsync<bool>("window.taken"));

        await TypeAsync(page, ".find .field", "보물");
        await page.WaitForAsync(Count(".find .hit-row", 3), "결과 셋");
        Assert.Equal("3개", await page.EvalAsync<string>("document.querySelector('.find-count').textContent"));
        Task Key(string key, string init = "") => page.EvalAsync($"document.querySelector('.find .field').dispatchEvent(new KeyboardEvent('keydown', {{ key: '{key}', bubbles: true, cancelable: true{init} }}))");
        async Task At(string count, string inside)
        {
            await page.WaitForAsync($"document.querySelector('.find-count').textContent === {Js(count)} && document.querySelector('.hit')?.textContent.includes({Js(inside)}) && {Painted} === '보물'", inside);
            Assert.True(await page.EvalAsync<bool>(Seen), inside);
        }
        await Key("Enter");
        await At("1 / 3", "어느 색?");
        await Key("Enter");
        await At("2 / 3", "끝의 보물");
        Assert.True(await page.EvalAsync<bool>("document.querySelector('.hit details.long').open"));
        if (Environment.GetEnvironmentVariable("HB_SHOTS") is { } shots) await page.ScreenshotAsync(Path.Combine(shots, "find.png"));
        await Key("Enter");
        await At("3 / 3", "맨 앞 보물");
        await Key("Enter", ", shiftKey: true");
        await At("2 / 3", "끝의 보물");
        await TypeAsync(page, ".find .field", "없는낱말");
        await page.WaitForAsync("document.querySelector('.find-count').textContent === '없어요'", "없음");
        await Key("Escape");
        await page.WaitForAsync("!document.querySelector('.find') && document.activeElement.id === 'text' && !CSS.highlights.has('find')", "닫고 입력칸으로");
        page.AssertNoErrors();
    }

    /// <summary>앞 쪽에 있는 질문 답(줄 번호 없음)까지 간다. 낱말을 바꾸면 앞 칠이 없어지고, 실패한 찾기는 Enter로 다시 한다. 좁은 창에서는 덮던 곁칸이 닫힌다.</summary>
    [ReactFact]
    public async Task Find_FarAnswer_ClearsPaint_RetriesAndUncovers()
    {
        var room = app.Room("먼 답",
        [
            ChatApp.User("q", 0), ChatLines.Ask("어느 색?", 1), ChatLines.Result("t1", "ok", 2, ChatLines.Answers("어느 색?", "보물 파랑")),
            .. Enumerable.Range(3, 200).Select(i => i % 2 == 0 ? ChatApp.User($"물음 {i}", i) : ChatApp.Conductor($"답 {i}", i)),
        ]);
        await using var page = await OpenAsync(room);
        await page.ResizeAsync(1000, 800);
        await page.WaitForAsync("innerWidth === 1000 && document.querySelector('.dock-btn')?.getAttribute('aria-expanded') === 'false'", "좁은 창에서 저절로 닫힌 곁칸"); // 닫히기 전에 누르면 여는 것이 아니라 닫는다
        await ClickAsync(page, ".dock-btn");
        await page.WaitForAsync("document.querySelector('.shade.dock')", "덮은 곁칸");
        await CtrlFAsync(page);
        await page.WaitForAsync("document.querySelector('.find .field') && !document.querySelector('.shade.dock')", "찾기 띠와 닫힌 곁칸");

        Task Enter() => page.EvalAsync("document.querySelector('.find .field').dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }))");
        await page.EvalAsync("(() => { const real = fetch; window.fails = 1; window.fetch = (u, o) => String(u).includes('handler=FindJson') && fails-- > 0 ? Promise.reject(new TypeError('x')) : real(u, o); })()");
        await TypeAsync(page, ".find .field", "보물");
        await page.WaitForAsync("document.querySelector('.find .error-line')", "찾기 실패");
        await Enter();
        await page.WaitForAsync("document.querySelector('.find-count').textContent === '1 / 1' && document.querySelector('.hit')?.textContent.includes('보물 파랑') && CSS.highlights.has('find')", "다시 찾아 먼 답까지");
        Assert.True(await page.EvalAsync<bool>("!document.querySelector('.reach-fail')"));
        await TypeAsync(page, ".find .field", "물음 4");
        await page.WaitForAsync("!CSS.highlights.has('find')", "앞 칠 없음");
        page.AssertNoErrors();
    }

    [ReactFact]
    public async Task Read_MarksLastLineWhenAtBottom()
    {
        var room = app.Room("읽음", ChatApp.User("q", 0), ChatApp.Conductor("a", 1));
        app.Store.Update(room.Id, r => r with { ReadUpTo = 0 });
        await using var page = await OpenAsync(room);
        for (var i = 0; i < 100 && app.Store.Get(room.Id)!.ReadUpTo != 2; i++) await Task.Delay(50);
        Assert.Equal(2, app.Store.Get(room.Id)!.ReadUpTo);
        page.AssertNoErrors();
    }

    /// <summary>갖가지 말풍선 · 입력칸이 어느 너비에서도 가로로 넘치지 않는다. HB_SHOTS에 폴더를 주면 그림도 남긴다.</summary>
    [ReactFact]
    public async Task Layout_FitsEveryWidth()
    {
        var room = app.Room("대화 모양 보기", ChatApp.User("목록이랑 표로 정리해 줘", 0), ChatApp.Tool("Read", new() { ["file_path"] = "src/very/long/path/to/some/File.cs" }, 1),
            ChatApp.Conductor("## 정리\n\n**세 가지**입니다.\n\n- 하나 `code`\n- 둘\n\n| 이름 | 값 | 설명 |\n|---|---|---|\n| a | 1 | " + string.Concat(Enumerable.Repeat("긴 설명 ", 30)) + "|\n\n```cs\nvar text = \"" + new string('x', 200) + "\";\n```", 2),
            ChatLines.Ask("어느 쪽?", 3), ChatLines.Result("t3", "ok", 4, ChatLines.Answers("어느 쪽?", "파랑")), ChatApp.Conductor("파랑으로 합니다. " + new string('y', 300), 5),
            ChatLines.Agent("fg", "Explore", "find files", 6), ChatLines.Result("fg", "[Subagent hand-back] x. The report follows:\n  찾은 파일 둘\nagentId: a1\n<usage>u</usage>", 7));
        ChatLines.Note(app, room, "백그라운드 작업 1개를 정리했습니다");
        await using var page = await OpenAsync(room);
        await ReactScreenTests.AssertCodeFontAsync(page, ".msg.conductor .body");
        // 화면이 테마를 받는 두 번(처음 · SSE가 붙을 때)이 끝난 뒤에 바꾼다 — 늦게 온 답이 되돌리지 않게
        await page.WaitForAsync("performance.getEntriesByType('resource').filter(r => r.name.endsWith('/api/appearance') && r.responseEnd).length >= 2", "테마");
        foreach (var (theme, size) in new[] { ("light", "14.5px"), ("dark", "14px") })
        {
            await page.EvalAsync($"document.documentElement.dataset.theme = '{theme}'");
            foreach (var at in new[] { ".msg.user .body", ".msg.conductor .body p" })
                Assert.Equal(size, await page.EvalAsync<string>($"getComputedStyle(document.querySelector('{at}')).fontSize"));
        }
        await SendAsync(page, "sleep");
        await page.WaitForAsync(Has(".msg.conductor .body", "wait"), "흐르는 글", ChatPage.TurnWait);
        await SendAsync(page, "다음에 할 말");
        await page.WaitForAsync(Count(".queued", 1), "기다리는 말");
        await ClickAsync(page, ".history .msg.conductor .reply");
        await TypeAsync(page, "#text", "쓰는 중인 글\n둘째 줄");
        var shots = Environment.GetEnvironmentVariable("HB_SHOTS");
        foreach (var width in new[] { 1440, 1000, 380 })
        {
            await page.ResizeAsync(width, 900);
            await page.WaitForAsync($"innerWidth === {width}", "너비");
            var outside = await page.EvalAsync<string>("[...document.querySelectorAll('.feed .bubble, .system, .island, .island-acts .btn, .queue, .tag')].filter(e => { const r = e.getBoundingClientRect(); " +
                "const m = document.querySelector('.main').getBoundingClientRect(); return r.width && (r.left < m.left || r.right > m.right + 1); }).map(e => e.className + ' ' + e.textContent.slice(0, 40)).join('|')");
            Assert.True(outside == "", $"{width}: 대화 칸 밖 {outside}");
            Assert.True(await page.EvalAsync<bool>("document.documentElement.scrollWidth <= innerWidth && document.querySelector('.feed').scrollWidth <= document.querySelector('.feed').clientWidth"), $"{width}: 가로로 넘침");
            if (shots is null) continue;
            await page.ScreenshotAsync(Path.Combine(shots, $"chat-{width}.png"));
            await page.EvalAsync("document.querySelector('.feed').scrollTop = 0");
            await page.ScreenshotAsync(Path.Combine(shots, $"chat-top-{width}.png"));
        }
        Hub.Stop(room.Id);
        page.AssertNoErrors();
    }

    // ---- 머리 ----

    [ReactFact]
    public async Task Header_RenameForkTrashRestoreAndSwitch()
    {
        var room = app.Store.Create("ws", PermissionLevel.App, "opus", "옛 이름");
        await using var page = await OpenAsync(room);
        await page.WaitForAsync("document.querySelector('.hdr .menu')", "방 메뉴");
        await page.EvalAsync("window.confirm = () => true");
        await page.EvalAsync("window.open = (...a) => { window.opened = a.join(' '); return null; }");
        await ClickAsync(page, ".hdr > .btn", "놀이방");
        Assert.StartsWith($"/House/{room.Id} hb-house-{room.Id} ", await page.EvalAsync<string>("window.opened"));
        await page.EvalAsync("document.querySelector('.hdr-title').dispatchEvent(new MouseEvent('dblclick', { bubbles: true }))");
        await page.WaitForAsync("document.activeElement?.matches('.rename')", "이름 칸");
        await TypeAsync(page, ".rename", "새 이름");
        await page.EvalAsync("document.querySelector('.rename').dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }))");
        await page.WaitForAsync("document.querySelector('.hdr-title')?.textContent === '새 이름' && document.querySelector('.room.on .r-name')?.textContent === '새 이름'", "바뀐 이름");

        await ClickAsync(page, ".switch-chip", "계획 먼저");
        await page.WaitForAsync("[...document.querySelectorAll('.switch-chip')].find(b => b.textContent === '계획 먼저').getAttribute('aria-checked') === 'true'", "켜짐");
        for (var i = 0; i < 100 && !app.Store.Get(room.Id)!.PlanNext; i++) await Task.Delay(50);
        Assert.True(app.Store.Get(room.Id)!.PlanNext);

        async Task Menu(string item)
        {
            await ClickAsync(page, ".hdr .menu > .btn");
            await page.WaitForAsync("document.querySelector('.hdr .menu-items')", "메뉴");
            await ClickAsync(page, ".hdr .menu-items button", item);
        }
        await Menu("휴지통으로");
        await page.WaitForAsync("location.pathname === '/'", "방을 나옴");
        Assert.NotNull(app.Store.Get(room.Id)!.DeletedAt);
        await page.EvalAsync("history.back()");
        await page.WaitForAsync("document.querySelector('.banner.warn')?.textContent.includes('휴지통에 있는 방')", "휴지통 안내");
        await ClickAsync(page, ".banner .btn", "되살리기");
        await page.WaitForAsync("!document.querySelector('.banner.warn')", "되살림");
        Assert.Null(app.Store.Get(room.Id)!.DeletedAt);
        page.AssertNoErrors();

        var source = app.Room("갈래 원본", ChatApp.User("q", 0), ChatApp.Conductor("a", 1));
        await using var second = await OpenAsync(source);
        await second.WaitForAsync("document.querySelector('.hdr .menu')", "방 메뉴");
        await second.EvalAsync("window.confirm = () => true");
        await ClickAsync(second, ".hdr .menu > .btn");
        await second.WaitForAsync("document.querySelector('.hdr .menu-items')", "메뉴");
        await ClickAsync(second, ".hdr .menu-items button", "방 복제 (갈래)");
        await second.WaitForAsync("document.querySelector('.banner')?.textContent.includes('갈래 방')", "갈래 안내");
        second.AssertNoErrors();
    }
}
