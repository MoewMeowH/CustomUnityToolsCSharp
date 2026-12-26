using System.Diagnostics;
using System.IO.Compression;
using System.Text;

namespace HB.Chat.Tests;

/// <summary>대화에 바로 보이는 문서: 종류 판정 · 길이 상한 · csv 표 · 워드 글. 믿을 수 없는 파일이라 이스케이프와 상한도 본다.</summary>
public sealed class ShownDocsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hbchat-docs-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>사본처럼 확장자 없는 파일로 두고 원래 이름으로 읽는다.</summary>
    private ShownDocJson Read(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir, "0");
        File.WriteAllBytes(path, bytes);
        return ShownDocs.Read(path, name);
    }

    private ShownDocJson Read(string name, string text) => Read(name, Encoding.UTF8.GetBytes(text));

    // ── 종류 ──

    [Theory]
    [InlineData("계획.md", true)]
    [InlineData("README.MARKDOWN", true)]
    [InlineData("a.txt", true)]
    [InlineData("a.log", true)]
    [InlineData("표.csv", true)]
    [InlineData("표.tsv", true)]
    [InlineData("보고서.DOCX", true)]
    [InlineData("a.doc", false)]
    [InlineData("a.pdf", false)]
    [InlineData("a.xlsx", false)]
    [InlineData("a.html", false)]
    [InlineData("a.cs", false)]
    [InlineData("a.md.zip", false)]
    [InlineData("md", false)]
    public void IsDoc_ByExtension(string name, bool doc) => Assert.Equal(doc, ShownDocs.IsDoc(name));

    [Fact]
    public void Markdown_IsHtml_AndTextStaysText()
    {
        var md = Read("a.md", "# 제목\n\n<script>x</script> **굵게**");
        Assert.Contains(">제목</h1>", md.Html);
        Assert.Contains("<strong>굵게</strong>", md.Html);
        Assert.DoesNotContain("<script", md.Html);
        Assert.Equal((null, null, false), (md.Text, md.Why, md.Cut));

        var text = Read("a.txt", "# 제목\r\n<b>그대로</b>");
        Assert.Equal(new ShownDocJson(null, "# 제목\n<b>그대로</b>", null, false), text);
        Assert.Equal("한글", Read("a.log", Terminals.AnsiEncoding.GetBytes("한글")).Text); // 이 PC의 옛 인코딩 (CP949)
    }

    [Theory]
    [InlineData("a.md")]
    [InlineData("a.csv")]
    public void NotText_OrTooBig_SaysWhy(string name)
    {
        foreach (var bytes in new[] { new byte[] { 65, 0, 66 }, new byte[WorkspaceFiles.MaxBytes + 1] })
        {
            var doc = Read(name, bytes);
            Assert.Equal((null, null, false), (doc.Html, doc.Text, doc.Cut));
            Assert.False(string.IsNullOrEmpty(doc.Why));
        }
    }

    [Fact]
    public void LongText_CutAtLineEnd()
    {
        var line = new string('가', 99) + "\n";
        var all = string.Concat(Enumerable.Repeat(line, ShownDocs.MaxChars / 100));
        Assert.Equal((all, false), (Read("a.txt", all).Text, Read("a.txt", all).Cut)); // 꼭 상한만큼은 다 보인다
        var cut = Read("a.txt", all[..^50] + "\n" + line);
        Assert.True(cut.Cut);
        Assert.Equal(all[..^50] + "\n", cut.Text);

        // 줄이 없는 긴 글은 글자 수로 — 두 칸짜리 글자(이모지) 가운데는 자르지 않는다
        var emoji = Read("a.txt", "a" + string.Concat(Enumerable.Repeat("😀", ShownDocs.MaxChars)));
        Assert.True(emoji.Cut);
        Assert.Equal(ShownDocs.MaxChars - 1, emoji.Text!.Length);
        Assert.False(char.IsHighSurrogate(emoji.Text[^1]));
        Assert.True(Read("a.md", all + line).Cut);
    }

    // ── csv ──

    private string Table(string text, string name = "a.csv") => Read(name, text).Html!.Replace("\n", "");

    [Fact]
    public void Csv_IsTable_WithQuotes()
    {
        Assert.Equal("<table><thead><tr><th>이름</th><th>값</th></tr></thead><tbody><tr><td>가, 나</td><td>첫 줄<br>둘째 &quot;줄&quot;</td></tr><tr><td>&lt;b&gt;</td><td></td></tr></tbody></table>",
            Table("이름,값\r\n\"가, 나\",\"첫 줄\n둘째 \"\"줄\"\"\"\r\n\r\n<b>\r\n"));
        Assert.Equal("<table><thead><tr><th>5\" 화면</th></tr></thead></table>".Replace("\"", "&quot;"), Table("5\" 화면")); // 칸 가운데의 따옴표는 글자
        Assert.Equal("", Table(""));
    }

    [Theory]
    [InlineData("가;나,다;라\n1;2;3", 3)]
    [InlineData("가\t나\n1\t2", 2)]
    [InlineData("\"a;b;c\",나\n1,2", 2)] // 따옴표 안의 것은 세지 않는다
    [InlineData("한 칸\n둘째", 1)]
    public void Csv_FindsSeparator(string text, int columns) =>
        Assert.Equal(columns, Table(text)[..Table(text).IndexOf("</thead>", StringComparison.Ordinal)].Split("<th>").Length - 1);

    [Fact]
    public void Csv_LimitsRowsAndColumns()
    {
        string Rows(int rows, int columns) => string.Join('\n', Enumerable.Repeat(string.Join(',', Enumerable.Repeat("x", columns)), rows));
        var full = Read("a.csv", Rows(ShownDocs.MaxRows, ShownDocs.MaxColumns));
        Assert.False(full.Cut);
        Assert.Equal(ShownDocs.MaxRows * ShownDocs.MaxColumns, full.Html!.Split(">x<").Length - 1);
        foreach (var big in new[] { Rows(ShownDocs.MaxRows + 1, 2), Rows(2, ShownDocs.MaxColumns + 1) })
        {
            var cut = Read("a.csv", big);
            Assert.True(cut.Cut);
            Assert.True(cut.Html!.Split("<tr>").Length - 1 <= ShownDocs.MaxRows);
            Assert.True(cut.Html.Split("<th>").Length - 1 <= ShownDocs.MaxColumns);
        }
    }

    // ── 워드 ──

    private const string Styles = """
        <w:style w:styleId="a"><w:name w:val="Normal"/></w:style>
        <w:style w:styleId="1"><w:name w:val="heading 1"/><w:basedOn w:val="a"/><w:pPr><w:outlineLvl w:val="0"/></w:pPr></w:style>
        <w:style w:styleId="mine"><w:name w:val="내 제목"/><w:basedOn w:val="1"/></w:style>
        <w:style w:styleId="t"><w:name w:val="Title"/></w:style>
        <w:style w:styleId="loop"><w:name w:val="loop"/><w:basedOn w:val="loop"/></w:style>
        <w:style w:styleId="bullet"><w:name w:val="List Bullet"/><w:pPr><w:numPr><w:numId w:val="2"/></w:numPr></w:pPr></w:style>
        """;

    private const string Numbering = """
        <w:abstractNum w:abstractNumId="7"><w:lvl w:ilvl="0"><w:numFmt w:val="decimal"/></w:lvl><w:lvl w:ilvl="1"><w:numFmt w:val="bullet"/></w:lvl></w:abstractNum>
        <w:abstractNum w:abstractNumId="8"><w:lvl w:ilvl="0"><w:numFmt w:val="bullet"/></w:lvl></w:abstractNum>
        <w:num w:numId="1"><w:abstractNumId w:val="7"/></w:num><w:num w:numId="2"><w:abstractNumId w:val="8"/></w:num>
        """;

    private const string Links = """
        <Relationship Id="ok" Target="https://example.com/?a=1&amp;b=&quot;2"/><Relationship Id="js" Target="javascript:alert(1)"/><Relationship Id="file" Target="file:///C:/a.txt"/>
        """;

    private static byte[] Docx(string body, string head = "")
    {
        const string w = "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"";
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create))
        {
            void Add(string name, string xml)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(xml);
            }
            Add("word/document.xml", $"{head}<w:document {w}><w:body>{body}</w:body></w:document>");
            Add("word/styles.xml", $"<w:styles {w}>{Styles}</w:styles>");
            Add("word/numbering.xml", $"<w:numbering {w}>{Numbering}</w:numbering>");
            Add("word/_rels/document.xml.rels", $"<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">{Links}</Relationships>");
        }
        return memory.ToArray();
    }

    private static string P(string text, string props = "") => $"<w:p><w:pPr>{props}</w:pPr><w:r><w:t>{text}</w:t></w:r></w:p>";

    private static string Item(string text, int num, int level) => P(text, $"<w:numPr><w:ilvl w:val=\"{level}\"/><w:numId w:val=\"{num}\"/></w:numPr>");

    private string Word(string body) => Read("a.docx", Docx(body)).Html!.Replace("\n", "");

    [Fact]
    public void Word_HeadingsAndRuns()
    {
        Assert.Equal("<h1>보고서</h1><h1>요약</h1><h1>내 것</h1><h3>직접</h3><p>본문</p><p>돌기</p>",
            Word(P("보고서", "<w:pStyle w:val=\"t\"/>") + P("요약", "<w:pStyle w:val=\"1\"/>") + P("내 것", "<w:pStyle w:val=\"mine\"/>") +
                 P("직접", "<w:outlineLvl w:val=\"2\"/>") + P("본문", "<w:pStyle w:val=\"1\"/><w:outlineLvl w:val=\"9\"/>") + P("돌기", "<w:pStyle w:val=\"loop\"/>") + "<w:p/>"));
        Assert.Equal("<p><strong>굵</strong><em><del>기</del></em>보통 &lt;b&gt;<br>[그림]</p>",
            Word("<w:p><w:r><w:rPr><w:b/></w:rPr><w:t>굵</w:t></w:r><w:r><w:rPr><w:i/><w:strike/><w:b w:val=\"0\"/></w:rPr><w:t>기</w:t></w:r>" +
                 "<w:r><w:t>보통 &lt;b&gt;</w:t><w:br/><w:drawing><w:t>그림 속</w:t></w:drawing></w:r><w:r><w:rPr><w:vanish/></w:rPr><w:t>숨긴</w:t></w:r></w:p>"));
    }

    [Fact]
    public void Word_Lists()
    {
        Assert.Equal("<ol><li>하나<ul><li>안</li></ul></li><li>둘</li></ol><p>사이</p><ol start=\"3\"><li>셋</li></ol><ul><li>점</li></ul>",
            Word(Item("하나", 1, 0) + Item("안", 1, 1) + Item("둘", 1, 0) + P("사이") + Item("셋", 1, 0) + P("점", "<w:pStyle w:val=\"bullet\"/>")));
        Assert.Equal("<p>목록 아님</p>", Word(P("목록 아님", "<w:pStyle w:val=\"bullet\"/><w:numPr><w:numId w:val=\"0\"/></w:numPr>")));
    }

    [Fact]
    public void Word_Table_LinksAndTrackedChanges()
    {
        Assert.Equal("<table><tr><td><p>가</p></td><td><p>나</p></td></tr><tr><td colspan=\"2\"><ul><li>점</li></ul></td></tr></table><p>뒤</p>",
            Word($"<w:tbl><w:tr><w:tc>{P("가")}</w:tc><w:tc>{P("나")}</w:tc></w:tr><w:tr><w:tc><w:tcPr><w:gridSpan w:val=\"2\"/></w:tcPr>{Item("점", 2, 0)}</w:tc></w:tr></w:tbl>{P("뒤")}"));
        string Link(string id, string text) => $"<w:p><w:hyperlink r:id=\"{id}\"><w:r><w:t>{text}</w:t></w:r></w:hyperlink></w:p>";
        Assert.Equal("<p><a href=\"https://example.com/?a=1&amp;b=&quot;2\">주소</a></p><p>스크립트</p><p>파일</p><p>없음</p>",
            Word(Link("ok", "주소") + Link("js", "스크립트") + Link("file", "파일") + Link("none", "없음")));
        Assert.Equal("<p>남은 넣은</p>", Word("<w:p><w:r><w:t>남은 </w:t></w:r><w:del><w:r><w:delText>지운</w:delText></w:r></w:del><w:ins><w:r><w:t>넣은</w:t></w:r></w:ins></w:p>"));
    }

    [Fact]
    public void Word_LongText_Cut()
    {
        var all = Read("a.docx", Docx(P(new string('가', ShownDocs.MaxChars))));
        Assert.Equal((false, ShownDocs.MaxChars), (all.Cut, all.Html!.Count(c => c == '가')));
        foreach (var body in new[] { P(new string('가', ShownDocs.MaxChars + 100)), P(new string('가', ShownDocs.MaxChars)) + P("나") + P("다") })
        {
            var cut = Read("a.docx", Docx(body));
            Assert.True(cut.Cut);
            Assert.InRange(cut.Html!.Length, ShownDocs.MaxChars, ShownDocs.MaxChars + 30);
            Assert.EndsWith("</p>\n", cut.Html);
        }
    }

    /// <summary>워드 문서가 아니거나 일부러 부풀린 것은 서버를 붙잡지 않고 까닭을 준다.</summary>
    [Fact]
    public void Word_BrokenOrHostile_Refused()
    {
        var deep = string.Concat(Enumerable.Repeat("<w:ins>", 60000)) + string.Concat(Enumerable.Repeat("</w:ins>", 60000));
        byte[][] bad =
        [
            Encoding.UTF8.GetBytes("글"), [], Docx(deep), Docx("<w:p>"), Docx($"<w:p>{new string(' ', 9 * 1024 * 1024)}</w:p>"),
            Docx(P("&x;"), "<!DOCTYPE w:document [<!ENTITY x SYSTEM \"file:///C:/Windows/win.ini\">]>"),
        ];
        var clock = Stopwatch.StartNew();
        foreach (var bytes in bad)
        {
            var doc = Read("a.docx", bytes);
            Assert.Equal((null, null, false), (doc.Html, doc.Text, doc.Cut));
            Assert.Contains("워드 문서로 열지 못했어요", doc.Why);
        }
        // 짧은 태그로 긴 주소를 되풀이해도 결과가 상한에서 멈춘다
        var link = "<w:hyperlink r:id=\"ok\"><w:r><w:t>x</w:t></w:r></w:hyperlink>";
        var links = Read("a.docx", Docx($"<w:p>{string.Concat(Enumerable.Repeat(link, 100_000))}</w:p>"));
        Assert.True(links.Cut);
        Assert.InRange(links.Html!.Length, 1_000_000, 2_100_000);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), clock.Elapsed.ToString());
    }
}
