using System.Net;
using System.Text.RegularExpressions;
using HB.Chat;
using Microsoft.Extensions.DependencyInjection;

namespace HB.Chat.Tests;

/// <summary>앱에서 방을 완전히 지울 때(휴지통 화면 · 30일 정리) 파일과 함께 메모리 · 프로세스로 쥔 것도 놓는지, 갈래가 설정을 한 번에 이어받는지.</summary>
public sealed class RoomRemoverTests(ChatApp app) : IClassFixture<ChatApp>
{
    private string Data => Path.Combine(app.Dir, "data");

    /// <summary>터미널이 도는 폴더를 첨부 폴더로 — 끝내지 않고 지우면 폴더가 잡혀 남는다.</summary>
    private (Room Room, IReadOnlyList<string> Files, TerminalSession Terminal) RoomInUse(TimeSpan trashedAgo)
    {
        var room = app.Room("지울 방", ChatApp.User("안녕", 1));
        var files = RoomListTests.WriteRoomFiles(Data, room);
        Assert.NotNull(app.Services.GetRequiredService<ChatTranscripts>().Read(room.SessionId));
        app.Services.GetRequiredService<RoomEdits>().Add(room.Id, Path.Combine(app.Dir, "ws", "a.txt"), "Edit");
        Assert.Null(app.Services.GetRequiredService<Terminals>().Start(room.Id, "web", "ping -n 60 127.0.0.1", files[0], out var terminal));
        app.Store.Update(room.Id, r => r with { DeletedAt = DateTimeOffset.Now - trashedAgo });
        return (room, files, terminal!);
    }

    private void AssertGone((Room Room, IReadOnlyList<string> Files, TerminalSession Terminal) was)
    {
        Assert.Null(app.Store.Get(was.Room.Id));
        Assert.True(SpinWait.SpinUntil(() => !was.Terminal.Running, TimeSpan.FromSeconds(10)));
        Assert.Empty(app.Services.GetRequiredService<Terminals>().List(was.Room.Id));
        Assert.Empty(app.Services.GetRequiredService<RoomEdits>().For(was.Room.Id));
        Assert.All(was.Files, f => Assert.False(Path.Exists(f), f));
        Assert.True(File.Exists(app.TranscriptPath(was.Room.SessionId))); // Claude 세션 기록은 남긴다
    }

    private async Task<HttpStatusCode> Post(string url, params KeyValuePair<string, string>[] form)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = app.BaseAddress };
        var token = Regex.Match(await client.GetStringAsync("/?trash=1"), "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;
        using var post = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent([new("__RequestVerificationToken", token), .. form]) };
        post.Headers.Add("Origin", app.BaseAddress.GetLeftPart(UriPartial.Authority));
        using var res = await client.SendAsync(post);
        return res.StatusCode;
    }

    [Fact]
    public async Task TrashPage_DeletesRoomInUse()
    {
        var room = RoomInUse(TimeSpan.Zero);
        Assert.Equal(HttpStatusCode.Redirect, await Post("/?handler=DeleteTrash", new KeyValuePair<string, string>("id", room.Room.Id)));
        AssertGone(room);
    }

    [Fact]
    public async Task Fork_CarriesSettings_InOneSave()
    {
        var source = app.Room("원래 방", ChatApp.User("안녕", 1));
        app.Store.Update(source.Id, r => r with
        {
            StickerPack = "pack", Effort = "high", McpExtra = ["aimem"], McpOff = ["hb-chat"], UnityProject = "6.3", AttachFrom = ["0123456789ab"],
            AskRunMode = true, Chrome = true, Peers = true,
        });
        Assert.Equal(HttpStatusCode.OK, await Post($"/Room/{source.Id}?handler=Fork"));

        var fork = Assert.Single(app.Store.All(), r => r.ForkOf == source.SessionId);
        Assert.Equal(("pack", "high", "6.3", true), (fork.StickerPack, fork.Effort, fork.UnityProject, fork.AskRunMode));
        Assert.Equal(["aimem"], fork.McpExtra);
        Assert.Equal(["hb-chat"], fork.McpOff);
        Assert.Equal(["0123456789ab", source.Id], fork.AttachFrom);
        Assert.False(fork.Chrome || fork.Peers); // 이어받지 않는다
        // 저장 한 번: 바로 앞 저장 상태에는 갈래가 없다 (설정이 빠진 갈래가 디스크에 있던 때가 없다)
        Assert.DoesNotContain(fork.Id, File.ReadAllText(Path.Combine(Data, "rooms.json.prev")));
    }

    /// <summary>/clear: 하위 방의 새 대화가 보고를 잇고, 총괄 방의 새 대화가 하위 방들의 총괄이 된다. 어느 쪽도 저절로 깨우지 않는다. 갈래는 제한만 남고 관계는 없다.</summary>
    [Fact]
    public async Task Clear_MovesRelation_ForkDoesNot()
    {
        var lead = app.Room("총괄", ChatApp.User("총괄 말", 1));
        var sub = app.Room("하위", ChatApp.User("하위 말", 1));
        var report = new RoomReport("r1", RoomReportKind.Done, "보고", DateTimeOffset.Now);
        app.Store.Update(lead.Id, r => r with { WakeOff = true, ReportsStopped = true });
        app.Store.Update(sub.Id, r => r with { IsSub = true, Lead = lead.Id, Report = report });

        var before = app.Store.All().Select(r => r.Id).ToHashSet();
        Assert.Equal(HttpStatusCode.OK, await Post($"/Room/{sub.Id}?handler=Fork"));
        var fork = Assert.Single(app.Store.All(), r => !before.Contains(r.Id));
        Assert.Equal((RoomRole.DetachedSub, (string?)null, (RoomReport?)null), (fork.Role, fork.Lead, fork.Report));

        before.Add(fork.Id);
        Assert.Equal(HttpStatusCode.OK, await Post($"/Room/{sub.Id}?handler=NewSession"));
        var fresh = Assert.Single(app.Store.All(), r => !before.Contains(r.Id));
        Assert.Equal((RoomRole.Sub, lead.Id, report), (fresh.Role, fresh.Lead, fresh.Report));
        var old = app.Store.Get(sub.Id)!;
        Assert.Equal((RoomRole.DetachedSub, (string?)null, (RoomReport?)null), (old.Role, old.Lead, old.Report));

        before.Add(fresh.Id);
        Assert.Equal(HttpStatusCode.OK, await Post($"/Room/{lead.Id}?handler=NewSession"));
        var freshLead = Assert.Single(app.Store.All(), r => !before.Contains(r.Id));
        Assert.Equal((RoomRole.Normal, true), (freshLead.Role, freshLead.WakeOff));
        Assert.Equal((freshLead.Id, report), (app.Store.Get(fresh.Id)!.Lead, app.Store.Get(fresh.Id)!.Report));
        Assert.Null(app.Store.Get(old.Id)!.Lead);
        Assert.True(freshLead.ReportsStopped);
        // 옮기기는 저장 한 번: 바로 앞 저장 상태에서는 하위 방이 아직 옛 총괄 방에 있다
        Assert.Equal(lead.Id, new RoomStore(Copy("rooms.json.prev")).Get(fresh.Id)!.Lead);
    }

    private string Copy(string name)
    {
        var copy = Path.Combine(app.Dir, "copy-" + name + ".json");
        File.Copy(Path.Combine(Data, name), copy, overwrite: true);
        return copy;
    }

    /// <summary>/clear를 하위 방에서: 옮길 두 방이 한 번에 저장된다. 백그라운드 작업이 남았으면 그 결과가 옛 방에서 나오므로 거절한다.</summary>
    [Fact]
    public async Task Clear_SubRoom_OneSave_RefusedWhileResting()
    {
        var lead = app.Room("총괄", ChatApp.User("총괄 말", 1));
        var sub = app.Room("하위", ChatApp.User("하위 말", 1));
        app.Store.Update(sub.Id, r => r with { IsSub = true, Lead = lead.Id });
        var before = app.Store.All().Select(r => r.Id).ToHashSet();
        Assert.Equal(HttpStatusCode.OK, await Post($"/Room/{sub.Id}?handler=NewSession"));
        var fresh = Assert.Single(app.Store.All(), r => !before.Contains(r.Id));
        var previous = new RoomStore(Copy("rooms.json.prev"));
        Assert.Equal((lead.Id, (string?)null), (previous.Get(sub.Id)!.Lead, previous.Get(fresh.Id)!.Lead));

        var hub = app.Services.GetRequiredService<RoomHub>();
        Assert.Null(hub.Send(fresh.Id, "bghang"));
        Assert.True(SpinWait.SpinUntil(() => !hub.IsBusy(fresh.Id) && hub.HasRestingTasks(fresh.Id), TimeSpan.FromSeconds(20)));
        Assert.Equal(HttpStatusCode.BadRequest, await Post($"/Room/{fresh.Id}?handler=NewSession"));
        Assert.Equal(lead.Id, app.Store.Get(fresh.Id)!.Lead);
        hub.Stop(fresh.Id);
    }

    /// <summary>휴지통에서 되살리면 (방 화면 · 휴지통 화면) 그동안 못 전한 보고를 전한다.</summary>
    [Theory]
    [InlineData("/Room/{0}?handler=Restore", true)]
    [InlineData("/Room/{0}?handler=Restore", false)]
    [InlineData("/?handler=Restore&id={0}", true)]
    public async Task Restore_DeliversWaitingReport(string url, bool leadTrashed)
    {
        var lead = app.Room("총괄", ChatApp.User("총괄 말", 1));
        var sub = app.Room("하위", ChatApp.User("하위 말", 1));
        app.Store.Update(sub.Id, r => r with { IsSub = true, Lead = lead.Id, Report = new("r-" + sub.Id, RoomReportKind.Done, "보고", DateTimeOffset.Now) });
        var trashed = leadTrashed ? lead.Id : sub.Id;
        app.Store.Update(trashed, r => r with { DeletedAt = DateTimeOffset.Now });
        await Post(string.Format(url, trashed));
        Assert.Null(app.Store.Get(trashed)!.DeletedAt);
        Assert.True(SpinWait.SpinUntil(() => app.Store.Get(sub.Id)!.Report!.DeliveredAt is not null, TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public void Purge_DeletesRoomInUse()
    {
        var room = RoomInUse(TimeSpan.FromDays(31));
        Assert.Contains(room.Room.Id, app.Services.GetRequiredService<RoomRemover>().Purge(DateTimeOffset.Now));
        AssertGone(room);
    }
}
