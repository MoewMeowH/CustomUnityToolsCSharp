using HB.Chat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using static HB.Chat.Tests.ReactScreenTests;

namespace HB.Chat.Tests;

/// <summary>마지막 답 되돌리기 · 되살리기 화면 (실제 브라우저).</summary>
public sealed class ReactUndoTests(ChatApp app, ChatBrowser browser) : IClassFixture<ChatApp>, IClassFixture<ChatBrowser>
{
    private const string Undo = ".msg .undo", Dialog = "dialog.undo-box[open]", Go = Dialog + " .btn.primary", Bubbles = "[...document.querySelectorAll('.history .msg .body')].map(b => b.innerText.trim()).join('|')";
    private RoomHub Hub => app.Services.GetRequiredService<RoomHub>();
    private string Ws(string name) => Path.Combine(app.Dir, "ws", name);
    private Task<ChatPage> OpenAsync(Room room, int width = 1440) => browser.OpenAsync(app.NewUrl("/Room/" + room.Id), width, 900, ".history .msg");
    private static async Task ShotAsync(ChatPage page, string name)
    {
        if (Environment.GetEnvironmentVariable("HB_SHOTS") is { } shots) await page.ScreenshotAsync(Path.Combine(shots, name));
    }

    private async Task<Room> TalkAsync(string title, params string[] said)
    {
        var room = app.Store.Create("ws", PermissionLevel.Read, "opus", title);
        foreach (var text in said)
        {
            Assert.Null(Hub.Send(room.Id, text));
            await IdleAsync(room);
        }
        return room;
    }

    private async Task IdleAsync(Room room)
    {
        var until = DateTime.UtcNow + ChatPage.TurnWait;
        while (Hub.IsBusy(room.Id))
        {
            Assert.True(DateTime.UtcNow < until, "방이 풀리지 않음");
            await Task.Delay(50);
        }
    }

    [ReactFact]
    public async Task Undo_ShowsWhatGoesBack_ThenRedo_ThenNewWordsEndIt()
    {
        var room = await TalkAsync("되돌리기", "edit u1.txt=one u2.txt=one", "edit u1.txt=two u2.txt=two u3.txt=two");
        File.WriteAllText(Ws("u2.txt"), "내가 고침");
        await using var page = await OpenAsync(room);
        await page.WaitForAsync($"document.querySelectorAll('{Undo}').length === 1", "단추 하나");
        Assert.True(await page.EvalAsync<bool>("[...document.querySelectorAll('.history .msg.conductor')].at(-1).querySelector('.undo') !== null")); // 마지막 답에

        // 취소하면 그대로
        await ClickAsync(page, Undo);
        await page.WaitForAsync($"document.querySelector('{Go}:not(:disabled)')", "확인 창", ChatPage.TurnWait);
        var text = await page.EvalAsync<string>($"document.querySelector('{Dialog}').innerText");
        Assert.Matches(@"(?s)돌아가는 파일 2개.*u1\.txt.*u3\.txt.*그대로 두는 파일 1개 — 이 답이 쓴 내용 그대로인지 확인되지 않아요.*u2\.txt", text);
        await ShotAsync(page, "undo-dialog.png");
        await ClickAsync(page, Dialog + " .picker-row .btn");
        await page.WaitForAsync($"!document.querySelector('{Dialog}')", "닫힘");
        Assert.Equal("two", File.ReadAllText(Ws("u1.txt")));

        await ClickAsync(page, Undo);
        await page.WaitForAsync($"document.querySelector('{Go}:not(:disabled)')", "확인 창", ChatPage.TurnWait);
        await ClickAsync(page, Go);
        await page.WaitForAsync("document.querySelector('.undone')", "되살리기 줄", ChatPage.TurnWait);
        await page.WaitForAsync($"{Bubbles} === 'edit u1.txt=one u2.txt=one|edited'", "걷어낸 대화");
        Assert.Contains("답 하나를 되돌렸어요 · 파일 2개를 돌렸고 1개는 건너뛰었어요", await page.EvalAsync<string>("document.querySelector('.undone').innerText"));
        Assert.Equal(("one", "내가 고침", false), (File.ReadAllText(Ws("u1.txt")), File.ReadAllText(Ws("u2.txt")), File.Exists(Ws("u3.txt"))));
        // 내 말은 입력칸으로 (비어 있었으므로)
        Assert.Equal("edit u1.txt=two u2.txt=two u3.txt=two", await InputAsync(page));
        await ShotAsync(page, "undo-done.png");

        await ClickAsync(page, ".undone .link");
        await page.WaitForAsync($"!document.querySelector('.undone') && document.querySelectorAll('.history .msg').length === 4", "되살림", ChatPage.TurnWait);
        Assert.Equal("two", File.ReadAllText(Ws("u1.txt")));

        // 파일은 두고 대화만. 입력칸에 쓰던 글은 건드리지 않는다
        await TypeAsync(page, Input, "쓰던 글");
        await page.WaitForAsync($"document.querySelector('{Undo}')", "단추");
        await ClickAsync(page, Undo);
        await page.WaitForAsync($"document.querySelector('{Go}:not(:disabled)')", "확인 창", ChatPage.TurnWait);
        await ClickAsync(page, Dialog + " input[name=files]");
        await ClickAsync(page, Go);
        await page.WaitForAsync("document.querySelector('.undone')", "되살리기 줄", ChatPage.TurnWait);
        Assert.Equal("two", File.ReadAllText(Ws("u1.txt")));
        Assert.Equal("쓰던 글", await InputAsync(page));
        Assert.Equal("답 하나를 되돌렸어요", (await page.EvalAsync<string>("document.querySelector('.undone').firstChild.textContent")).Trim());

        // 새 말을 보내면 되살리기 줄이 사라지고, 새 답이 읽은 말로 표시된다
        await IdleAsync(room);
        Assert.Null(Hub.Send(room.Id, "edit"));
        await page.WaitForAsync($"!document.querySelector('.undone') && {Bubbles} === 'edit u1.txt=one u2.txt=one|edited|edit|edited'", "새 답", ChatPage.TurnWait);
        var transcripts = app.Services.GetRequiredService<ChatTranscripts>();
        var until = DateTime.UtcNow + ChatPage.TurnWait;
        while (app.Store.Get(room.Id) is { } now && (now.ReadUpTo ?? 0) < RoomList.LastLine(transcripts.Read(now.SessionId)))
        {
            Assert.True(DateTime.UtcNow < until, $"읽음 {now.ReadUpTo}");
            await Task.Delay(100);
        }
        page.AssertNoErrors();
    }

    /// <summary>되돌릴 때 앱이 입력칸에 넣은 말은 그 말을 되살리면 비운다. 아직 되돌린 채인 말이거나 (글이 같아도) 내가 쓴 글이면 둔다.</summary>
    [ReactFact]
    public async Task Redo_ClearsTheOfferedWords_OnlyWhenUntouched()
    {
        const string said = "edit d1.txt=one"; // 두 번 같은 말
        var room = await TalkAsync("되살리면 비우기", "edit", said, said);
        await using var page = await OpenAsync(room);
        await UndoAsync(page, "답 하나를");
        await UndoAsync(page, "답 2개를");
        Assert.Equal(said, await InputAsync(page));

        await RedoAsync(page, left: "답 하나를");
        Assert.Equal(said, await InputAsync(page)); // 이 말은 아직 되돌린 채다
        await RedoAsync(page);
        Assert.Equal("", await InputAsync(page));

        await UndoAsync(page, "답 하나를");
        await TypeAsync(page, Input, "고쳤다가");
        await TypeAsync(page, Input, said);
        await RedoAsync(page);
        Assert.Equal(said, await InputAsync(page));
        page.AssertNoErrors();
    }

    private const string Input = ".composer textarea";
    private static Task<string> InputAsync(ChatPage page) => page.EvalAsync<string>($"document.querySelector('{Input}').value");

    private static async Task UndoAsync(ChatPage page, string line)
    {
        await page.WaitForAsync($"document.querySelector('{Undo}')", "단추", ChatPage.TurnWait);
        await ClickAsync(page, Undo);
        await page.WaitForAsync($"document.querySelector('{Go}:not(:disabled)')", "확인 창", ChatPage.TurnWait);
        await ClickAsync(page, Go);
        await page.WaitForAsync($"!document.querySelector('{Dialog}') && document.querySelector('.undone')?.innerText.includes('{line}')", "되살리기 줄", ChatPage.TurnWait);
    }

    /// <summary>
    /// 되살리고, 화면이 그 답을 다 처리하고 되살리기 줄도 바뀔 때까지 기다린다 — 둘은 어느 쪽이 먼저일지 모른다.
    /// left는 아직 되돌린 채인 줄의 글, 없으면 줄이 사라진다.
    /// </summary>
    private static async Task RedoAsync(ChatPage page, string? left = null)
    {
        await page.EvalAsync("""
            (() => {
              const real = window.fetch;
              window.redone = false;
              window.fetch = async (url, init) => {
                const res = await real(url, init);
                if (String(url).includes('handler=Redo')) {
                  window.fetch = real;
                  const json = res.json.bind(res);
                  res.json = async () => { const got = await json(); setTimeout(() => { window.redone = true; }); return got; };
                }
                return res;
              };
            })()
            """);
        await ClickAsync(page, ".undone .link");
        var line = left is null ? "!document.querySelector('.undone')" : $"document.querySelector('.undone')?.innerText.includes('{left}')";
        await page.WaitForAsync($"window.redone && {line}", "되살림", ChatPage.TurnWait);
    }

    /// <summary>답이 없는 말(중지 · 실패)에는 그 내 말에 단추가 온다. 답하는 중 · Codex 방 · 휴지통에는 없다.</summary>
    [ReactFact]
    public async Task Button_OnlyWhereTheLastAnswerCanBeUndone()
    {
        var stopped = app.Room("중지", ChatApp.User("하나", 0), ChatApp.Conductor("답", 1), ChatApp.User("둘", 2));
        await using (var page = await OpenAsync(stopped))
        {
            await page.WaitForAsync($"document.querySelectorAll('{Undo}').length === 1", "단추");
            Assert.Equal("둘", await page.EvalAsync<string>($"document.querySelector('{Undo}').closest('.msg').querySelector('.body').innerText.trim()"));
            Hub.Send(stopped.Id, "sleep");
            await page.WaitForAsync($"!document.querySelector('{Undo}')", "답하는 중", ChatPage.TurnWait);
            Hub.Stop(stopped.Id);
            await page.WaitForAsync($"document.querySelector('{Undo}')", "멈춘 뒤", ChatPage.TurnWait);
            page.AssertNoErrors();
        }
        app.Store.Update(stopped.Id, r => r with { DeletedAt = DateTimeOffset.Now });
        await using var trashed = await OpenAsync(stopped);
        await trashed.WaitForAsync("document.querySelector('.banner')", "휴지통");
        Assert.Equal(0, await trashed.EvalAsync<int>($"document.querySelectorAll('{Undo}').length"));

        var codex = app.Store.Create("ws", PermissionLevel.Read, "", "코덱스", shape: r => r with { Engine = RoomEngines.Codex });
        var log = new CodexChatLog(() => app.Services.GetRequiredService<IOptions<ChatOptions>>().Value.DataFolder);
        Assert.Null(log.Append(codex.SessionId, CodexChatLog.User, "q"));
        await using var other = await OpenAsync(codex);
        Assert.Equal(0, await other.EvalAsync<int>($"document.querySelectorAll('{Undo}').length"));
    }

    /// <summary>못 되돌리면 까닭을 창에 보이고 아무것도 바꾸지 않는다 — uuid가 없는 옛 기록.</summary>
    [ReactFact]
    public async Task Refusal_IsShownInTheDialog()
    {
        var room = app.Room("옛 기록", ChatApp.User("하나", 0), ChatApp.Conductor("답", 1));
        await using var page = await OpenAsync(room, 420);
        await page.WaitForAsync($"document.querySelector('{Undo}')", "단추");
        await ClickAsync(page, Undo);
        await page.WaitForAsync($"document.querySelector('{Dialog} [role=alert]')?.textContent === '되돌릴 답이 없어요.'", "까닭", ChatPage.TurnWait);
        Assert.True(await page.EvalAsync<bool>($"document.querySelector('{Go}').disabled"));
        Assert.True(await page.EvalAsync<bool>($"(() => {{ const r = document.querySelector('{Dialog}').getBoundingClientRect(); return r.left >= 0 && r.right <= innerWidth; }})()"));
        await ShotAsync(page, "undo-refused.png");
    }
}
