using System.Net;
using System.Text.RegularExpressions;
using HB.Chat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HB.Chat.Tests;

/// <summary>Codex 지휘자 방 화면 흐름: 새 방 엔진 고르기 · 모르는 엔진 · Codex를 켜지 않은 작업 폴더 · 방 설정 · 쓰지 않는 기능 POST 거절.</summary>
public sealed class CodexRoomPageTests(ChatApp app) : IClassFixture<ChatApp>
{
    private string _token = "";

    private HttpClient Client() => new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true }) { BaseAddress = app.BaseAddress };

    private async Task<HttpResponseMessage> Post(HttpClient client, string url, params (string Key, string Value)[] form)
    {
        if (_token.Length == 0)
            _token = Regex.Match(await client.GetStringAsync("/"), "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent([new("__RequestVerificationToken", _token), .. form.Select(f => new KeyValuePair<string, string>(f.Key, f.Value))]),
        };
        req.Headers.Add("Origin", app.BaseAddress.GetLeftPart(UriPartial.Authority));
        return await client.SendAsync(req);
    }

    private void AllowCodex(params string[] workspaces)
    {
        var o = app.Services.GetRequiredService<IOptions<ChatOptions>>().Value;
        new CodexSettings(() => o.DataFolder, o.WorkspacePath).Save(workspaces);
    }

    [Fact]
    public async Task Create_CodexEngine_MakesConductorRoom_UnknownEngineAndNotAllowedRefused()
    {
        AllowCodex("ws");
        using var client = Client();
        var before = app.Store.All().Count;

        using (var res = await Post(client, "/?handler=Create", ("workspace", "ws"), ("level", "Command"), ("model", ""), ("engine", "codex"), ("title", "코덱스 방")))
        {
            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            var id = res.Headers.Location!.OriginalString.Split('/')[^1];
            var room = app.Store.Get(id)!;
            Assert.True(room.IsCodexConductor);
            Assert.Equal(PermissionLevel.Command, room.Level);
            Assert.Equal("", room.Model);
        }
        using (var res = await Post(client, "/?handler=Create", ("workspace", "ws"), ("level", "Read"), ("model", "opus"), ("engine", "gemini")))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Contains("알 수 없는 엔진", WebUtility.HtmlDecode(await res.Content.ReadAsStringAsync()));
        }
        // 같은 경로라도 이름마다 켠다 — ToolWithCS 이름은 켜지 않았다
        using (var res = await Post(client, "/?handler=Create", ("workspace", "ToolWithCS"), ("level", "Read"), ("model", ""), ("engine", "codex")))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Contains("Codex를 켜지 않았습니다", WebUtility.HtmlDecode(await res.Content.ReadAsStringAsync()));
        }
        // 모르는 Codex 모델
        using (var res = await Post(client, "/?handler=Create", ("workspace", "ws"), ("level", "Read"), ("model", "no-such-model-x"), ("engine", "codex")))
            Assert.Contains("목록에 없습니다", WebUtility.HtmlDecode(await res.Content.ReadAsStringAsync()));
        Assert.Equal(before + 1, app.Store.All().Count);
    }

    [Fact]
    public async Task Settings_CodexRoom_LevelChangeWithoutModelList_UnsupportedPostsRefused()
    {
        var room = app.Store.Create("ws", PermissionLevel.App, "", "설정 방", shape: r => r with { Engine = RoomEngines.Codex });
        using var client = Client();
        // 모델 · 강도 그대로면 목록을 보지 않고 단계만 내린다
        using (var res = await Post(client, $"/Room/{room.Id}?handler=Settings", ("model", ""), ("effort", ""), ("level", "Read"), ("expectedLevel", "App")))
            Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        Assert.Equal(PermissionLevel.Read, app.Store.Get(room.Id)!.Level);
        // Claude 모델 이름은 Codex 목록에 없다
        using (var res = await Post(client, $"/Room/{room.Id}?handler=Settings", ("model", "opus"), ("effort", ""), ("level", "Read"), ("expectedLevel", "Read")))
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);

        foreach (var (handler, form) in new (string, (string, string)[])[]
                 {
                     ("PlanNext", [("on", "true")]), ("AskRunMode", [("on", "true")]), ("Chrome", [("on", "true")]), ("Peers", [("on", "true")]),
                     ("Fork", []), ("Unity", [("project", "M")]), ("EndRest", []),
                 })
        {
            using var res = await Post(client, $"/Room/{room.Id}?handler={handler}", form);
            Assert.True(res.StatusCode == HttpStatusCode.BadRequest, $"{handler}: {res.StatusCode}");
            Assert.Contains("Codex 방에서는 쓰지 않는", await res.Content.ReadAsStringAsync());
        }
        Assert.False(app.Store.Get(room.Id)!.PlanNext);
    }
}
