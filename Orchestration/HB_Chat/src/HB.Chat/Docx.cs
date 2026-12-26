using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace HB.Chat;

/// <summary>
/// 워드 문서(.docx)의 글을 화면용 HTML로: 제목 · 굵게 · 기울임 · 취소선 · 목록 · 표 · http 링크. 그림은 "[그림]", 지운 글(변경 추적)과 배치 · 머리글 · 각주는 뺀다.
/// 믿을 수 없는 파일이라 글은 모두 이스케이프하고, 푼 크기 · 겹침 · 결과 길이에 상한을 두고, DTD와 바깥 주소는 읽지 않는다.
/// </summary>
internal static class Docx
{
    /// <summary>XML 한 조각의 글자 수 · 겹침 (XElement는 6만 겹에서 수십 초가 걸린다) · 문단과 표 안의 겹침 · 만든 HTML 길이.</summary>
    private const int MaxXml = 8 * 1024 * 1024, MaxXmlDepth = 200, MaxNesting = 32, MaxHtml = 2_000_000;

    /// <summary>글이 maxChars를 넘으면 앞부분만 (Cut). 워드 문서로 못 열면 null.</summary>
    public static (string Html, bool Cut)? ToHtml(string path, int maxChars)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            if (Load(zip, "word/document.xml") is not { } doc) return null;
            var writer = new Writer(Load(zip, "word/styles.xml"), Load(zip, "word/numbering.xml"), Load(zip, "word/_rels/document.xml.rels"), maxChars);
            return (writer.Write(doc), writer.Cut);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or XmlException) { return null; }
    }

    private static XElement? Load(ZipArchive zip, string name)
    {
        if (zip.GetEntry(name) is not { } entry) return null;
        using (var first = Reader(entry))
            while (first.Read())
                if (first.Depth > MaxXmlDepth) throw new XmlException("너무 깊이 겹친 문서");
        using var reader = Reader(entry);
        return XElement.Load(reader);
    }

    private static XmlReader Reader(ZipArchiveEntry entry) => XmlReader.Create(entry.Open(),
        new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxXml, CloseInput = true });

    private static XElement? Child(XElement? e, string name) => e?.Elements().FirstOrDefault(x => x.Name.LocalName == name);

    private static string? Attr(XElement? e, string name) => e?.Attributes().FirstOrDefault(a => a.Name.LocalName == name)?.Value;

    /// <summary>&lt;w:이름 w:val="…"/&gt;의 값.</summary>
    private static string? Val(XElement? e, string child) => Attr(Child(e, child), "val");

    private static bool On(XElement? props, string name) => Child(props, name) is { } e && Attr(e, "val") is not ("0" or "false" or "none");

    private static int? Number(string? text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    private sealed class Writer(XElement? styles, XElement? numbering, XElement? rels, int maxChars)
    {
        private readonly StringBuilder _out = new();
        private int _chars;
        private readonly Stack<(bool Ordered, int Level)> _lists = new(); // 열린 목록 — 안쪽이 위
        private readonly Dictionary<string, int[]> _counts = []; // 번호 묶음 → 단계마다 지금 번호 (사이에 문단이 끼어도 이어 센다)
        private readonly Dictionary<string, Look> _styles = Index(styles, "style", "styleId", e => LookOf(Child(e, "pPr"), Val(e, "basedOn"), Val(e, "name") ?? ""));
        private readonly Dictionary<string, string?> _nums = Index(numbering, "num", "numId", e => Val(e, "abstractNumId"));
        private readonly Dictionary<string, bool[]> _ordered = Index(numbering, "abstractNum", "abstractNumId", OrderedLevels);
        private readonly Dictionary<string, string?> _links = Index(rels, "Relationship", "Id", e => HttpUrl(Attr(e, "Target")));

        /// <summary>상한에 걸려 뒤를 뺐다.</summary>
        public bool Cut { get; private set; }

        private static Dictionary<string, T> Index<T>(XElement? root, string element, string key, Func<XElement, T> value) =>
            (root?.Elements() ?? []).Where(e => e.Name.LocalName == element && Attr(e, key) is not null).DistinctBy(e => Attr(e, key)).ToDictionary(e => Attr(e, key)!, value);

        public string Write(XElement document)
        {
            if (Child(document, "body") is { } body) Blocks(body, 0);
            CloseLists(-1);
            return _out.ToString();
        }

        /// <param name="pending">아직 _out에 붙이지 않은 문단 길이.</param>
        private bool Full(int pending = 0) => Cut |= _chars > maxChars || _out.Length + pending > MaxHtml;

        private void Blocks(XElement at, int depth)
        {
            if (depth > MaxNesting) return;
            foreach (var e in at.Elements())
            {
                if (Full()) return;
                switch (e.Name.LocalName)
                {
                    case "p": Paragraph(e, depth); break;
                    case "tbl": Table(e, depth); break;
                    case "sdt": if (Child(e, "sdtContent") is { } content) Blocks(content, depth + 1); break;
                    case "customXml" or "ins" or "moveTo": Blocks(e, depth + 1); break;
                }
            }
        }

        private void Paragraph(XElement p, int depth)
        {
            var text = new StringBuilder();
            Inline(p, text, depth);
            if (text.Length == 0) return;
            var look = Resolve(Child(p, "pPr"));
            if (look.Heading is > 0 and var level)
            {
                CloseLists(-1);
                _out.Append($"<h{level}>").Append(text).Append($"</h{level}>\n");
            }
            else if (look.Num is not (null or "0")) ListItem(look.Num, Math.Min(look.Level ?? 0, 8), text); // 0번 묶음은 "목록 아님"
            else
            {
                CloseLists(-1);
                _out.Append("<p>").Append(text).Append("</p>\n");
            }
        }

        private void ListItem(string num, int level, StringBuilder text)
        {
            var ordered = _nums.GetValueOrDefault(num) is { } id && _ordered.TryGetValue(id, out var levels) && levels[level];
            CloseLists(level);
            if (_lists.TryPeek(out var open) && open.Level == level && open.Ordered != ordered) CloseLists(level - 1);
            if (!_counts.TryGetValue(num, out var counts)) _counts[num] = counts = new int[9];
            var n = ++counts[level];
            Array.Clear(counts, level + 1, counts.Length - level - 1);
            if (_lists.TryPeek(out open) && open.Level == level) _out.Append("</li>\n");
            else
            {
                _out.Append(!ordered ? "<ul>" : n > 1 ? $"<ol start=\"{n}\">" : "<ol>");
                _lists.Push((ordered, level));
            }
            _out.Append("<li>").Append(text);
        }

        /// <summary>level보다 안쪽 목록을 닫는다 (-1이면 모두).</summary>
        private void CloseLists(int level)
        {
            while (_lists.TryPeek(out var open) && open.Level > level) _out.Append("</li>").Append(_lists.Pop().Ordered ? "</ol>\n" : "</ul>\n");
        }

        private void Table(XElement table, int depth)
        {
            CloseLists(-1);
            _out.Append("<table>");
            foreach (var row in table.Elements().Where(e => e.Name.LocalName == "tr").TakeWhile(_ => !Full()))
            {
                _out.Append("<tr>");
                foreach (var cell in row.Elements().Where(e => e.Name.LocalName == "tc").TakeWhile(_ => !Full()))
                {
                    _out.Append(Number(Val(Child(cell, "tcPr"), "gridSpan")) is { } span and > 1 and < 100 ? $"<td colspan=\"{span}\">" : "<td>");
                    Blocks(cell, depth + 1);
                    CloseLists(-1);
                    _out.Append("</td>");
                }
                _out.Append("</tr>\n");
            }
            _out.Append("</table>\n");
        }

        private void Inline(XElement at, StringBuilder to, int depth)
        {
            if (depth > MaxNesting) return;
            foreach (var e in at.Elements())
            {
                if (Full(to.Length)) return;
                switch (e.Name.LocalName)
                {
                    case "r": Run(e, to); break;
                    case "hyperlink":
                        var url = Attr(e, "id") is { } id ? _links.GetValueOrDefault(id) : null;
                        if (url is not null) to.Append($"<a href=\"{WebUtility.HtmlEncode(url)}\">");
                        Inline(e, to, depth + 1);
                        if (url is not null) to.Append("</a>");
                        break;
                    case "ins" or "moveTo" or "smartTag" or "fldSimple" or "customXml": Inline(e, to, depth + 1); break;
                    case "sdt": if (Child(e, "sdtContent") is { } content) Inline(content, to, depth + 1); break;
                    case "oMath" or "oMathPara": Text(e.Value, to); break;
                }
            }
        }

        private void Text(string text, StringBuilder to)
        {
            var left = maxChars + 1 - _chars; // 한 문단에 다 든 긴 글도 여기서 잘린다
            if (text.Length > left) (text, Cut) = (text[..Math.Max(0, left)], true);
            _chars += text.Length;
            to.Append(WebUtility.HtmlEncode(text));
        }

        private void Run(XElement run, StringBuilder to)
        {
            var props = Child(run, "rPr");
            if (On(props, "vanish")) return;
            var text = new StringBuilder();
            foreach (var e in run.Elements())
                switch (e.Name.LocalName)
                {
                    case "t": Text(e.Value, text); break;
                    case "tab": text.Append(' '); break;
                    case "br" or "cr": text.Append("<br>"); break;
                    case "noBreakHyphen": text.Append('-'); break;
                    case "drawing" or "pict" or "object" or "AlternateContent": text.Append("[그림]"); break;
                }
            if (text.Length == 0) return;
            string[] tags = [.. new[] { ("b", "strong"), ("i", "em"), ("strike", "del") }.Where(t => On(props, t.Item1)).Select(t => t.Item2)];
            foreach (var tag in tags) to.Append($"<{tag}>");
            to.Append(text);
            foreach (var tag in tags.Reverse()) to.Append($"</{tag}>");
        }

        /// <summary>문단 모양 — 문단에 없는 값은 스타일과 그 바탕 스타일에서 (서로를 바탕으로 삼은 문서가 있어 12개까지).</summary>
        private Look Resolve(XElement? props)
        {
            var look = LookOf(props, Val(props, "pStyle"), "");
            for (var i = 0; i < 12 && look.Base is { } id && _styles.TryGetValue(id, out var style); i++)
                look = new(style.Base, look.Heading ?? style.Heading, look.Num ?? style.Num, look.Level ?? style.Level);
            return look;
        }
    }

    /// <summary>문단이나 스타일에 적힌 모양. Heading은 제목 단계 1~4 (0 = 제목 아님), Num · Level은 목록의 번호 묶음과 단계, Base는 바탕 스타일. null은 적히지 않은 것.</summary>
    private readonly record struct Look(string? Base, int? Heading, string? Num, int? Level);

    /// <param name="name">스타일 이름 — "Title" · "heading 2"는 언어와 상관없이 이 이름이다. 문단이면 빈 글.</param>
    private static Look LookOf(XElement? props, string? @base, string name)
    {
        int? heading = name.Equals("Title", StringComparison.OrdinalIgnoreCase) ? 1
            : Number(Val(props, "outlineLvl")) is { } level ? level < 9 ? Math.Min(level + 1, 4) : 0 // 9 = 본문
            : name.StartsWith("heading ", StringComparison.OrdinalIgnoreCase) && Number(name[8..]) is { } n ? Math.Clamp(n, 1, 4) : null;
        var list = Child(props, "numPr");
        return new(@base, heading, Val(list, "numId"), Number(Val(list, "ilvl")));
    }

    /// <summary>목록 단계(0~8)마다 번호를 매기는지 (아니면 점).</summary>
    private static bool[] OrderedLevels(XElement list)
    {
        var ordered = new bool[9];
        foreach (var e in list.Elements().Where(e => e.Name.LocalName == "lvl"))
            if (Number(Attr(e, "ilvl")) is < 9 and var level) ordered[level] = Val(e, "numFmt") is not (null or "bullet" or "none");
        return ordered;
    }

    private static string? HttpUrl(string? target) => Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? target : null;
}
