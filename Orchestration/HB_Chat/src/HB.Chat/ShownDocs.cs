using System.Net;
using System.Text;
using HB.Orchestration.ChatUi;

namespace HB.Chat;

/// <summary>보여 준 문서의 글: Html(Markdown · 표 · 워드) 아니면 Text(글자 그대로). 둘 다 null이면 Why가 까닭. Cut은 길어서 앞부분만 담은 것.</summary>
public sealed record ShownDocJson(string? Html, string? Text, string? Why, bool Cut);

/// <summary>file_show로 보인 파일 가운데 대화에서 바로 읽는 문서 — .md · .txt · .log · .csv · .tsv · .docx.</summary>
public static class ShownDocs
{
    /// <summary>화면에 싣는 글자 수 · 표의 줄과 칸. 넘으면 앞부분만.</summary>
    public const int MaxChars = 200_000, MaxRows = 500, MaxColumns = 50;

    private enum Kind { None, Markdown, Text, Table, Word }

    private static Kind KindOf(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".md" or ".markdown" => Kind.Markdown,
        ".txt" or ".log" => Kind.Text,
        ".csv" or ".tsv" => Kind.Table,
        ".docx" => Kind.Word,
        _ => Kind.None,
    };

    public static bool IsDoc(string name) => KindOf(name) != Kind.None;

    /// <summary>path의 글. 종류는 name으로 — 사본 파일 이름에는 확장자가 없다.</summary>
    public static ShownDocJson Read(string path, string name)
    {
        if (KindOf(name) == Kind.Word) return Docx.Read(path, MaxChars);
        var (text, why) = WorkspaceFiles.Read(new FileInfo(path));
        if (text is null) return new(null, null, why, false);
        var cut = text.Length > MaxChars;
        if (cut) text = Head(text);
        switch (KindOf(name))
        {
            case Kind.Markdown:
                try { return new(SafeMarkdown.ToHtml(text, SafeMarkdown.Default), null, null, cut); }
                catch (ArgumentException) { return new(null, text, null, cut); } // 인용 · 목록이 너무 깊이 겹친 글은 Markdig가 그만둔다 — 글자 그대로 보인다
            case Kind.Table:
                var (table, more) = Table(text, Path.GetExtension(name).Equals(".tsv", StringComparison.OrdinalIgnoreCase) ? '\t' : Separator(text));
                return new(table, null, null, cut || more);
            default: return new(null, text, null, cut);
        }
    }

    /// <summary>앞 <see cref="MaxChars"/>자 — 되도록 줄 끝에서 자른다.</summary>
    private static string Head(string text)
    {
        var line = text.LastIndexOf('\n', MaxChars - 1);
        if (line > MaxChars / 2) return text[..(line + 1)];
        return text[..(char.IsHighSurrogate(text[MaxChars - 1]) ? MaxChars - 1 : MaxChars)];
    }

    /// <summary>separator로 나눈 글 → 표 (첫 줄이 머리). More는 줄이나 칸이 많아 뒤를 뺀 것.</summary>
    private static (string Html, bool More) Table(string text, char separator)
    {
        var rows = Rows(text, separator).Take(MaxRows + 1).ToList();
        var more = rows.Count > MaxRows || rows.Any(r => r.Count > MaxColumns);
        if (rows.Count > MaxRows) rows.RemoveAt(MaxRows);
        if (rows.Count == 0) return ("", false);
        var width = Math.Min(rows.Max(r => r.Count), MaxColumns);
        var html = new StringBuilder("<table>");
        for (var i = 0; i < rows.Count; i++)
        {
            var cell = i == 0 ? "th" : "td";
            html.Append(i switch { 0 => "<thead><tr>", 1 => "<tbody><tr>", _ => "<tr>" });
            for (var c = 0; c < width; c++)
                html.Append($"<{cell}>").Append(c < rows[i].Count ? WebUtility.HtmlEncode(rows[i][c]).Replace("\n", "<br>") : "").Append($"</{cell}>");
            html.Append(i == 0 ? "</tr></thead>\n" : "</tr>\n");
        }
        return (html.Append(rows.Count > 1 ? "</tbody></table>" : "</table>").ToString(), more);
    }

    /// <summary>쉼표 · 탭 · 세미콜론 가운데 첫 줄에서 따옴표 밖에 가장 많은 것. 하나도 없으면 쉼표.</summary>
    private static char Separator(string text)
    {
        Dictionary<char, int> found = new() { [','] = 0, ['\t'] = 0, [';'] = 0 };
        var (quoted, start) = (false, true); // 칸을 시작하는 따옴표만 따옴표다 — 5" 화면처럼 가운데의 것은 글자
        foreach (var c in text)
        {
            if (c == '"' && (quoted || start)) (quoted, start) = (!quoted, quoted); // ""는 닫았다가 바로 다시 연다
            else if (quoted) continue;
            else if (c == '\n') break;
            else if (start = found.TryGetValue(c, out var n)) found[c] = n + 1;
        }
        return found.MaxBy(f => f.Value).Key;
    }

    /// <summary>한 줄씩. 따옴표로 시작한 칸은 그 안의 나누는 글자 · 줄바꿈도 글이고 ""는 따옴표 하나다. 빈 줄은 건너뛴다.</summary>
    private static IEnumerable<List<string>> Rows(string text, char separator)
    {
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '"') cell.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"' && cell.Length == 0) quoted = true;
            else if (c == separator || c == '\n')
            {
                row.Add(cell.ToString());
                cell.Clear();
                if (c != '\n') continue;
                if (row is not [""]) yield return row;
                row = [];
            }
            else cell.Append(c);
        }
        if (cell.Length > 0 || row.Count > 0) yield return [.. row, cell.ToString()];
    }
}
