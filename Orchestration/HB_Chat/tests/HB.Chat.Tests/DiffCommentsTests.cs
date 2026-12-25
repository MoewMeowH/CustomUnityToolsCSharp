using System.Net;
using System.Text.Json.Nodes;
using HB.Chat;
using HB.Chat.Pages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HB.Chat.Tests;

/// <summary>변경 탭 diff 줄 나누기 · 줄 번호 · 줄 코멘트 저장소.</summary>
public sealed class DiffCommentsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-diffc-" + Guid.NewGuid().ToString("N")[..8]);
    private const string Room = "abc123def456";

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private const string TwoHunks = """
        diff --git a/f.txt b/f.txt
        index 1111111..2222222 100644
        --- a/f.txt
        +++ b/f.txt
        @@ -1,3 +1,3 @@
         one
        -two
        +TWO
         three
        @@ -10,2 +10,3 @@ ctx
         ten
        +---- 내용이 대시로 시작
        --- 지운 줄도 대시로
        \ No newline at end of file

        """;

    [Fact]
    public void Parse_NumbersLinesAcrossHunks_AndKeepsDashContentAsAddDel()
    {
        var lines = DiffLines.Parse(TwoHunks.Replace("\r\n", "\n"), untracked: false);
        Assert.All(lines.Take(4), l => Assert.Equal(DiffKind.Meta, l.Kind));
        Assert.Equal(DiffKind.Hunk, lines[4].Kind);
        Assert.Equal((DiffKind.Ctx, 1, 1), (lines[5].Kind, lines[5].Old!.Value, lines[5].New!.Value));
        Assert.Equal((DiffKind.Del, (int?)2, (int?)null), (lines[6].Kind, lines[6].Old, lines[6].New));
        Assert.Equal((DiffKind.Add, (int?)null, (int?)2), (lines[7].Kind, lines[7].Old, lines[7].New));
        Assert.Equal((3, 3), (lines[8].Old!.Value, lines[8].New!.Value));
        Assert.Equal((10, 10), (lines[10].Old!.Value, lines[10].New!.Value)); // 두 번째 hunk 머리에서 다시 셈
        Assert.Equal((DiffKind.Add, (int?)11), (lines[11].Kind, lines[11].New)); // '+----'는 머리줄이 아니라 더한 줄
        Assert.Equal((DiffKind.Del, (int?)11), (lines[12].Kind, lines[12].Old)); // '----'도 지운 줄
        Assert.Equal(DiffKind.Note, lines[13].Kind);
        Assert.False(lines[13].Anchored);
        Assert.Equal(DiffKind.None, lines[^1].Kind); // 끝 줄바꿈 뒤 빈 줄
        Assert.Equal(Enumerable.Range(0, lines.Count), lines.Select(l => l.Row));
    }

    [Fact]
    public void Parse_Untracked_CountsFromOne()
    {
        var lines = DiffLines.Parse("+a\n+---\n+c", untracked: true);
        Assert.Equal([1, 2, 3], lines.Select(l => l.New!.Value));
        Assert.All(lines, l => Assert.Equal(DiffKind.Add, l.Kind));

        // 줄바꿈으로 끝난 파일: 끝의 '+' 하나는 없는 줄 (빈 줄이 정말 있으면 그 줄은 센다)
        var ended = DiffLines.Parse("+a\n+\n+", untracked: true);
        Assert.Equal([DiffKind.Add, DiffKind.Add, DiffKind.None], ended.Select(l => l.Kind));
        Assert.Equal((int?)2, ended[1].New);
    }

    [Fact]
    public void Parse_SecondFileHeader_IsMetaAgain()
    {
        var text = "diff --git a/o b/o\n--- a/o\n+++ /dev/null\n@@ -1 +0,0 @@\n-x\ndiff --git a/n b/n\n--- /dev/null\n+++ b/n\n@@ -0,0 +1 @@\n+x";
        var lines = DiffLines.Parse(text, untracked: false);
        Assert.Equal([DiffKind.Meta, DiffKind.Meta, DiffKind.Meta], lines.Skip(5).Take(3).Select(l => l.Kind));
        Assert.Equal((DiffKind.Add, (int?)1), (lines[^1].Kind, lines[^1].New));
    }

    [Fact]
    public void Store_AddRemove_TokenRowAndLimits()
    {
        var store = new DiffComments(() => _dir);
        var text = TwoHunks.Replace("\r\n", "\n");
        var token = DiffLines.Token(text);

        var (error, c) = store.Add(Room, "f.txt", text, false, token, 7, "  대문자로 바꾼 까닭?  ");
        Assert.Null(error);
        Assert.Equal(("f.txt", (int?)null, (int?)2, "+TWO", "대문자로 바꾼 까닭?"), (c!.Path, c.OldLine, c.NewLine, c.Line, c.Text));
        Assert.Single(new DiffComments(() => _dir).All(Room)); // 파일에 남는다

        Assert.Contains("바뀌었습니다", store.Add(Room, "f.txt", text + "x", false, token, 7, "a").Error); // 화면이 옛 diff
        Assert.Contains("달 수 없는", store.Add(Room, "f.txt", text, false, token, 4, "a").Error); // hunk 머리
        Assert.Contains("달 수 없는", store.Add(Room, "f.txt", text, false, token, 999, "a").Error);
        Assert.Contains("비었", store.Add(Room, "f.txt", text, false, token, 5, "  ").Error);
        Assert.Contains("너무 깁니다", store.Add(Room, "f.txt", text, false, token, 5, new string('a', DiffComments.MaxText + 1)).Error);

        Assert.Null(store.Remove(Room, c.Id));
        Assert.Empty(store.All(Room));
        Assert.False(File.Exists(Path.Combine(_dir, "diff-comments", Room + ".json"))); // 다 지우면 파일도
    }

    [Fact]
    public void Store_CapsPerRoom()
    {
        var store = new DiffComments(() => _dir);
        var text = "+a";
        var token = DiffLines.Token(text);
        for (var i = 0; i < DiffComments.MaxPerRoom; i++) Assert.Null(store.Add(Room, "n.txt", text, true, token, 0, "c" + i).Error);
        Assert.Contains("찼습니다", store.Add(Room, "n.txt", text, true, token, 0, "넘침").Error);
    }

    /// <summary>파일을 읽지 못하면 더하기 · 지우기가 덮어쓰지 않는다, 빈 · 깨진 항목은 뺀다, 종류는 이름으로 저장.</summary>
    [Fact]
    public void Store_UnreadableFileIsNotOverwritten_NullEntriesSkipped_KindByName()
    {
        var store = new DiffComments(() => _dir);
        var file = Path.Combine(_dir, "diff-comments", Room + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "[{\"id\":\"x\""); // 깨진 JSON
        var text = "+a";
        Assert.Contains("읽지 못해", store.Add(Room, "n.txt", text, true, DiffLines.Token(text), 0, "c").Error);
        Assert.Contains("읽지 못해", store.Remove(Room, "x"));
        Assert.Equal("[{\"id\":\"x\"", File.ReadAllText(file));

        File.WriteAllText(file, "[null,{}]");
        Assert.Empty(store.All(Room));
        Assert.Null(store.Add(Room, "n.txt", text, true, DiffLines.Token(text), 0, "c").Error);
        Assert.Contains("\"kind\":\"Add\"", File.ReadAllText(file));
        Assert.Single(store.All(Room));
    }
}

/// <summary>실제 앱: diff 화면의 줄 정보 · 코멘트 달기 · 지우기 · 방 완전 삭제 때 파일 지움.</summary>
public sealed class DiffCommentPageTests(ChatApp app) : IClassFixture<ChatApp>
{
    [Fact]
    public async Task DiffComment_PostRenderDeleteAndPurge()
    {
        var ws = Path.Combine(app.Dir, "ws");
        TestGit.Init(ws);
        File.WriteAllText(Path.Combine(ws, "f.txt"), "a\n--x\n");
        TestGit.Run(ws, "add", "f.txt");
        TestGit.Run(ws, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "first");
        File.WriteAllText(Path.Combine(ws, "f.txt"), "a\nb\n");
        var room = app.Room("줄 코멘트");

        using var client = new AppClient(app);
        Task<ChangeDiffJson> Diff() => client.GetAsync<ChangeDiffJson>($"/Room/{room.Id}?handler=ChangeDiffJson&path=f.txt");
        async Task<IReadOnlyList<DiffComment>> Orphans() => (await client.GetAsync<ChangesJson>($"/Room/{room.Id}?handler=ChangesJson")).Orphans;
        Task<(HttpStatusCode Code, string Text)> Post(string handler, params (string, string)[] form) => client.PostAsync($"/Room/{room.Id}?handler={handler}", form);

        var diff = await Diff();
        Assert.Equal("---x", Assert.Single(diff.Lines, l => l.Kind == DiffKind.Del).Text); // 머리줄이 아니라 지운 줄
        var added = Assert.Single(diff.Lines, l => l.Kind == DiffKind.Add);
        Assert.Equal(("+b", null, 2), (added.Text, added.Old, added.New));
        var (row, diffToken) = (added.Row.ToString(), diff.Token!);

        var stale = await Post("DiffComment", ("path", "f.txt"), ("token", new string('0', 64)), ("row", row), ("text", "옛 diff"));
        Assert.Equal(HttpStatusCode.Conflict, stale.Code);
        Assert.Contains("바뀌었습니다", stale.Text);
        Assert.Equal(HttpStatusCode.Conflict, (await Post("DiffComment", ("path", "../x"), ("token", diffToken), ("row", row), ("text", "a"))).Code);

        var ok = await Post("DiffComment", ("path", "f.txt"), ("token", diffToken), ("row", row), ("text", "b가 왜?"));
        Assert.Equal(HttpStatusCode.OK, ok.Code);
        var id = JsonNode.Parse(ok.Text)!["id"]!.GetValue<string>();

        // 다시 받으면 코멘트가 실려 온다
        var comment = Assert.Single((await Diff()).Comments);
        Assert.Equal(("b가 왜?", "+b", 2), (comment.Text, comment.Line, comment.NewLine));

        // 되돌려 변경 목록에서 빠지면 "목록에 없는 파일" 묶음에 실려 온다 (지울 길)
        File.WriteAllText(Path.Combine(ws, "f.txt"), "a\n--x\n");
        Assert.Equal("b가 왜?", Assert.Single(await Orphans()).Text);
        File.WriteAllText(Path.Combine(ws, "f.txt"), "a\nb\n");
        Assert.Empty(await Orphans());

        Assert.Equal(HttpStatusCode.OK, (await Post("DiffCommentDelete", ("commentId", id))).Code);
        Assert.Empty(app.Services.GetRequiredService<DiffComments>().All(room.Id));

        // 방을 완전히 지우면 코멘트 파일도
        Assert.Equal(HttpStatusCode.OK, (await Post("DiffComment", ("path", "f.txt"), ("token", diffToken), ("row", row), ("text", "남김"))).Code);
        var data = app.Services.GetRequiredService<IOptions<ChatOptions>>().Value.DataFolder;
        var file = Path.Combine(data, "diff-comments", room.Id + ".json");
        Assert.True(File.Exists(file), file);
        app.Store.Update(room.Id, r => r with { DeletedAt = DateTimeOffset.Now });
        Assert.Equal([room.Id], Trash.DeleteNow(app.Store, data, [room.Id]));
        Assert.False(File.Exists(file));
    }
}
