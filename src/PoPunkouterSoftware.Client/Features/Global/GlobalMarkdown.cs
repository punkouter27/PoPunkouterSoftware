using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace PoPunkouterSoftware.Client;

/// <summary>
/// Small Markdown → HTML for the /global documents: the UNITE rules (/global/unite), the standards
/// (/global/standards) and the lessons' one-line texts. It knows headings, fenced code, paragraphs,
/// bullet and numbered lists (nested by indentation), pipe tables, and inline `code`, **bold** and
/// http(s) links. Everything is HTML-encoded before any markup is added, so a document can never
/// inject an element or an attribute, and only http(s) links become anchors.
/// </summary>
/// <remarks>
/// Pipe tables become a plain <c>&lt;table class="app-table"&gt;</c> in an <c>app-table-scroll</c> frame.
/// The Radzen rule (AGENTS.md) is about the app's own data tables; a table inside rendered document
/// prose has no Radzen equivalent (a MarkupString cannot hold a component).
/// </remarks>
public static partial class GlobalMarkdown
{
    private readonly record struct ListLevel(int Indent, string Tag);

    public static string ToHtml(string markdown)
    {
        var html = new StringBuilder(markdown.Length * 2);
        var lists = new Stack<ListLevel>();
        var table = new List<string>();
        var inCode = false;

        foreach (var raw in markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.TrimEnd();
            var trimmed = line.TrimStart();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                Flush(html, lists, table);
                html.Append(inCode ? "</code></pre>" : "<pre class=\"global-code\"><code>");
                inCode = !inCode;
                continue;
            }

            if (inCode)
            {
                html.Append(Encode(line)).Append('\n');
                continue;
            }

            if (trimmed.StartsWith('|'))
            {
                CloseLists(html, lists, 0);
                table.Add(trimmed);
                continue;
            }

            FlushTable(html, table);

            if (line.Length == 0)
            {
                CloseLists(html, lists, 0);
                continue;
            }

            if (trimmed.StartsWith('#'))
            {
                CloseLists(html, lists, 0);
                var level = Math.Clamp(trimmed.Length - trimmed.TrimStart('#').Length, 1, 4);
                var heading = (level + 1).ToString(CultureInfo.InvariantCulture);
                html.Append("<h").Append(heading).Append('>')
                    .Append(Inline(trimmed.TrimStart('#').Trim()))
                    .Append("</h").Append(heading).Append('>');
                continue;
            }

            var indent = Indent(line);
            if (ListItem().Match(trimmed) is { Success: true } item)
            {
                var tag = item.Groups["num"].Success ? "ol" : "ul";
                CloseLists(html, lists, indent + 1);
                if (lists.TryPeek(out var top) && top.Indent == indent && top.Tag != tag)
                {
                    CloseLists(html, lists, indent);
                }

                if (lists.TryPeek(out top) && top.Indent == indent)
                {
                    html.Append("</li>");
                }
                else
                {
                    var start = item.Groups["num"].Success && item.Groups["num"].Value != "1"
                        ? $" start=\"{int.Parse(item.Groups["num"].Value, CultureInfo.InvariantCulture)}\""
                        : "";
                    html.Append('<').Append(tag).Append(start).Append('>');
                    lists.Push(new ListLevel(indent, tag));
                }

                html.Append("<li>").Append(Inline(item.Groups["text"].Value));
                continue;
            }

            // An indented line under a list item continues that item.
            if (lists.Count > 0 && indent > 0)
            {
                html.Append(' ').Append(Inline(trimmed));
                continue;
            }

            CloseLists(html, lists, 0);
            html.Append("<p>").Append(Inline(trimmed)).Append("</p>");
        }

        Flush(html, lists, table);
        if (inCode)
            html.Append("</code></pre>");

        return html.ToString();
    }

    /// <summary>Inline `code`, **bold** and http(s) links, applied to already-encoded text.</summary>
    public static string Inline(string text)
    {
        var encoded = Encode(text);
        // Extract links first into sentinel tokens so `code` or **bold** cannot inject HTML tags inside href="...".
        var links = new List<string>();
        encoded = Link().Replace(encoded, m =>
        {
            var label = FormatInlineStyle(m.Groups[1].Value);
            var idx = links.Count;
            links.Add($"<a href=\"{m.Groups[2].Value}\" rel=\"noopener noreferrer\">{label}</a>");
            return $"\u0002L{idx}\u0003";
        });
        encoded = FormatInlineStyle(encoded);
        for (var i = 0; i < links.Count; i++)
            encoded = encoded.Replace($"\u0002L{i}\u0003", links[i], StringComparison.Ordinal);
        return encoded;
    }

    private static string FormatInlineStyle(string encoded)
    {
        encoded = CodeSpan().Replace(encoded, "<code>$1</code>");
        encoded = Bold().Replace(encoded, "<strong>$1</strong>");
        return encoded;
    }

    private static int Indent(string line)
    {
        var width = 0;
        foreach (var c in line)
        {
            if (c == ' ')
                width++;
            else if (c == '\t')
                width += 4;
            else
                break;
        }

        return width;
    }

    private static void Flush(StringBuilder html, Stack<ListLevel> lists, List<string> table)
    {
        CloseLists(html, lists, 0);
        FlushTable(html, table);
    }

    /// <summary>Closes every open list indented at least <paramref name="minIndent"/>.</summary>
    private static void CloseLists(StringBuilder html, Stack<ListLevel> lists, int minIndent)
    {
        while (lists.TryPeek(out var top) && top.Indent >= minIndent)
        {
            html.Append("</li></").Append(top.Tag).Append('>');
            lists.Pop();
        }
    }

    private static void FlushTable(StringBuilder html, List<string> rows)
    {
        if (rows.Count == 0)
            return;

        var hasHeader = rows.Count > 1 && Separator().IsMatch(rows[1]);
        html.Append("<div class=\"app-table-scroll\"><table class=\"app-table\">");
        if (hasHeader)
        {
            html.Append("<thead><tr>");
            foreach (var cell in Cells(rows[0]))
                html.Append("<th scope=\"col\">").Append(Inline(cell)).Append("</th>");
            html.Append("</tr></thead>");
        }

        html.Append("<tbody>");
        foreach (var row in rows.Skip(hasHeader ? 2 : 0))
        {
            html.Append("<tr>");
            foreach (var cell in Cells(row))
                html.Append("<td>").Append(Inline(cell)).Append("</td>");
            html.Append("</tr>");
        }

        html.Append("</tbody></table></div>");
        rows.Clear();
    }

    /// <summary>The cells of one pipe row; <c>\|</c> is a literal pipe inside a cell.</summary>
    private static IEnumerable<string> Cells(string row)
    {
        const char escapedPipe = '\u0001';
        var body = row.Replace("\\|", escapedPipe.ToString(), StringComparison.Ordinal).Trim();
        if (body.StartsWith('|'))
            body = body[1..];
        if (body.EndsWith('|'))
            body = body[..^1];
        return body.Split('|').Select(c => c.Trim().Replace(escapedPipe, '|'));
    }

    private static string Encode(string value) => WebUtility.HtmlEncode(value);

    [GeneratedRegex(@"^(?:[-*+]|(?<num>\d{1,9})[.)])\s+(?<text>.*)$", RegexOptions.None, 1000)]
    private static partial Regex ListItem();

    [GeneratedRegex(@"^\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)*\|?$", RegexOptions.None, 1000)]
    private static partial Regex Separator();

    [GeneratedRegex("`([^`]+)`", RegexOptions.None, 1000)]
    private static partial Regex CodeSpan();

    [GeneratedRegex(@"\*\*([^*]+)\*\*", RegexOptions.None, 1000)]
    private static partial Regex Bold();

    [GeneratedRegex(@"\[([^\]]+)\]\((https?://[^)\s]+)\)", RegexOptions.None, 1000)]
    private static partial Regex Link();
}
