using System.Net;
using HB.Chat;

namespace HB.Chat.Tests;

/// <summary>`/api/rooms` 줄: 데스크톱 앱이 읽는 모양.</summary>
public sealed class RoomApiTests
{
    [Fact]
    public void Rows_CarryStateNames_PreviewOnlyWhenNotifyBodyOn()
    {
        var at = new DateTimeOffset(2026, 10, 28, 5, 0, 0, TimeSpan.Zero);
        RoomSummary[] rooms = [
            new RoomSummary("0123456789ab", "방 하나", "본문 미리보기", at, 2, RoomActivity.Approval, false, PermissionLevel.Command, "haiku") { Face = Face.Approval },
            new RoomSummary("ba9876543210", "방 둘", null, at, 0, RoomActivity.Idle, true, PermissionLevel.Read, "opus") { Background = 2 },
        ];
        var rows = RoomApi.Rows(rooms);
        Assert.Equal(new RoomRow("0123456789ab", "방 하나", "Approval", false, 2, "Approval", at), rows[0]);
        Assert.Equal(("Idle", true, "Idle"), (rows[1].Activity, rows[1].Failed, rows[1].Face));
        Assert.All(rows, r => Assert.Null(r.Preview)); // 기본(알림 본문 끔)은 본문을 싣지 않는다
        Assert.All(rows, r => Assert.Null(r.FaceUrl));
        // 바탕화면 펫: 방마다 표정 그림 주소를 함수로 받아 싣는다
        var withFace = RoomApi.Rows(rooms, faceUrl: s => s.Face == Face.Approval ? "/sticker-pack/p/" + s.Id : null);
        Assert.Equal(["/sticker-pack/p/0123456789ab", null], withFace.Select(r => r.FaceUrl));

        var withPreview = RoomApi.Rows(rooms, withPreview: true);
        Assert.Equal("본문 미리보기", withPreview[0].Preview);
        Assert.Null(withPreview[1].Preview);

        // 데스크톱(RoomStates.Running)이 읽는 모양 그대로 (26d478170f C11)
        var json = System.Text.Json.JsonSerializer.Serialize(rows, RoomApi.Json);
        Assert.Contains("\"activity\":\"Approval\"", json);
        Assert.Contains("\"id\":\"0123456789ab\"", json);
        Assert.Contains("\"background\":2", json);
        // 한글은 \uXXXX로 나가므로 다시 읽어 본다 — 데스크톱 RoomStates가 "preview"로 읽는 이름
        using var doc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(withPreview, RoomApi.Json));
        Assert.Equal("본문 미리보기", doc.RootElement[0].GetProperty("preview").GetString());
    }

    /// <summary>돌고 있는 실행마다 출력 읽기가 풀 스레드 둘을 내내 막는다 — 여러 방이 돌아도 목록이 바로 나와야 한다.</summary>
    [Fact]
    public async Task List_AnswersWhileManyRunsBlockPoolThreads()
    {
        using var app = new ChatApp();
        app.Store.Create("ws", PermissionLevel.Read, "haiku", "방");
        using var http = new HttpClient { BaseAddress = app.BaseAddress };
        var stop = new ManualResetEventSlim(); // 치우지 않는다 — 늦게 도는 것이 치운 뒤에 기다리면 시험 프로세스가 죽는다
        try
        {
            for (var i = 0; i < Environment.ProcessorCount * 6; i++) ThreadPool.QueueUserWorkItem(_ => stop.Wait());
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/rooms").WaitAsync(TimeSpan.FromSeconds(20))).StatusCode);
        }
        finally { stop.Set(); }
    }
}
