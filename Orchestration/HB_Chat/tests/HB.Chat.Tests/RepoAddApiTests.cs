using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using HB.Chat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HB.Chat.Tests;

/// <summary>저장소 추가를 실제 앱으로: 처리기의 확인 · publish 폴더 저장, 규칙 없이 더한 작업 폴더의 새 방.</summary>
public sealed class RepoAddApiTests(ChatApp app) : IClassFixture<ChatApp>, IDisposable
{
    private readonly HttpClient _client = new(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = app.BaseAddress };
    /// <summary>시험 폴더 안은 앱이 지키는 폴더라 그 옆에.</summary>
    private readonly string _beside = app.Dir + "-repos-" + Guid.NewGuid().ToString("N")[..6];

    public void Dispose()
    {
        _client.Dispose();
        TestGit.Delete(_beside);
    }

    private ChatOptions Options => app.Services.GetRequiredService<IOptions<ChatOptions>>().Value;

    private async Task<HttpResponseMessage> PostAsync(string url, params (string Name, string Value)[] fields)
    {
        var token = (string)JsonNode.Parse(await _client.GetStringAsync("/v2/token"))!["token"]!;
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent([.. fields.Select(f => KeyValuePair.Create(f.Name, f.Value)), KeyValuePair.Create("__RequestVerificationToken", token)]),
        };
        req.Headers.Add("Origin", app.BaseAddress.GetLeftPart(UriPartial.Authority));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return await _client.SendAsync(req);
    }

    private async Task<Room> NewRoomAsync(string workspace)
    {
        var made = await PostAsync("/?handler=Create", ("workspace", workspace), ("level", "Read"), ("engine", "claude"), ("model", "opus"), ("effort", ""), ("title", "새 방"), ("worktree", "false"));
        var text = await made.Content.ReadAsStringAsync();
        Assert.True(made.IsSuccessStatusCode, text);
        return app.Store.Get((string)JsonNode.Parse(text)!["id"]!)!;
    }

    private async Task<JsonNode> JsonAsync(string handler, params (string Name, string Value)[] fields)
    {
        var res = await PostAsync("/Settings?handler=" + handler, fields);
        var text = await res.Content.ReadAsStringAsync();
        Assert.True(res.IsSuccessStatusCode, text);
        return JsonNode.Parse(text)!;
    }

    private async Task RefusedAsync(string word, string handler, params (string Name, string Value)[] fields)
    {
        var res = await PostAsync("/Settings?handler=" + handler, fields);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Contains(word, await res.Content.ReadAsStringAsync());
    }

    /// <summary>찾기 → 보기 → 하기: 확인 없이는 하지 않고, 고른 publish 폴더는 저장돼 다음 저장소의 .mcp.json에도 들어간다.</summary>
    [Fact]
    public async Task Handlers_NeedConfirm_AndRememberPublishFolder()
    {
        using var orch = new OrchestrationCopy(app.Orchestration);
        var elsewhere = Path.Combine(_beside, "publish");
        foreach (var name in new[] { "하나", "둘" }) TestGit.Init(Path.Combine(_beside, "repos", name));
        Directory.Move(Path.GetDirectoryName(orch.PublishDll)!, elsewhere);

        var found = await JsonAsync("FindRepos", ("path", _beside), ("below", "true"));
        Assert.Equal(["둘", "하나"], found["repos"]!.AsArray().Select(r => (string)r!["name"]!).Order(StringComparer.Ordinal));
        await RefusedAsync("없는", "FindRepos", ("path", Path.Combine(_beside, "없음")), ("below", "false"));

        (string, string)[] one = [("path", Path.Combine(_beside, "repos", "하나")), ("name", "하나"), ("rules", "true")], two = [("path", Path.Combine(_beside, "repos", "둘")), ("name", "둘"), ("rules", "true")];
        Assert.True((bool)(await JsonAsync("PreviewRepo", one))["needPublish"]!);
        await RefusedAsync(RepoAdder.McpDllName, "SetPath", ("key", "publish"), ("path", _beside));
        Assert.True((await PostAsync("/Settings?handler=SetPath", ("key", "publish"), ("path", elsewhere))).IsSuccessStatusCode);
        var dll = Path.Combine(elsewhere, RepoAdder.McpDllName).Replace('\\', '/');
        foreach (var repo in new[] { one, two })
        {
            var preview = await JsonAsync("PreviewRepo", repo);
            Assert.Equal((false, dll), ((bool)preview["needPublish"]!, (string)preview["mcpDll"]!));
            (string, string)[] go = [.. repo, ("hooks", "false"), ("seen", (string)preview["seen"]!)];
            await RefusedAsync("확인", "AddRepo", go);
            Assert.False(File.Exists(Path.Combine(repo[0].Item2, "CLAUDE.md")));
            Assert.True((bool)(await JsonAsync("AddRepo", [.. go, ("confirm", "true")]))["ok"]!);
            Assert.Contains(dll, File.ReadAllText(Path.Combine(repo[0].Item2, ".mcp.json")));
        }
        Assert.Equal(elsewhere, new PathStore(Path.Combine(app.Dir, "data", "paths.json")).Get(PathStore.Publish)); // 다시 켜도 남는다
        Assert.Equal(["둘", "하나"], Options.AppWorkspaces!.All().Where(w => w.Path.StartsWith(_beside)).Select(w => w.Name).Order(StringComparer.Ordinal));
    }

    /// <summary>.mcp.json에 기본 서버가 없는 폴더의 새 방은 그 연결을 끈 채 시작해 첫 말이 돈다. 못 읽는 .mcp.json이면 그대로 두어 까닭을 말하며 막히게 한다.</summary>
    [Theory]
    [InlineData("bare", null, true, "missing")]
    [InlineData("other", """{"mcpServers":{"mine":{"command":"x"}}}""", true, "none")]
    [InlineData("has", """{"mcpServers":{"hb-orchestration":{"command":"dotnet"}}}""", false, "same")]
    [InlineData("broken", "{ 깨짐", false, "unreadable")]
    [InlineData("twice", """{"mcpServers":{},"mcpServers":{}}""", false, "unreadable")]
    public async Task NewRoom_WithoutServerEntry_StartsWithItOff(string name, string? mcp, bool off, string shown)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_beside, name)).FullName;
        if (mcp is not null) File.WriteAllText(Path.Combine(folder, ".mcp.json"), mcp);
        Assert.Null(Options.AppWorkspaces!.Add(name, folder, []));
        var work = JsonNode.Parse(await _client.GetStringAsync("/Settings?handler=WorkJson"))!;
        Assert.Equal(shown, (string)work["workspaces"]!.AsArray().Single(w => (string)w!["name"]! == name)!["mcp"]!);
        var room = await NewRoomAsync(name);
        Assert.Equal(off ? [Options.McpServer] : [], room.McpOff);
        if (shown == "unreadable") return;

        Directory.CreateDirectory(Path.GetDirectoryName(app.TranscriptPath(room.SessionId))!); // 가짜 claude가 여기에 쓴다
        var hub = app.Services.GetRequiredService<RoomHub>();
        Assert.Null(hub.Send(room.Id, "say 1"));
        for (var i = 0; i < 150 && !File.Exists(app.TranscriptPath(room.SessionId)); i++) await Task.Delay(200);
        Assert.True(File.Exists(app.TranscriptPath(room.SessionId)), "첫 말이 돌지 않았다");
    }
}
