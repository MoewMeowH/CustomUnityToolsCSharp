using System.Net;
using HB.Chat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HB.Chat.Tests;

/// <summary>Codex 지휘자 방 화면 흐름: 새 방 엔진 고르기 · 모르는 엔진 · Codex를 켜지 않은 작업 폴더 · 방 설정 · 쓰지 않는 기능 POST 거절.</summary>
public sealed class CodexRoomPageTests(ChatApp app) : IClassFixture<ChatApp>
{
    private void AllowCodex(params string[] workspaces)
    {
        var o = app.Services.GetRequiredService<IOptions<ChatOptions>>().Value;
        new CodexSettings(() => o.DataFolder, o.WorkspacePath).Save(workspaces);
    }

    [Fact]
    public async Task Create_CodexEngine_MakesConductorRoom_UnknownEngineAndNotAllowedRefused()
    {
        AllowCodex("ws");
        using var client = new AppClient(app);
        var before = app.Store.All().Count;

        var made = await client.DoneAsync("/?handler=Create", ("workspace", "ws"), ("level", "Command"), ("model", ""), ("engine", "codex"), ("title", "코덱스 방"));
        var room = app.Store.Get(made.Id!)!;
        Assert.True(room.IsCodexConductor);
        Assert.Equal(PermissionLevel.Command, room.Level);
        Assert.Equal("", room.Model);

        async Task Refused(string why, string workspace, string model, string engine)
        {
            var (code, text) = await client.PostAsync("/?handler=Create", ("workspace", workspace), ("level", "Read"), ("model", model), ("engine", engine));
            Assert.Equal(HttpStatusCode.BadRequest, code);
            Assert.Contains(why, text);
        }
        await Refused("알 수 없는 엔진", "ws", "opus", "gemini");
        await Refused("Codex를 켜지 않았습니다", "ToolWithCS", "", "codex"); // 같은 경로라도 이름마다 켠다 — ToolWithCS 이름은 켜지 않았다
        await Refused("목록에 없습니다", "ws", "no-such-model-x", "codex");   // 모르는 Codex 모델
        Assert.Equal(before + 1, app.Store.All().Count);
    }

    [Fact]
    public async Task Settings_CodexRoom_LevelChangeWithoutModelList_UnsupportedPostsRefused()
    {
        var room = app.Store.Create("ws", PermissionLevel.App, "", "설정 방", shape: r => r with { Engine = RoomEngines.Codex });
        using var client = new AppClient(app);
        // 모델 · 강도 그대로면 목록을 보지 않고 단계만 내린다
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/Room/{room.Id}?handler=Settings", ("model", ""), ("effort", ""), ("level", "Read"), ("expectedLevel", "App"))).Code);
        Assert.Equal(PermissionLevel.Read, app.Store.Get(room.Id)!.Level);
        // Claude 모델 이름은 Codex 목록에 없다
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsync($"/Room/{room.Id}?handler=Settings", ("model", "opus"), ("effort", ""), ("level", "Read"), ("expectedLevel", "Read"))).Code);

        foreach (var (handler, form) in new (string, (string, string)[])[]
                 {
                     ("PlanNext", [("on", "true")]), ("AskRunMode", [("on", "true")]), ("Chrome", [("on", "true")]), ("Peers", [("on", "true")]),
                     ("Fork", []), ("Unity", [("project", "M")]), ("EndRest", []),
                 })
        {
            var (code, text) = await client.PostAsync($"/Room/{room.Id}?handler={handler}", form);
            Assert.True(code == HttpStatusCode.BadRequest, $"{handler}: {code}");
            Assert.Contains("Codex 방에서는 쓰지 않는", text);
        }
        Assert.False(app.Store.Get(room.Id)!.PlanNext);
    }
}
