using System.Net;
using System.Text;
using System.Text.Json;
using HB.Chat;
using HB.Orchestration.ChatUi;

namespace HB.Chat.Tests;

/// <summary>답하는 중인 글 그리기: 반쯤 온 표시 다듬기, 끝난 덩어리 나누기, 처리기.</summary>
public sealed class LiveMarkdownTests
{
    [Theory]
    // 꾸밈: 닫히지 않은 것은 닫고, 끝의 기호는 뺀다
    [InlineData("이건 **굵은 글", "이건 **굵은 글**")]
    [InlineData("이건 **굵은 글*", "이건 **굵은 글**")]
    [InlineData("이건 **", "이건")]
    [InlineData("이건 **굵은 `코", "이건 **굵은 `코`**")]
    [InlineData("**굵은 *기운 글", "**굵은 *기운 글***")]
    [InlineData("~~지운", "~~지운~~")]
    [InlineData("~~지운~", "~~지운~~")]
    [InlineData("`git sta", "`git sta`")]
    [InlineData("``a ` b", "``a ` b``")]
    [InlineData("**끝난 것** 뒤", "**끝난 것** 뒤")]
    [InlineData("앞 문단 **열림\n\n새 문단", "앞 문단 **열림\n\n새 문단")]
    // 꾸밈이 아닌 기호는 그대로
    [InlineData("3 * 4 와 *.cs 파일", "3 * 4 와 *.cs 파일")]
    [InlineData("snake_case_name 값", "snake_case_name 값")]
    [InlineData("1~3번", "1~3번")]
    [InlineData("볼게요!", "볼게요!")]
    [InlineData("좋아요~", "좋아요~")]
    [InlineData("\\*별 그대로", "\\*별 그대로")]
    // 기호 하나는 짝이 안 올 때가 많다 — 굵은 글 안에서만 닫는다
    [InlineData("_player 값", "_player 값")]
    [InlineData("src/_foo.cs 봐요", "src/_foo.cs 봐요")]
    [InlineData("int *p", "int *p")]
    [InlineData("*참고: 이건 **중요", "*참고: 이건 **중요**")]
    // 링크 · 그림 · 스티커는 다 올 때까지 뺀다
    [InlineData("여기 [글", "여기")]
    [InlineData("여기 [글]", "여기")]
    [InlineData("여기 [글](https://a.b/c", "여기")]
    [InlineData("여기 [글](https://a.b/c) 봐", "여기 [글](https://a.b/c) 봐")]
    [InlineData("그림 ![설명](https://a", "그림")]
    [InlineData("끝 [[icon:완", "끝")]
    [InlineData("**굵게 [글", "**굵게**")]
    [InlineData("배열 a[0] 값", "배열 a[0] 값")]
    [InlineData("근거 [1][2][3]", "근거 [1][2]")]
    // 줄 처음 표시뿐이면 무엇이 될지 모른다
    [InlineData("- 하나\n- ", "- 하나")]
    [InlineData("- 하나\n- **둘", "- 하나\n- **둘**")]
    [InlineData("1. 하나\n2", "1. 하나")]
    [InlineData("글\n--", "글")]
    [InlineData("##", "")]
    [InlineData("**굵은\n- ", "**굵은**")]
    // 링크를 빼고 표시만 남아도 같다 — 남은 -가 윗줄을 제목으로 만든다
    [InlineData("- 하나\n  - [글", "- 하나")]
    [InlineData("- 하나\n  - **[글", "- 하나")]
    [InlineData("1. 하나\n   - [ ]", "1. 하나")]
    [InlineData("> 인용\n> - [글", "> 인용")]
    // 표: 머리줄 + 구분줄이 와야 보이고, 줄은 닫힌 칸까지
    [InlineData("| 가 | 나 |", "")]
    [InlineData("| 가 | 나 |\n|---|--", "")]
    [InlineData("앞 글\n| 가 | 나 |\n", "앞 글")]
    [InlineData("| 가 | 나 |\n|---|---|\n", "| 가 | 나 |\n|---|---|\n")]
    [InlineData("| 가 | 나 |\n|---|---|\n|", "| 가 | 나 |\n|---|---|\n")]
    [InlineData("| 가 | 나 |\n|---|---|\n| 1 | **2", "| 가 | 나 |\n|---|---|\n| 1 |")]
    // 코드 울타리 안은 건드리지 않는다
    [InlineData("```cs\nvar a = **b;\n| x", "```cs\nvar a = **b;\n| x")]
    [InlineData("```cs\nvar a;\n``", "```cs\nvar a;\n")]
    [InlineData("```", "")]
    public void Tidy_ClosesOrHoldsHalfWritten(string text, string want) => Assert.Equal(want, LiveMarkdown.Tidy(text));

    [Fact]
    public void Tidy_StopsHoldingBracketThatIsNotLink()
    {
        var text = "글 [" + new string('가', 500);
        Assert.Equal(text, LiveMarkdown.Tidy(text));
        Assert.Equal("글 [열고\n다음 줄", LiveMarkdown.Tidy("글 [열고\n다음 줄"));
        var many = string.Concat(Enumerable.Repeat("[a]", 30_000)); // 괄호마다 되풀이해 들어가면 스택이 넘친다
        Assert.Equal(many[..^3], LiveMarkdown.Tidy(many));
    }

    [Fact]
    public void Render_SplitsAtLastBlock()
    {
        var got = LiveMarkdown.Render("## 제목\r\n\r\n첫 문단\r\n\r\n- 하나\r\n- **둘", true);
        Assert.Equal("## 제목\n\n첫 문단\n\n".Length, got.Cut);
        Assert.Contains("첫 문단", got.Done);
        Assert.DoesNotContain("하나", got.Done);
        Assert.Contains("<strong>둘</strong>", got.Tail);
        Assert.Equal(new LiveHtmlJson(0, "", ""), LiveMarkdown.Render("", true));
    }

    /// <summary>더 안 이어지는 글은 온 그대로 — 끝의 별표를 붙잡고 있으면 안 된다.</summary>
    [Fact]
    public void Render_ClosedTextIsNotTidied()
    {
        Assert.Equal("<p>끝*</p>\n", LiveMarkdown.Render("끝*", false).Tail);
        Assert.Equal("<p>끝</p>\n", LiveMarkdown.Render("끝*", true).Tail);
    }

    /// <summary>조금씩 늘려 끝난 덩어리만 이어 붙인 것이 통째로 그린 것과 같아야 한다 (저장소 설명서들로).</summary>
    [Fact]
    public void Render_GrowingTextEndsUpSameAsWhole()
    {
        var root = ProjectRoot();
        foreach (var path in new[] { "README.md", "../HB_Orchestration/README.md", "../HB_Orchestration/project-files/.claude/commands/mode.md" })
        {
            var text = File.ReadAllText(Path.Combine(root, path)).Replace("\r\n", "\n");
            Assert.True(AssertGrows(text, 90) > text.Length / 2, path);
        }
    }

    /// <summary>표시만 온 줄은 앞줄에 이어질 수 있다 — 무엇인지 알기 전에 앞을 끝난 것으로 치면 안 된다.</summary>
    [Theory]
    [InlineData("1. 하나\n\n2. 둘\n\n10. 셋")]
    [InlineData("- 하나\n\n- 둘\n\n문단")]
    [InlineData("문단\n#123 번")]
    [InlineData("문단\n***강조*** 뒤")]
    [InlineData("문단\n```x``` 뒤")]
    [InlineData("문단\n---x")]
    public void Render_LetterByLetterEndsUpSameAsWhole(string text) => AssertGrows(text, 1);

    /// <summary>step글자씩 늘려 그린다. 끝난 덩어리로 잘린 글자 수를 준다.</summary>
    private static int AssertGrows(string text, int step)
    {
        var done = new StringBuilder();
        var from = 0;
        for (var end = step; end < text.Length; end += step)
        {
            var part = LiveMarkdown.Render(text[from..end], true);
            done.Append(part.Done);
            from += part.Cut;
        }
        var last = LiveMarkdown.Render(text[from..], false);
        Assert.Equal(NoIds(StickerRenderer.Remove(SafeMarkdown.ToHtml(text, SafeMarkdown.Default))), NoIds(done + last.Done + last.Tail));
        return from;

        // 같은 제목이 여럿이면 뒤에 붙는 번호(-1)는 통째로 그릴 때만 맞다 — 흐르는 동안의 제목 주소는 쓰지 않는다
        static string NoIds(string html) => System.Text.RegularExpressions.Regex.Replace(html, "(?:id=\"|href=\"#)md-[^\"]*\"", "");
    }

    /// <summary>끝난 답과 같은 막기: HTML은 글자로, 위험한 주소는 빼고, 밖의 그림은 링크로.</summary>
    [Theory]
    [InlineData("<img src=x onerror=alert(1)>\n\n<script>alert(1)</script>")]
    [InlineData("[누르기](javascript:alert(1)) 뒤 글")]
    [InlineData("![그림](https://evil.example/a.png) 뒤 글")]
    [InlineData("| <b onclick=a()>가</b> |\n|---|\n| [x](javascript:a()) |")]
    [InlineData("글 {onclick=alert(1)}\n\n[[icon:<img>]] [[icon:\"onload=\"]]")]
    public void Render_HalfWrittenAttacksStayHarmless(string text)
    {
        for (var end = 1; end <= text.Length; end++)
        {
            var got = LiveMarkdown.Render(text[..end], end < text.Length);
            var html = got.Done + got.Tail;
            Assert.DoesNotMatch("(?i)<(?:script|img|b)\\b|<[^>]*\\son\\w+=|(?:href|src)=\"javascript:", html);
        }
    }

    [Theory]
    [InlineData("다 했어요.\n\n[[icon:완료]]", "<p>다 했어요.</p>\n")]
    [InlineData("다 했어요 [[icon:모르는태그]]", "<p>다 했어요 </p>\n")]
    [InlineData("`[[icon:완료]]` 처럼 써요", "<p><code>[[icon:완료]]</code> 처럼 써요</p>\n")]
    public void Render_HidesStickerTags(string text, string want)
    {
        var got = LiveMarkdown.Render(text, false);
        Assert.Equal(want, got.Done + got.Tail);
    }

    [Fact]
    public async Task Handler_RendersForExistingRoomOnly()
    {
        using var app = new ChatApp();
        using var http = new AppClient(app);
        var room = app.Room("흐르는 글", ChatApp.User("안녕", 1));
        var (code, json) = await http.PostAsync($"/Room/{room.Id}?handler=LiveHtml", ("text", "하나\r\n\r\n**둘"), ("open", "true"));
        Assert.Equal(HttpStatusCode.OK, code);
        var got = JsonSerializer.Deserialize<LiveHtmlJson>(json, JsonSerializerOptions.Web)!;
        Assert.Equal(new LiveHtmlJson(4, "<p>하나</p>\n", "<p><strong>둘</strong></p>\n"), got);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync("/Room/000000000000?handler=LiveHtml", ("text", "a"), ("open", "true"))).Code);
    }

    private static string ProjectRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "README.md")) || !Directory.Exists(Path.Combine(dir, "src"))) dir = Path.GetDirectoryName(dir)!;
        return dir;
    }
}
