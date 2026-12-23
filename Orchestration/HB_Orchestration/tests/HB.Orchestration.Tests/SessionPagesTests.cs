using System.Text;
using HB.Orchestration.ChatUi;
using HB.Orchestration.Dashboard;
using HB.Orchestration.Dashboard.Pages;
using HB.Orchestration.Shared;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Logging.Abstractions;

namespace HB.Orchestration.Tests;

/// <summary>세션 목록 · 세션 하나 · 실행 → 세션 주소: 거르기 · 쪽 나누기, 채팅 앱 방과 밖 세션이 가는 곳.</summary>
public sealed class SessionPagesTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hb-session-pages-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static string Id(int i) => $"00000000-0000-0000-0000-{i:000000000000}";

    private string FileOf(int i) => Path.Combine(_dir, "projects", "F--proj", Id(i) + ".jsonl");

    /// <summary>세션 i를 cwd에서 연 기록 (i가 클수록 최근). verdictRun이 있으면 그 실행에 판정을 남긴 세션.</summary>
    private void Session(int i, string cwd, string? verdictRun = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FileOf(i))!);
        var folder = cwd.Replace("\\", "\\\\");
        var text = $$$"""{"type":"user","sessionId":"{{{Id(i)}}}","timestamp":"2026-11-04T01:00:00Z","cwd":"{{{folder}}}","message":{"role":"user","content":"말 {{{i}}}"}}""" + "\n";
        if (verdictRun is not null)
            text += $$$"""{"type":"assistant","sessionId":"{{{Id(i)}}}","timestamp":"2026-11-04T01:00:01Z","message":{"id":"m1","role":"assistant","content":[{"type":"tool_use","id":"t1","name":"mcp__hb-orchestration__record_verdicts","input":{"runId":"{{{verdictRun}}}","items":[]}}]}}""" + "\n"
                + """{"type":"user","timestamp":"2026-11-04T01:00:02Z","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t1","content":"기록함"}]}}""" + "\n";
        File.WriteAllText(FileOf(i), text, Utf8NoBom);
        File.SetLastWriteTimeUtc(FileOf(i), new DateTime(2026, 11, 4, 0, 0, 0, DateTimeKind.Utc).AddMinutes(i));
    }

    private (ChatRoomService Rooms, ChatAppRooms App) Make(
        int pageSize = 50, int? appSession = null, string appUrl = "http://localhost:5290", string? appTitle = "앱 방")
    {
        var data = Directory.CreateDirectory(Path.Combine(_dir, "data")).FullName;
        var appRooms = Path.Combine(data, "rooms.json");
        if (appSession is { } s)
            File.WriteAllText(appRooms, $$"""{"rooms":[{"id":"0123456789ab","title":{{(appTitle is null ? "null" : $"\"{appTitle}\"")}},"sessionId":"{{Id(s)}}"}]}""", Utf8NoBom);
        var options = Microsoft.Extensions.Options.Options.Create(new DashboardOptions
        {
            LogPath = Path.Combine(data, "calls.jsonl"), ClaudeProjectsDir = Path.Combine(_dir, "projects"),
            ClaudeSessionLimit = pageSize, ChatAppRoomsPath = appRooms, ChatAppUrl = appUrl,
        });
        var sessions = new ClaudeSessionsService(options, NullLogger<ClaudeSessionsService>.Instance);
        var service = new ChatRoomService(
            new CallLogCache(options, NullLogger<CallLogCache>.Instance), new VerdictLogCache(options), sessions,
            new SubagentResultsService(options, sessions, NullLogger<SubagentResultsService>.Instance),
            new StickerCatalog(() => new StickerOptions()), options);
        return (service, new ChatAppRooms(options));
    }

    private static List<string> Ids(ChatRoomService.SessionPage page) => page.Rows.Select(r => r.Session.FileSessionId).ToList();

    [Fact]
    public void List_PagesNewestFirst_AndClampsPageNumber()
    {
        for (var i = 1; i <= 5; i++) Session(i, @"F:\proj");
        var (rooms, _) = Make(pageSize: 2);

        var first = rooms.List(null, 1);
        Assert.Equal([Id(5), Id(4)], Ids(first));
        Assert.Equal((5, 5, 1, 3), (first.Total, first.AllTotal, first.Page, first.PageCount));
        Assert.Equal("말 5", first.Rows[0].Title);
        Assert.Equal([Id(1)], Ids(rooms.List(null, 3)));

        Assert.Equal(1, rooms.List(null, -4).Page);
        var last = rooms.List(null, 99);
        Assert.Equal((3, Id(1)), (last.Page, Ids(last).Single()));
    }

    [Fact]
    public void List_FiltersByFullFolderPath_AndCountsFolders()
    {
        Session(1, @"F:\b\pm");
        Session(2, @"F:\b\pm");
        Session(3, @"F:\a\pm");
        var (rooms, _) = Make();

        var all = rooms.List("", 1);
        Assert.Equal([(@"F:\b\pm", 2), (@"F:\a\pm", 1)], all.Folders.Select(f => (f.Dir, f.Count)));

        var filtered = rooms.List(@"f:\B\pm", 1); // 이름이 같은 다른 폴더는 섞이지 않고, 대소문자는 가리지 않는다
        Assert.Equal([Id(2), Id(1)], Ids(filtered));
        Assert.Equal((2, 3, 2), (filtered.Total, filtered.AllTotal, filtered.Folders.Count));
        Assert.Empty(rooms.List(@"F:\없음", 1).Rows);
    }

    [Fact]
    public void List_NoSessionFolder_ReportsError()
    {
        var (rooms, _) = Make();
        var page = rooms.List(null, 1);
        Assert.NotNull(page.RootError);
        Assert.Equal((0, 1, 1), (page.Rows.Count, page.Page, page.PageCount));
    }

    [Fact]
    public void Room_OutsideSession_ShowsChat_AndReadsAppendedLines()
    {
        Session(1, @"F:\proj");
        var (rooms, app) = Make();
        var page = new RoomModel(rooms, app);
        Assert.IsType<PageResult>(page.OnGet(Id(1)));
        Assert.Single(page.Detail.Chat!.Messages);

        File.AppendAllText(FileOf(1),
            """{"type":"assistant","timestamp":"2026-11-04T01:00:02Z","message":{"id":"m2","role":"assistant","content":[{"type":"text","text":"답"}]}}""" + "\n", Utf8NoBom);
        page.OnGet(Id(1));
        Assert.Equal(2, page.Detail.Chat!.Messages.Count);
    }

    [Fact]
    public void Room_AppRoom_HidesChatOnlyWhenAppCanBeOpened()
    {
        Session(1, @"F:\proj", verdictRun: "aaaaaaaaaa");
        var (rooms, app) = Make(appSession: 1);
        var page = new RoomModel(rooms, app);
        page.OnGet(Id(1));
        Assert.Null(page.Detail.Chat);
        Assert.Equal("앱 방", page.SessionTitle);
        Assert.Equal(["aaaaaaaaaa"], page.Detail.VerdictRunIds);
        Assert.Equal("run-aaaaaaaaaa", page.RunAnchor("aaaaaaaaaa"));
        Assert.Null(page.RunAnchor("aaaaaaaaaa")); // 같은 id가 화면에 둘 생기지 않게
        Assert.Equal(1, page.Detail.RunCount);

        (rooms, app) = Make(appSession: 1, appUrl: "");
        page = new RoomModel(rooms, app);
        page.OnGet(Id(1));
        Assert.NotNull(page.Detail.Chat);
    }

    [Fact]
    public void Room_AppRoomWithoutName_UsesTheListTitle()
    {
        Session(1, @"F:\proj");
        var (rooms, app) = Make(appSession: 1, appTitle: null);
        var page = new RoomModel(rooms, app);
        page.OnGet(Id(1));
        Assert.Null(page.Detail.Chat);
        Assert.Equal("말 1", page.SessionTitle);
        Assert.Equal(rooms.List(null, 1).Rows.Single().Title, page.SessionTitle);
    }

    [Fact]
    public void Room_RunAnchor_IsInTheTableOnlyWhenTheChatHasNoPlaceForTheRun()
    {
        Session(1, @"F:\proj", verdictRun: "aaaaaaaaaa");
        Session(2, @"F:\proj", verdictRun: "bbbbbbbbbb");
        var (rooms, app) = Make();
        VerdictLog.Append([new VerdictRecord
        {
            Id = "v1", Timestamp = DateTimeOffset.Now, RunId = "bbbbbbbbbb", FindingKey = "k", Summary = "s", Verdict = Verdicts.Adopted,
        }], VerdictLog.PathFor(Path.Combine(_dir, "data", "calls.jsonl")));

        var page = new RoomModel(rooms, app);
        page.OnGet(Id(1)); // 호출 기록도 판정 기록도 없는 실행: 대화에는 말풍선이 없다
        Assert.Equal("run-aaaaaaaaaa", page.RunAnchor("aaaaaaaaaa"));

        page = new RoomModel(rooms, app);
        page.OnGet(Id(2));
        Assert.Contains(page.Detail.Chat!.Messages, m => m.RunId == "bbbbbbbbbb");
        Assert.Null(page.RunAnchor("bbbbbbbbbb")); // 같은 id가 화면에 둘 생기지 않게
    }

    [Fact]
    public void Room_RunCount_SkipsCallsWithoutARun_LikeTheList()
    {
        Session(1, @"F:\proj", verdictRun: "aaaaaaaaaa");
        File.AppendAllText(FileOf(1),
            """{"type":"assistant","timestamp":"2026-11-04T01:00:05Z","message":{"id":"m3","role":"assistant","content":[{"type":"tool_use","id":"t9","name":"mcp__hb-orchestration__run_mode","input":{"mode":"design_main","input":"x"}}]}}""" + "\n", Utf8NoBom);
        var (rooms, app) = Make();
        var page = new RoomModel(rooms, app);
        page.OnGet(Id(1));
        Assert.Single(page.Detail.Links); // 결과가 없는 호출도 표에는 한 줄
        Assert.Equal((1, 1), (page.Detail.RunCount, page.UnlinkedCalls));
        Assert.Equal(rooms.List(null, 1).Rows.Single().RunCount, page.Detail.RunCount);
    }

    [Fact]
    public void List_GoingBackToAPage_DoesNotReadTheTranscriptsAgain()
    {
        const int Count = ChatRoomService.CacheSpare + 5; // 본문 캐시(한 쪽 1개 + 여유)보다 많게
        for (var i = 1; i <= Count; i++) Session(i, @"F:\proj");
        var (rooms, _) = Make(pageSize: 1);
        for (var p = 1; p <= Count; p++) rooms.List(null, p);

        using var locked = new FileStream(FileOf(Count), FileMode.Open, FileAccess.Read, FileShare.None);
        var row = Assert.Single(rooms.List(null, 1).Rows);
        Assert.Equal((Id(Count), $"말 {Count}"), (row.Session.FileSessionId, row.Title));
    }

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000009")]
    [InlineData("../00000000-0000-0000-0000-000000000001")]
    public void Room_UnknownSession_NotFound(string id)
    {
        Session(1, @"F:\proj");
        var (rooms, app) = Make();
        Assert.IsType<NotFoundResult>(new RoomModel(rooms, app).OnGet(id));
    }

    [Fact]
    public void RoomRun_GoesToSession_OrRunListForAppRoom()
    {
        Session(1, @"F:\proj", verdictRun: "aaaaaaaaaa");
        Session(2, @"F:\proj", verdictRun: "bbbbbbbbbb");
        var (rooms, app) = Make(appSession: 2);

        string? Go(string run) => (new RoomRunModel(rooms, app).OnGet(run) as RedirectResult)?.Url;
        Assert.Equal($"/Room/{Id(1)}#run-aaaaaaaaaa", Go("aaaaaaaaaa"));
        Assert.Equal("/?Run=bbbbbbbbbb&Days=0", Go("bbbbbbbbbb"));
        Assert.Null(Go("cccccccccc")); // 이어진 세션이 없으면 안내 화면
    }

    [Theory]
    [InlineData(null, "/Sessions")]
    [InlineData(" ", "/Sessions")]
    [InlineData("00000000-0000-0000-0000-000000000001", "/Room/00000000-0000-0000-0000-000000000001")]
    [InlineData("//evil.example/a", "/Room/%2F%2Fevil.example%2Fa")]
    public void OldSessionAddress_GoesToRoom(string? id, string url) => Assert.Equal(url, OldSessionPages.Session(id));
}
