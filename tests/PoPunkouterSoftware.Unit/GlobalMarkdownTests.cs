using PoPunkouterSoftware.Client;

namespace PoPunkouterSoftware.Unit;

/// <summary>
/// <see cref="GlobalMarkdown"/>: the renderer behind /global/unite, /global/standards and the lessons'
/// one-line texts. Encoding comes first, so a document can never add an element or attribute.
/// </summary>
public sealed class GlobalMarkdownTests
{
    private static void Inline_IsEscapedFirst_AndLinksOnlyHttp(string text, string expected) =>
        GlobalMarkdown.Inline(text).Should().Be(expected);

    private static void Headings_Paragraphs_AndCode_Render()
    {
        var html = GlobalMarkdown.ToHtml("# Title\n\nSome **text**.\n\n```\n<b>raw</b>\n```");

        html.Should().Be("<h2>Title</h2><p>Some <strong>text</strong>.</p><pre class=\"global-code\"><code>&lt;b&gt;raw&lt;/b&gt;\n</code></pre>");
    }

    private static void BulletList_Renders()
    {
        GlobalMarkdown.ToHtml("- one\n* two").Should().Be("<ul><li>one</li><li>two</li></ul>");
    }

    private static void NumberedList_Renders_AndKeepsItsStart()
    {
        GlobalMarkdown.ToHtml("1. one\n2. two").Should().Be("<ol><li>one</li><li>two</li></ol>");
        GlobalMarkdown.ToHtml("3. three\n4. four").Should().Be("<ol start=\"3\"><li>three</li><li>four</li></ol>");
    }

    private static void IndentedItems_NestInsideTheirParent()
    {
        var html = GlobalMarkdown.ToHtml("1. first\n   - a\n   - b\n2. second\n  1. deep\n- after");

        html.Should().Be(
            "<ol><li>first<ul><li>a</li><li>b</li></ul></li><li>second<ol><li>deep</li></ol></li></ol>" +
            "<ul><li>after</li></ul>");
    }

    private static void IndentedText_ContinuesTheListItem()
    {
        GlobalMarkdown.ToHtml("- item\n  more words\n\nNext").Should().Be("<ul><li>item more words</li></ul><p>Next</p>");
    }

    private static void PipeTable_WithHeader_Renders()
    {
        var html = GlobalMarkdown.ToHtml("| File | Purpose |\n|---|:---:|\n| `a.json` | x \\| y |\n| b | **c** |\n\nAfter");

        html.Should().Be(
            "<div class=\"app-table-scroll\"><table class=\"app-table\">" +
            "<thead><tr><th scope=\"col\">File</th><th scope=\"col\">Purpose</th></tr></thead>" +
            "<tbody><tr><td><code>a.json</code></td><td>x | y</td></tr><tr><td>b</td><td><strong>c</strong></td></tr></tbody>" +
            "</table></div><p>After</p>");
    }

    private static void PipeTable_WithoutSeparator_HasNoHeader_AndEscapesCells()
    {
        var html = GlobalMarkdown.ToHtml("| <i>a</i> | b |");

        html.Should().Be("<div class=\"app-table-scroll\"><table class=\"app-table\"><tbody><tr><td>&lt;i&gt;a&lt;/i&gt;</td><td>b</td></tr></tbody></table></div>");
    }

    private static void ListThenTable_ClosesTheList()
    {
        GlobalMarkdown.ToHtml("- a\n| x |").Should().StartWith("<ul><li>a</li></ul><div class=\"app-table-scroll\">");
    }

    [Fact]
    public void GlobalMarkdownTests_Group01()
    {
        Step.Run("Inline_IsEscapedFirst_AndLinksOnlyHttp", () => Inline_IsEscapedFirst_AndLinksOnlyHttp("Run `uv sync` first", "Run <code>uv sync</code> first"));
        Step.Run("Inline_IsEscapedFirst_AndLinksOnlyHttp", () => Inline_IsEscapedFirst_AndLinksOnlyHttp("**Never** push", "<strong>Never</strong> push"));
        Step.Run("Inline_IsEscapedFirst_AndLinksOnlyHttp", () => Inline_IsEscapedFirst_AndLinksOnlyHttp("See [the docs](https://example.invalid/x)", "See <a href=\"https://example.invalid/x\" rel=\"noopener noreferrer\">the docs</a>"));
        Step.Run("Inline_IsEscapedFirst_AndLinksOnlyHttp", () => Inline_IsEscapedFirst_AndLinksOnlyHttp("See [a file](docs/x.md)", "See [a file](docs/x.md)"));
        Step.Run("Inline_IsEscapedFirst_AndLinksOnlyHttp", () => Inline_IsEscapedFirst_AndLinksOnlyHttp("<script>alert(1)</script> `<b>`", "&lt;script&gt;alert(1)&lt;/script&gt; <code>&lt;b&gt;</code>"));
        Step.Run("Inline_IsEscapedFirst_AndLinksOnlyHttp", () => Inline_IsEscapedFirst_AndLinksOnlyHttp("[x](javascript:alert(1))", "[x](javascript:alert(1))"));
        Step.Run("Inline_IsEscapedFirst_AndLinksOnlyHttp", () => Inline_IsEscapedFirst_AndLinksOnlyHttp("[**bold** link](https://example.invalid/**a**/`b`)", "<a href=\"https://example.invalid/**a**/`b`\" rel=\"noopener noreferrer\"><strong>bold</strong> link</a>"));
        Step.Run("Headings_Paragraphs_AndCode_Render", () => Headings_Paragraphs_AndCode_Render());
        Step.Run("BulletList_Renders", () => BulletList_Renders());
    }

    [Fact]
    public void GlobalMarkdownTests_Group02()
    {
        Step.Run("NumberedList_Renders_AndKeepsItsStart", () => NumberedList_Renders_AndKeepsItsStart());
        Step.Run("IndentedItems_NestInsideTheirParent", () => IndentedItems_NestInsideTheirParent());
        Step.Run("IndentedText_ContinuesTheListItem", () => IndentedText_ContinuesTheListItem());
    }

    [Fact]
    public void GlobalMarkdownTests_Group03()
    {
        Step.Run("PipeTable_WithHeader_Renders", () => PipeTable_WithHeader_Renders());
        Step.Run("PipeTable_WithoutSeparator_HasNoHeader_AndEscapesCells", () => PipeTable_WithoutSeparator_HasNoHeader_AndEscapesCells());
        Step.Run("ListThenTable_ClosesTheList", () => ListThenTable_ClosesTheList());
    }

}
