using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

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

    /// <summary>그리기를 그만두는 글(너무 깊이 겹친 것)은 글자 그대로 보인다.</summary>
    [Fact]
    public void Markdown_TooDeep_StaysText()
    {
        var deep = new string('>', 5000) + " 글";
        Assert.Equal(new ShownDocJson($"<pre class=\"plain\">{deep.Replace(">", "&gt;")}</pre>", null, null, false), Read("a.md", deep));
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
    [InlineData("5\" 화면;값\n1;2", 2)] // 칸 가운데의 따옴표는 글자
    [InlineData("\"가 \"\"나;다;라\"\"\",마\n1,2", 2)]
    [InlineData("가,나,다\t라\n1\t2", 2, "a.tsv")] // .tsv는 늘 탭
    public void Csv_FindsSeparator(string text, int columns, string name = "a.csv") =>
        Assert.Equal(columns, Table(text, name)[..Table(text, name).IndexOf("</thead>", StringComparison.Ordinal)].Split("<th>").Length - 1);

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
        <w:abstractNum w:abstractNumId="7"><w:lvl w:ilvl="0"><w:start w:val="1"/><w:numFmt w:val="decimal"/></w:lvl><w:lvl w:ilvl="1"><w:numFmt w:val="bullet"/></w:lvl></w:abstractNum>
        <w:abstractNum w:abstractNumId="8"><w:lvl w:ilvl="0"><w:numFmt w:val="bullet"/></w:lvl></w:abstractNum>
        <w:num w:numId="1"><w:abstractNumId w:val="7"/></w:num><w:num w:numId="2"><w:abstractNumId w:val="8"/></w:num>
        """;

    private const string Links = """
        <Relationship Id="ok" Target="https://example.com/?a=1&amp;b=&quot;2"/><Relationship Id="js" Target="javascript:alert(1)"/><Relationship Id="file" Target="file:///C:/a.txt"/>
        """;

    private const string W = "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"";

    private static byte[] Zip(params (string Name, string Xml)[] parts)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create))
            foreach (var (name, xml) in parts)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(xml);
            }
        return memory.ToArray();
    }

    private static string Document(string body) => $"<w:document {W}><w:body>{body}</w:body></w:document>";

    private static string Rels(string items) => $"<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">{items}</Relationships>";

    private static byte[] Docx(string body, string head = "", string numbering = Numbering) => Zip(
        ("word/document.xml", head + Document(body)), ("word/styles.xml", $"<w:styles {W}>{Styles}</w:styles>"),
        ("word/numbering.xml", $"<w:numbering {W}>{numbering}</w:numbering>"), ("word/_rels/document.xml.rels", Rels(Links)));

    private static string P(string text, string props = "") => $"<w:p><w:pPr>{props}</w:pPr><w:r><w:t>{text}</w:t></w:r></w:p>";

    private static string Item(string text, int num, int level) => P(text, $"<w:numPr><w:ilvl w:val=\"{level}\"/><w:numId w:val=\"{num}\"/></w:numPr>");

    private string Word(byte[] docx) => Read("a.docx", docx).Html!.Replace("\n", "");

    private string Word(string body) => Word(Docx(body));

    [Fact]
    public void Word_HeadingsAndRuns()
    {
        Assert.Equal("<h1>보고서</h1><h1>요약</h1><h1>내 것</h1><h3>직접</h3><p>본문</p><p>돌기</p>",
            Word(P("보고서", "<w:pStyle w:val=\"t\"/>") + P("요약", "<w:pStyle w:val=\"1\"/>") + P("내 것", "<w:pStyle w:val=\"mine\"/>") +
                 P("직접", "<w:outlineLvl w:val=\"2\"/>") + P("본문", "<w:pStyle w:val=\"1\"/><w:outlineLvl w:val=\"9\"/>") + P("돌기", "<w:pStyle w:val=\"loop\"/>") + "<w:p/>"));
        Assert.Equal("<p>보통</p>", Word("<w:p><w:r><w:rPr><w:b w:val=\"off\"/></w:rPr><w:t>보통</w:t></w:r></w:p>"));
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

    /// <summary>워드가 실제로 매기는 번호: 번호 묶음(num)이 달라도 바탕(abstractNum)이 같으면 이어 세고, startOverride는 그 묶음을 처음 쓸 때 한 번만 다시 시작한다. w:start가 없으면 0부터.</summary>
    [Fact]
    public void Word_Numbers_LikeWord()
    {
        static string Level(int level, int? start) => $"<w:lvl w:ilvl=\"{level}\">{(start is null ? "" : $"<w:start w:val=\"{start}\"/>")}<w:numFmt w:val=\"decimal\"/></w:lvl>";
        static string List(int id, int? first, int? second) => $"<w:abstractNum w:abstractNumId=\"{id}\">{Level(0, first)}{Level(1, second)}</w:abstractNum>";
        static string Num(int id, int list, string more = "") => $"<w:num w:numId=\"{id}\"><w:abstractNumId w:val=\"{list}\"/>{more}</w:num>";
        static string Restart(int level, int at) => $"<w:lvlOverride w:ilvl=\"{level}\"><w:startOverride w:val=\"{at}\"/></w:lvlOverride>";
        var numbering = List(1, 1, 1) + List(2, 5, 1) + List(3, null, null) + Num(1, 1) + Num(2, 1) + Num(3, 1, Restart(0, 1)) + Num(4, 2) + Num(5, 3) + Num(6, 1, Restart(1, 3));
        // (번호 묶음, 단계, 워드가 매긴 번호)
        (int Num, int Level, int Shown)[] items =
        [
            (1, 0, 1), (1, 0, 2), (2, 0, 3), (2, 0, 4), (3, 0, 1), (3, 0, 2), (1, 0, 3), (4, 0, 5), (4, 0, 6), (5, 0, 0), (5, 0, 1),
            (6, 0, 4), (6, 1, 3), (6, 1, 4), (6, 0, 5), (6, 1, 3), (1, 1, 4), (3, 0, 6), (3, 1, 1),
        ];
        var html = Word(Docx(string.Concat(items.Select(i => Item("·", i.Num, i.Level))), numbering: numbering));
        Assert.Equal(items.Select(i => i.Shown), Shown(html));

        // 브라우저가 매기는 번호: <ol start>부터 <li>마다 하나씩
        static IEnumerable<int> Shown(string html)
        {
            var next = new Stack<int>();
            foreach (Match tag in Regex.Matches(html, "<ol(?: start=\"(\\d+)\")?>|</ol>|<li>"))
                if (tag.Value == "</ol>") next.Pop();
                else if (tag.Value != "<li>") next.Push(tag.Groups[1].Success ? int.Parse(tag.Groups[1].Value) : 1);
                else
                {
                    yield return next.Peek();
                    next.Push(next.Pop() + 1);
                }
        }
    }

    /// <summary>본문 · 스타일 · 번호 조각의 이름은 관계 파일(.rels)이 정한다. 딸린 조각이 깨졌으면 본문만이라도 보인다.</summary>
    [Fact]
    public void Word_PartNames_FromRels_AndBrokenSideParts()
    {
        static string To(string type, string target) => $"<Relationship Id=\"{type}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/{type}\" Target=\"{target}\"/>";
        var body = Document(P("제목", "<w:pStyle w:val=\"1\"/>") + Item("하나", 1, 0));
        foreach (var main in new[] { "/word/document2.xml", "word/document2.xml" })
            Assert.Equal("<h1>제목</h1><ol><li>하나</li></ol>", Word(Zip(("_rels/.rels", Rels(To("extended-properties", "docProps/app.xml") + To("officeDocument", main))),
                ("word/document2.xml", body), ("word/_rels/document2.xml.rels", Rels(To("styles", "styles2.xml") + To("numbering", "/word/numbering2.xml"))),
                ("word/styles2.xml", $"<w:styles {W}>{Styles}</w:styles>"), ("word/numbering2.xml", $"<w:numbering {W}>{Numbering}</w:numbering>"))));
        var huge = new string(' ', 9 * 1024 * 1024);
        foreach (var bad in new[] { "<w:styles", huge })
            Assert.Equal("<p>제목</p><ul><li>하나</li></ul>", Word(Zip(("_rels/.rels", bad), ("word/document.xml", body), ("word/styles.xml", bad), ("word/numbering.xml", bad), ("word/_rels/document.xml.rels", bad))));
    }

    [Fact]
    public void Word_Table_LinksAndTrackedChanges()
    {
        Assert.Equal("<table><tr><td><p>가</p></td><td><p>나</p></td></tr><tr><td colspan=\"2\"><ul><li>점</li></ul></td></tr></table><p>뒤</p>",
            Word($"<w:tbl><w:tr><w:tc>{P("가")}</w:tc><w:tc>{P("나")}</w:tc></w:tr><w:tr><w:tc><w:tcPr><w:gridSpan w:val=\"2\"/></w:tcPr>{Item("점", 2, 0)}</w:tc></w:tr></w:tbl>{P("뒤")}"));
        // 내용 컨트롤 · customXml로 감싼 줄과 칸
        static string Control(string inside) => $"<w:sdt><w:sdtPr/><w:sdtContent>{inside}</w:sdtContent></w:sdt>";
        string Cell(string text) => $"<w:tc>{P(text)}</w:tc>";
        Assert.Equal("<table><tr><td><p>가</p></td><td><p>나</p></td></tr><tr><td><p>다</p></td></tr><tr><td><p>라</p></td></tr></table>",
            Word($"<w:tbl><w:tr>{Cell("가")}{Control(Cell("나"))}</w:tr>{Control(Control($"<w:tr>{Cell("다")}</w:tr>"))}<w:customXml><w:tr><w:customXml>{Cell("라")}</w:customXml></w:tr></w:customXml></w:tbl>"));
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
            Encoding.UTF8.GetBytes("글"), [], Docx(deep), Docx("<w:p>"), Zip(("a.txt", "글")),
            Docx(P("&x;"), "<!DOCTYPE w:document [<!ENTITY x SYSTEM \"file:///C:/Windows/win.ini\">]>"),
        ];
        var clock = Stopwatch.StartNew();
        foreach (var bytes in bad)
        {
            var doc = Read("a.docx", bytes);
            Assert.Equal((null, null, false), (doc.Html, doc.Text, doc.Cut));
            Assert.Contains("워드 문서로 열지 못했어요", doc.Why);
        }
        // 멀쩡하지만 너무 큰 것 — 푼 크기, 짧은 태그가 아주 많은 것
        foreach (var body in new[] { $"<w:p>{new string(' ', 9 * 1024 * 1024)}</w:p>", string.Concat(Enumerable.Repeat("<w:p/>", 1_300_000)) })
            Assert.Equal(new ShownDocJson(null, null, "워드 문서가 너무 커서 여기서 열지 않아요.", false), Read("a.docx", Docx(body)));
        // 짧은 태그로 긴 주소를 되풀이해도 결과가 상한에서 멈춘다
        var link = "<w:hyperlink r:id=\"ok\"><w:r><w:t>x</w:t></w:r></w:hyperlink>";
        var links = Read("a.docx", Docx($"<w:p>{string.Concat(Enumerable.Repeat(link, 100_000))}</w:p>"));
        Assert.True(links.Cut);
        Assert.InRange(links.Html!.Length, 1_000_000, 2_100_000);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), clock.Elapsed.ToString());
    }
}
