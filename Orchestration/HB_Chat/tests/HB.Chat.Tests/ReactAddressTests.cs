using System.Net;
using HB.Chat;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;

namespace HB.Chat.Tests;

/// <summary>같은 주소를 그냥 열면 React 화면을, 요청 · 폼은 Razor 페이지 처리기가 받는지.</summary>
public sealed class ReactAddressTests(ChatApp app) : IClassFixture<ChatApp>
{
    private const string React = "<div id=\"root\">";
    private readonly HttpClient _client = new(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = app.BaseAddress };

    private async Task<(HttpStatusCode Status, bool React)> OpenAsync(string path)
    {
        var res = await _client.GetAsync(path);
        return (res.StatusCode, (await res.Content.ReadAsStringAsync()).Contains(React));
    }

    [ReactFact]
    public async Task PlainOpen_GivesReact()
    {
        var room = app.Room("주소");
        foreach (var path in new[] { "/", "/?trash=1", "/?new=1", "/Settings", "/settings/", "/Settings?done=theme", $"/Room/{room.Id}", $"/room/{room.Id}/", $"/Room/{room.Id}?view=mini" })
            Assert.Equal((path, (HttpStatusCode.OK, true)), (path, await OpenAsync(path)));
        foreach (var path in new[] { "/Room/000000000000", "/Room/x" }) // 없는 방도 화면은 준다
            Assert.Equal((path, (HttpStatusCode.NotFound, true)), (path, await OpenAsync(path)));

        var head = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/"));
        Assert.Equal((HttpStatusCode.OK, "text/html"), (head.StatusCode, head.Content.Headers.ContentType!.MediaType));
        Assert.True((await _client.GetAsync("/")).Headers.CacheControl!.NoCache); // 빌드한 뒤 옛 스크립트 이름을 붙들지 않게
    }

    [Fact]
    public async Task Requests_StayRazor()
    {
        var room = app.Room("요청");
        foreach (var path in new[] { "/?handler=SideJson", "/Settings?handler=GeneralJson", $"/Room/{room.Id}?handler=ChatJson", $"/House/{room.Id}", "/api/rooms", "/chat.util.js" })
            Assert.Equal((path, (HttpStatusCode.OK, false)), (path, await OpenAsync(path)));
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/Room/000000000000?handler=ChatJson")).StatusCode);
    }

    /// <summary>모르는 요청은 404 — 화면 없는 페이지가 200과 빈 본문으로 답하지 않는다.</summary>
    [Fact]
    public async Task UnknownHandlers_Are404()
    {
        var room = app.Room("모르는 요청");
        using var client = new AppClient(app);
        foreach (var path in new[] { "/?handler=Nope", "/Settings?handler=Nope", $"/Room/{room.Id}?handler=Nope", "/?handler=", $"/Room/{room.Id}?handler=Pane" })
        {
            Assert.Equal((path, HttpStatusCode.NotFound), (path, (await _client.GetAsync(path)).StatusCode));
            Assert.Equal((path, HttpStatusCode.NotFound), (path, (await client.PostAsync(path)).Code));
        }
        foreach (var file in new[] { "/chat.js", "/chat.cards.js", "/chat.settings.js", "/chat.css" })
            Assert.Equal((file, HttpStatusCode.NotFound), (file, (await _client.GetAsync(file)).StatusCode));
    }

    /// <summary>테마는 화면 파일에 적혀 온다 — 스크립트가 물어 온 뒤에 칠하면 밝은 테마에서 어두운 화면이 먼저 보인다.</summary>
    [ReactFact]
    public async Task Html_CarriesTheme()
    {
        var profiles = app.Services.GetRequiredService<ProfileStore>();
        try
        {
            foreach (var theme in ProfileStore.Themes)
            {
                Assert.Null(profiles.SetTheme(theme));
                Assert.Contains($"<html lang=\"ko\" data-theme=\"{theme}\">", await _client.GetStringAsync("/"));
            }
        }
        finally { profiles.SetTheme(ProfileStore.DefaultTheme); }
    }

    /// <summary>화면을 빌드하지 않았으면 빌드하는 방법을 보인다. 요청은 그대로 받는다.</summary>
    [Fact]
    public async Task NotBuilt_SaysHowToBuild()
    {
        var room = app.Room("빌드 없음");
        var env = app.Services.GetRequiredService<IWebHostEnvironment>();
        var files = env.WebRootFileProvider;
        env.WebRootFileProvider = new NullFileProvider();
        try
        {
            foreach (var path in new[] { "/", "/Settings", $"/Room/{room.Id}" })
            {
                var res = await _client.GetAsync(path);
                Assert.Equal((path, HttpStatusCode.ServiceUnavailable, "text/html"), (path, res.StatusCode, res.Content.Headers.ContentType!.MediaType));
                Assert.Contains("HB_Chat_Desktop.bat", await res.Content.ReadAsStringAsync());
            }
            Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/?handler=SideJson")).StatusCode);
        }
        finally { env.WebRootFileProvider = files; }
    }

    /// <summary>시험판 때 저장한 주소는 새 주소로.</summary>
    [Fact]
    public async Task TrialAddresses_Move()
    {
        foreach (var (from, to) in new[] { ("/v2", "/"), ("/v2/room/0123456789ab?view=mini", "/Room/0123456789ab?view=mini"), ("/v2/trash", "/?trash=1"), ("/v2/settings", "/Settings") })
        {
            var res = await _client.GetAsync(from);
            Assert.Equal((HttpStatusCode.Redirect, to), (res.StatusCode, res.Headers.Location!.OriginalString));
        }
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/v2/nothing")).StatusCode);
    }
}
