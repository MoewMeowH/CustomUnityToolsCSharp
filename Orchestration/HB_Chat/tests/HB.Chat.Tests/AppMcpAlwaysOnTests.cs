using System.Net;
using System.Text.Json.Nodes;
using HB.Chat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HB.Chat.Tests;

/// <summary>
/// 앱 서버 '모든 방 기본 켬' 화면 흐름: 설정에서 켜면 방 연결 탭에 켜진 채로 보이고, 방에서 끄면 그 방 McpOff에만 남고(McpExtra는 그대로),
/// 다시 켜면 McpOff에서 빠지고, 설정에서 끄면 다시 꺼진 채로 보인다. 앱 서버 목록을 바꾸므로 따로 띄운 앱을 쓴다.
/// </summary>
public sealed class AppMcpAlwaysOnTests(ChatApp app) : IClassFixture<ChatApp>
{
    private HttpClient Client() => new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true }) { BaseAddress = app.BaseAddress };

    private string Origin => app.BaseAddress.GetLeftPart(UriPartial.Authority);

    private string _token = "";

    private async Task<HttpResponseMessage> Post(HttpClient client, string url, params (string Key, string Value)[] form)
    {
        if (_token.Length == 0)
            _token = System.Text.RegularExpressions.Regex.Match(await client.GetStringAsync("/Settings"),
                "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent([new("__RequestVerificationToken", _token), .. form.Select(f => new KeyValuePair<string, string>(f.Key, f.Value))]),
        };
        req.Headers.Add("Origin", Origin);
        return await client.SendAsync(req);
    }

    private static bool SwitchOn(string side, string name)
    {
        var at = side.IndexOf($"data-mcp=\"{name}\"", StringComparison.Ordinal);
        Assert.True(at >= 0, $"{name} 줄이 없음");
        var tag = side[side.LastIndexOf('<', at)..side.IndexOf('>', at)];
        return tag.Contains("checked", StringComparison.Ordinal);
    }

    [Fact]
    public async Task AlwaysOn_SettingsTurnsOnEveryRoom_RoomCanTurnItOffAlone()
    {
        var store = app.Services.GetRequiredService<IOptions<ChatOptions>>().Value.AppMcp!;
        Assert.Null(store.Add("Rider", JsonNode.Parse("""{"type":"http","url":"http://127.0.0.1:1/stream"}""")!.AsObject()));
        var room = app.Store.Create("ws", PermissionLevel.Read, "opus", "기본 켬 방");
        using var client = Client();
        async Task<string> Side() => WebUtility.HtmlDecode(await client.GetStringAsync($"/Room/{room.Id}?handler=Side"));

        Assert.False(SwitchOn(await Side(), "Rider"));

        using (var res = await Post(client, "/Settings?handler=McpAlwaysOn", ("name", "Rider"), ("on", "true")))
            Assert.Equal("/Settings?done=mcp-always-on", res.Headers.Location?.OriginalString);
        var side = await Side();
        Assert.True(SwitchOn(side, "Rider"));
        Assert.Contains("모든 방 기본 켬 (설정)", side);
        Assert.Empty(app.Store.Get(room.Id)!.McpExtra); // 방 기록은 그대로 — 실행 때 계산

        using (var res = await Post(client, $"/Room/{room.Id}?handler=McpToggle", ("name", "rider"), ("on", "false")))
            Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        Assert.Equal(["Rider"], app.Store.Get(room.Id)!.McpOff);
        Assert.False(SwitchOn(await Side(), "Rider"));

        using (var res = await Post(client, $"/Room/{room.Id}?handler=McpToggle", ("name", "Rider"), ("on", "true")))
            Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        Assert.Empty(app.Store.Get(room.Id)!.McpOff);
        Assert.Empty(app.Store.Get(room.Id)!.McpExtra);
        Assert.True(SwitchOn(await Side(), "Rider"));

        using (var res = await Post(client, "/Settings?handler=McpAlwaysOn", ("name", "Rider"), ("on", "false")))
            Assert.Equal("/Settings?done=mcp-always-off", res.Headers.Location?.OriginalString);
        side = await Side();
        Assert.False(SwitchOn(side, "Rider"));
        Assert.DoesNotContain("모든 방 기본 켬 (설정)", side);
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
        using var client = Client();

        using (var res = await Post(client, "/Settings?handler=RemoveMcp", ("name", "Zed")))
            Assert.Equal("/Settings?done=mcp-removed", res.Headers.Location?.OriginalString);
        Assert.Equal(["hb-chat"], app.Store.Get(off.Id)!.McpOff);
        Assert.Equal(["other"], app.Store.Get(on.Id)!.McpExtra);
    }
}
