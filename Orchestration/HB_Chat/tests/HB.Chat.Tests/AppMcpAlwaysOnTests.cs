using System.Net;
using System.Text.Json.Nodes;
using HB.Chat;
using HB.Chat.Pages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HB.Chat.Tests;

/// <summary>
/// 앱 서버 '모든 방 기본 켬' 화면 흐름: 설정에서 켜면 방 연결 탭에 켜진 채로 보이고, 방에서 끄면 그 방 McpOff에만 남고(McpExtra는 그대로),
/// 다시 켜면 McpOff에서 빠지고, 설정에서 끄면 다시 꺼진 채로 보인다. 앱 서버 목록을 바꾸므로 따로 띄운 앱을 쓴다.
/// </summary>
public sealed class AppMcpAlwaysOnTests(ChatApp app) : IClassFixture<ChatApp>
{
    [Fact]
    public async Task AlwaysOn_SettingsTurnsOnEveryRoom_RoomCanTurnItOffAlone()
    {
        var store = app.Services.GetRequiredService<IOptions<ChatOptions>>().Value.AppMcp!;
        Assert.Null(store.Add("Rider", JsonNode.Parse("""{"type":"http","url":"http://127.0.0.1:1/stream"}""")!.AsObject()));
        var room = app.Store.Create("ws", PermissionLevel.Read, "opus", "기본 켬 방");
        using var client = new AppClient(app);
        async Task<ConnectionJson> Rider() => (await client.GetAsync<ConnectionsJson>($"/Room/{room.Id}?handler=ConnectionsJson")).Connections.Single(c => c.Name == "Rider");

        var rider = await Rider();
        Assert.Equal((false, false), (rider.On, rider.AlwaysOn));

        Assert.StartsWith("모든 방에 기본으로 켰습니다", (await client.DoneAsync("/Settings?handler=McpAlwaysOn", ("name", "Rider"), ("on", "true"))).Text);
        rider = await Rider();
        Assert.Equal((true, true), (rider.On, rider.AlwaysOn));
        Assert.Empty(app.Store.Get(room.Id)!.McpExtra); // 방 기록은 그대로 — 실행 때 계산

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/Room/{room.Id}?handler=McpToggle", ("name", "rider"), ("on", "false"))).Code);
        Assert.Equal(["Rider"], app.Store.Get(room.Id)!.McpOff);
        Assert.False((await Rider()).On);

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/Room/{room.Id}?handler=McpToggle", ("name", "Rider"), ("on", "true"))).Code);
        Assert.Empty(app.Store.Get(room.Id)!.McpOff);
        Assert.Empty(app.Store.Get(room.Id)!.McpExtra);
        Assert.True((await Rider()).On);

        Assert.StartsWith("모든 방 기본 켬을 껐습니다", (await client.DoneAsync("/Settings?handler=McpAlwaysOn", ("name", "Rider"), ("on", "false"))).Text);
        rider = await Rider();
        Assert.Equal((false, false), (rider.On, rider.AlwaysOn));
    }

    /// <summary>앱 서버를 빼면 켠 방의 McpExtra와 함께, 방에서 기본 켬을 끈 기록(McpOff, 대소문자 달라도)도 지운다. 다른 끈 연결은 그대로.</summary>
    [Fact]
    public async Task RemoveMcp_ClearsRoomOffAndExtra_OfThatNameOnly()
    {
        var store = app.Services.GetRequiredService<IOptions<ChatOptions>>().Value.AppMcp!;
        Assert.Null(store.Add("Zed", JsonNode.Parse("""{"command":"zed"}""")!.AsObject()));
        var off = app.Store.Create("ws", PermissionLevel.Command, "opus", "끈 방");
        app.Store.Update(off.Id, r => r with { McpOff = ["zed", "hb-chat"] });
        var on = app.Store.Create("ws", PermissionLevel.Command, "opus", "켠 방");
        app.Store.Update(on.Id, r => r with { McpExtra = ["Zed", "other"] });
        using var client = new AppClient(app);

        Assert.StartsWith("MCP 서버를 목록에서 뺐고", (await client.DoneAsync("/Settings?handler=RemoveMcp", ("name", "Zed"))).Text);
        Assert.Equal(["hb-chat"], app.Store.Get(off.Id)!.McpOff);
        Assert.Equal(["other"], app.Store.Get(on.Id)!.McpExtra);
    }
}
