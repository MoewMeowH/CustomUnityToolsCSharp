using System.Text.RegularExpressions;
using HB.Orchestration.ChatUi;
using Markdig;
using Markdig.Syntax;

namespace HB.Chat;

/// <summary>
/// 답하는 중인 글을 그린 것. Done은 더 바뀌지 않는 앞 덩어리들, Tail은 아직 이어지는 마지막 덩어리,
/// Cut은 Tail이 시작하는 글자 자리 (줄 끝은 \n으로 센다) — 다음에는 여기부터 보내면 된다.
/// </summary>
public sealed record LiveHtmlJson(int Cut, string Done, string Tail);

/// <summary>
/// 답하는 중인 글을 끝난 답과 같은 Markdown으로 그린다. 마지막 덩어리(문단 · 목록 · 표 · 코드)만 다음 글에 따라 바뀌므로 나눠 준다.
/// 반쯤 온 표시(**굵게 · `코드 · [글](주소 · 표 머리줄)는 닫아 주거나 다 올 때까지 빼서, 기호가 보였다 사라지지 않게 한다.
/// </summary>
public static partial class LiveMarkdown
{
    /// <summary>안 닫힌 [를 이만큼까지만 기다린다 — 넘으면 링크가 아니라 글로 본다.</summary>
    private const int MaxHeld = 400;

    /// <param name="open">글이 더 이어지면 true. false면 다듬지 않고 온 그대로 그린다.</param>
    public static LiveHtmlJson Render(string text, bool open)
    {
        text = text.Replace("\r\n", "\n"); // 브라우저가 폼의 줄 끝을 바꿔 보낸다
        var cut = LastBlock(text);
        var tail = text[cut..];
        return new(cut, Html(text[..cut]), Html(open ? Tidy(tail) : tail));
    }

    /// <summary>스티커는 끝난 답에서 그림이 된다 — 흐르는 동안에는 감춘다.</summary>
    private static string Html(string text) => StickerRenderer.Remove(SafeMarkdown.ToHtml(text, SafeMarkdown.Default));

    /// <summary>마지막 덩어리가 시작하는 줄의 자리. 덩어리가 하나뿐이면 0. 끝줄이 표시뿐이면 앞줄에 이어질 수 있어 빼고 본다.</summary>
    private static int LastBlock(string text)
    {
        var line = text.LastIndexOf('\n') + 1;
        if (Undecided(text[line..])) text = text[..line];
        List<Block> blocks;
        try { blocks = [.. Markdown.Parse(text, SafeMarkdown.Default).Where(b => b is not LinkReferenceDefinitionGroup)]; }
        catch (ArgumentException) { return 0; } // 너무 깊이 겹친 글 — 통째로 글자 그대로 보인다
        return blocks.Count < 2 ? 0 : text.LastIndexOf('\n', blocks[^1].Span.Start) + 1;
    }

    /// <summary>표시뿐이라 무엇이 될지 다음 글자를 봐야 아는 줄.</summary>
    private static bool Undecided(string line) => Fence().IsMatch(line) || Marker().IsMatch(line);

    /// <summary>마지막 덩어리의 반쯤 온 표시를 닫거나 뺀다.</summary>
    internal static string Tidy(string text)
    {
        var lines = text.Split('\n');
        if (InFence(lines[..^1])) return FenceEnd().IsMatch(lines[^1]) ? text[..^lines[^1].Length] : text;
        if (Undecided(lines[^1]) || Marker().IsMatch(TidyInline(lines[^1]))) lines[^1] = ""; // 반쯤 온 링크를 빼면 표시만 남는 줄도 (- [글)
        if (TidyTable(lines) is { } table) return table;

        // 꾸밈은 한 문단 안에서만 이어진다 — 마지막 문단 · 목록 줄만 본다
        var from = lines.Length - 1;
        while (from > 0 && !BlockStart().IsMatch(lines[from]) && !Blank().IsMatch(lines[from - 1])) from--;
        var above = string.Concat(lines[..from].Select(l => l + "\n"));
        return above + TidyInline(string.Join('\n', lines[from..]));
    }

    private static bool InFence(string[] lines)
    {
        string? open = null;
        foreach (var line in lines)
        {
            if (Fence().Match(line) is not { Success: true } m) continue;
            var fence = m.Groups[1].Value;
            if (open is null) open = fence;
            else if (fence.StartsWith(open, StringComparison.Ordinal) && FenceEnd().IsMatch(line)) open = null;
        }
        return open is not null;
    }

    /// <summary>표는 머리줄과 구분줄이 다 와야 보이고, 오고 있는 줄은 닫힌 칸까지만 보인다. 끝이 표가 아니면 null.</summary>
    private static string? TidyTable(string[] lines)
    {
        static bool IsRow(string line) => line.TrimStart().StartsWith('|');
        var last = lines.Length - 1;
        var top = last;
        while (top > 0 && IsRow(lines[top - 1])) top--;
        if (!IsRow(lines[last]) && (lines[last].Length > 0 || top == last)) return null;
        if (last - top < 2) return string.Join('\n', lines[..top]);
        var row = lines[last];
        var end = row.LastIndexOf('|');
        lines[last] = end > row.IndexOf('|') ? row[..(end + 1)] : "";
        return string.Join('\n', lines);
    }

    /// <summary>문단 끝까지 안 닫힌 꾸밈을 닫는다. 링크 · 그림은 주소까지 다 와야 보인다 (hold — 마지막 하나만 기다린다).</summary>
    private static string TidyInline(string s, bool hold = true)
    {
        // 여는 것인지 닫는 것인지 다음 글자를 봐야 안다. 말끝에 흔한 ! · ~ 하나는 둔다 — 이 뒤로 글이 한참 안 올 수도 있다
        s = s.TrimEnd('*', '_', '`', '\\');
        if (s.Contains("~~")) s = s.TrimEnd('~');
        var open = new Stack<string>();
        int depth = 0, bracket = 0;
        bool Held() => hold && depth > 0 && s.Length - bracket < MaxHeld && s.IndexOf('\n', bracket) < 0;
        string BeforeBracket() => TidyInline(s[..bracket], hold: false);

        for (var i = ListMark().Match(s).Length; i < s.Length;)
        {
            var c = s[i];
            var n = 1; // 같은 기호가 이어진 수
            while (c is '`' or '*' or '_' or '~' && i + n < s.Length && s[i + n] == c) n++;
            switch (c)
            {
                case '\\':
                    n = 2;
                    break;
                case '`':
                    var end = CodeEnd(s, i + n, n);
                    if (end < 0) return Held() ? BeforeBracket() : Close(s + new string('`', n), open);
                    n = end - i;
                    break;
                case '*' or '_' or '~':
                    var prev = i > 0 ? s[i - 1] : ' ';
                    var next = i + n < s.Length ? s[i + n] : ' ';
                    var mark = new string(c, n);
                    if (c == '~' && n == 1 || c == '_' && char.IsLetterOrDigit(prev) && char.IsLetterOrDigit(next)) break;
                    if (open.TryPeek(out var top) && top == mark && !char.IsWhiteSpace(prev)) open.Pop();
                    // 기호 하나는 짝이 안 올 때가 많다 (_player · *참고 · *.cs) — 두면 바깥 꾸밈까지 깨지는 굵은 글 안에서만 닫는다
                    else if (n > 1 ? !char.IsWhiteSpace(next) : open.Count > 0 && char.IsLetterOrDigit(next) && !char.IsLetterOrDigit(prev)) open.Push(mark);
                    break;
                case '[':
                    if (depth++ == 0) bracket = i > 0 && s[i - 1] == '!' ? i - 1 : i;
                    break;
                case ']' when depth > 0:
                    if (i + 1 == s.Length && Held()) return BeforeBracket(); // 뒤에 (주소)가 올 수 있다
                    if (i + 1 < s.Length && s[i + 1] == '(')
                    {
                        var close = s.IndexOf(')', i);
                        if (close < 0 && Held()) return BeforeBracket();
                        if (close > 0) n = close - i + 1;
                    }
                    depth--;
                    break;
            }
            i += n;
        }
        return Held() ? BeforeBracket() : Close(s, open);
    }

    private static string Close(string s, Stack<string> open) => s.TrimEnd() + string.Concat(open);

    /// <summary>from 뒤에서 `가 꼭 n개 이어진 곳의 끝. 없으면 -1.</summary>
    private static int CodeEnd(string s, int from, int n)
    {
        for (var i = s.IndexOf('`', from); i >= 0; i = s.IndexOf('`', i))
        {
            var start = i;
            while (i < s.Length && s[i] == '`') i++;
            if (i - start == n) return i;
            if (i == s.Length) break;
        }
        return -1;
    }

    /// <summary>코드 울타리로 시작하는 줄 (목록 · 인용 안 포함).</summary>
    [GeneratedRegex(@"^[\s>]*(?:(?:[-*+]|\d+[.)])\s+)?(`{3,}(?=[^`]*$)|~{3,})")]
    private static partial Regex Fence();

    [GeneratedRegex(@"^[\s>]*(?:`+|~+)\s*$")]
    private static partial Regex FenceEnd();

    /// <summary>표시 글자나 번호뿐인 줄 — 목록 · 제목 · 가로줄 · 표 구분줄 · 굵게 가운데 무엇인지 아직 모른다.</summary>
    [GeneratedRegex(@"^[\s>\-*+_=#`~|:]*(?:\d+[.)]?\s*)?$")]
    private static partial Regex Marker();

    /// <summary>앞줄과 이어지지 않는 줄: 목록 · 제목 · 표.</summary>
    [GeneratedRegex(@"^[\s>]*(?:(?:[-*+]|\d+[.)]|#{1,6})\s|\|)")]
    private static partial Regex BlockStart();

    [GeneratedRegex(@"^[\s>]*$")]
    private static partial Regex Blank();

    [GeneratedRegex(@"^[\s>]*(?:[-*+]|\d+[.)])\s+")]
    private static partial Regex ListMark();
}
