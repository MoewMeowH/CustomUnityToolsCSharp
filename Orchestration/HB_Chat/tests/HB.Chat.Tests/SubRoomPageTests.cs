using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using HB.Chat;
using HB.Chat.Pages;
using Microsoft.Extensions.DependencyInjection;

namespace HB.Chat.Tests;

/// <summary>화면이 부르는 하위 방 처리기: 새로 만들기 · 넣기 · 빼기 · 고를 방 목록.</summary>
public sealed class SubRoomPageTests(ChatApp app) : IClassFixture<ChatApp>
{
    private readonly HttpClient _client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true }) { BaseAddress = app.BaseAddress };

    private async Task<(HttpStatusCode Code, string Text)> Post(string url, params (string Key, string Value)[] form)
    {
        var token = Regex.Match(await _client.GetStringAsync("/"), "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent([new("__RequestVerificationToken", token), .. form.Select(f => new KeyValuePair<string, string>(f.Key, f.Value))]),
        };
        req.Headers.Add("Origin", app.BaseAddress.GetLeftPart(UriPartial.Authority));
        using var res = await _client.SendAsync(req);
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    private Room Make(string title, PermissionLevel level = PermissionLevel.Command) => app.Store.Create("ws", level, "opus", title);

    private IReadOnlyList<Room> Subs(Room lead) => app.Services.GetRequiredService<RoomHub>().SubRooms(lead.Id);

    [Fact]
    public async Task SubNew_TakesLeadSettings_NeedsTitle()
    {
        var lead = app.Store.Create("ws", PermissionLevel.App, "sonnet", "총괄", effort: "high", shape: r => r with { AskRunMode = true, McpOff = ["hb-orchestration"] });
        var url = $"/Room/{lead.Id}?handler=SubNew";
        Assert.Equal((HttpStatusCode.BadRequest, "하위 방 제목을 적어 주세요."), await Post(url, ("title", " ")));
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(url, ("title", new string('가', 201)))).Code);
        Assert.Empty(Subs(lead));
        Assert.Equal(HttpStatusCode.OK, (await Post(url, ("title", " 화면 "))).Code);
        var sub = Assert.Single(Subs(lead));
        Assert.Equal(("화면", "ws", PermissionLevel.App, "sonnet", "medium", true), (sub.Title, sub.Workspace, sub.Level, sub.Model, sub.Effort, sub.AskRunMode));
        Assert.Equal("hb-orchestration", Assert.Single(sub.McpOff!));
        Assert.Null(sub.LastRunAt);

        Assert.Contains("하위 방에는", (await Post($"/Room/{sub.Id}?handler=SubNew", ("title", "하위의 하위"))).Text);
        Assert.Equal(HttpStatusCode.NotFound, (await Post("/Room/ffffffffffff?handler=SubNew", ("title", "x"))).Code);
    }

    /// <summary>워크트리 하위 방: 저장소가 아니면 만들지 않고, 저장소면 자기 브랜치로.</summary>
    [Fact]
    public async Task SubNew_Worktree()
    {
        var lead = Make("워크트리 총괄");
        var url = $"/Room/{lead.Id}?handler=SubNew";
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(url, ("title", "가"), ("worktree", "true"))).Code);
        Assert.Empty(Subs(lead));
        var ws = Path.Combine(app.Dir, "ws");
        TestGit.Init(ws);
        try
        {
            TestGit.Run(ws, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-q", "--allow-empty", "-m", "first");
            Assert.Equal("""{"ok":true}""", (await Post(url, ("title", "가"), ("worktree", "true"))).Text);
            var sub = Assert.Single(Subs(lead));
            Assert.Equal($"hbchat/{sub.Worktree!.Id}", sub.Worktree.Branch);
            Assert.Equal(lead.Id, sub.Lead);
        }
        finally { TestGit.Delete(Path.Combine(ws, ".git")); }
    }

    [Fact]
    public async Task LinkAndUnlink_ReturnWhyNot()
    {
        var (lead, room) = (Make("총괄"), Make("쓰던 방"));
        Assert.Equal(HttpStatusCode.OK, (await Post($"/Room/{lead.Id}?handler=SubLink", ("room", room.Id))).Code);
        Assert.Equal(lead.Id, app.Store.Get(room.Id)!.Lead);
        var again = await Post($"/Room/{lead.Id}?handler=SubLink", ("room", room.Id));
        Assert.Equal((HttpStatusCode.BadRequest, "이미 이 방에 딸린 하위 방입니다."), again);
        Assert.Equal(HttpStatusCode.OK, (await Post($"/Room/{lead.Id}?handler=SubUnlink", ("room", room.Id))).Code);
        Assert.Null(app.Store.Get(room.Id)!.Lead);
        Assert.Equal(HttpStatusCode.NotFound, (await Post($"/Room/{lead.Id}?handler=SubUnlink", ("room", "../x"))).Code);
        Assert.Equal(HttpStatusCode.NotFound, (await Post($"/Room/{lead.Id}?handler=SubLink")).Code);
    }

    /// <summary>총괄 방 안내는 하위 방이 있는 동안만 — 넣고 뺀 다음 말에 바뀐 규칙이 한 번 붙는다.</summary>
    [Fact]
    public async Task LeadRules_FollowSubs()
    {
        const string mine = "이 방은 하위 방이 딸린 총괄 방이다";
        var hub = app.Services.GetRequiredService<RoomHub>();
        var (lead, room) = (Make("안내 총괄"), Make("안내 하위"));
        var ch = hub.Subscribe(lead.Id);
        async Task<string> Echo()
        {
            hub.Send(lead.Id, "echo");
            using var cts = new CancellationTokenSource(ChatPage.TurnWait);
            string? text = null;
            await foreach (var ev in ch.Reader.ReadAllAsync(cts.Token))
            {
                if (ev.Kind == "end") text = ev.Text;
                if (ev.Kind == "idle") break;
            }
            return text!;
        }
        Assert.DoesNotContain("system-reminder", await Echo());
        Assert.Null(hub.Link(lead.Id, room.Id));
        Assert.Contains(mine, await Echo());
        Assert.DoesNotContain("system-reminder", await Echo());
        Assert.Null(hub.Unlink(lead.Id, room.Id));
        var after = await Echo();
        Assert.Contains("system-reminder", after);
        Assert.DoesNotContain(mine, after);
    }

    /// <summary>고를 방: 넣을 수 있는 것 먼저, 못 넣는 것은 까닭과 함께, 자기 자신 · 이미 딸린 방 · 휴지통은 없다. 새 방 화면은 권한만으로 본다.</summary>
    [Fact]
    public async Task SubPick_ShowsReasons()
    {
        var lead = Make("고르기 총괄");
        var (free, high, mine, trashed) = (Make("넣을 방"), Make("센 방", PermissionLevel.App), Make("이미 딸린 방"), Make("버린 방"));
        app.Store.Update(mine.Id, r => r with { IsSub = true, Lead = lead.Id });
        app.Store.Update(trashed.Id, r => r with { DeletedAt = DateTimeOffset.Now });
        async Task<List<SubPickJson>> Pick(string query) => (await _client.GetFromJsonAsync<List<SubPickJson>>("/?handler=SubPickJson" + query))!;
        string? Why(List<SubPickJson> list, Room r) => list.Single(p => p.Id == r.Id).Why;

        var picks = await Pick("&lead=" + lead.Id);
        Assert.Null(Why(picks, free));
        Assert.Contains("높습니다", Why(picks, high));
        Assert.DoesNotContain(picks, p => p.Id == lead.Id || p.Id == mine.Id || p.Id == trashed.Id);
        Assert.Equal(picks.Select(p => p.Why is not null).Order(), picks.Select(p => p.Why is not null));

        var fresh = await Pick("&level=App");
        Assert.Null(Why(fresh, high));
        Assert.Contains("다른 총괄 방", Why(fresh, mine));
        Assert.Contains("하위 방을 둔 방", Why(fresh, lead));
        Assert.Contains("높습니다", Why(await Pick("&level=Read"), free));
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/?handler=SubPickJson&lead=ffffffffffff")).StatusCode);
    }
}
