using System.Text.Json;
using System.Text.RegularExpressions;

namespace PoPunkouterSoftware.Unit;

/// <summary>Repo rules that a source scan can prove, checked on every build in the Unit tier.</summary>
public partial class SourceConventionsTests
{
    private static readonly string Root = FindRoot();

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PoPunkouterSoftware.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    private static IEnumerable<string> RazorFiles() =>
        Directory.EnumerateFiles(Path.Combine(Root, "src"), "*.razor", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    [Fact]
    public void EveryPageIsInTheRouteTable_AndRadzenAriaUsesTheParameter()
    {
        Step.Run(nameof(EveryPageIsInTheRouteTable), EveryPageIsInTheRouteTable);
        Step.Run(nameof(RadzenControlsThatDropAriaLabel_UseAriaLabelParameter), RadzenControlsThatDropAriaLabel_UseAriaLabelParameter);
        Step.Run(nameof(RadzenControlsWithoutAnAriaLabelParameter_UseTheAttribute), RadzenControlsWithoutAnAriaLabelParameter_UseTheAttribute);
        Step.Run(nameof(RazorPagesUseRadzenControlsOnly), RazorPagesUseRadzenControlsOnly);
    }

    // tests/routes.json drives the axe gates, the screenshot script and the UI audit: a page left out is never checked.
    private static void EveryPageIsInTheRouteTable()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "tests", "routes.json")));
        var listed = doc.RootElement.GetProperty("routes").EnumerateArray()
            .Select(r => r.GetProperty("path").GetString()!.Split('?')[0]).ToHashSet(StringComparer.Ordinal);
        var pages = RazorFiles().SelectMany(f => PageDirective().Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value));
        pages.Where(p => !listed.Contains(p)).Should().BeEmpty("every @page needs a line in tests/routes.json");
    }

    // Radzen 12 drops a lowercase aria-label on these components without a warning (audit 2026-12-01: the training
    // progress bars and the sensor-noise checkbox had no accessible name). They take the AriaLabel parameter.
    private static void RadzenControlsThatDropAriaLabel_UseAriaLabelParameter()
    {
        var offenders = RazorFiles()
            .SelectMany(f => DroppedAria().Matches(File.ReadAllText(f)).Select(m => $"{Path.GetFileName(f)}: {m.Value[..Math.Min(80, m.Value.Length)]}"));
        offenders.Should().BeEmpty("RadzenCheckBox/RadzenProgressBar need AriaLabel=, not aria-label=");
    }

    // The reverse trap: RadzenButton, RadzenDropDown and RadzenTextBox have no AriaLabel parameter in Radzen 12, so
    // AriaLabel= is passed through as a meaningless "arialabel" attribute and the control loses its accessible name
    // (2026-12-04: the ship board's checklist buttons and the brain store's buttons). They take aria-label=.
    private static void RadzenControlsWithoutAnAriaLabelParameter_UseTheAttribute()
    {
        var offenders = RazorFiles()
            .SelectMany(f => IgnoredAriaParameter().Matches(File.ReadAllText(f)).Select(m => $"{Path.GetFileName(f)}: {m.Value[..Math.Min(80, m.Value.Length)]}"));
        offenders.Should().BeEmpty("RadzenButton/RadzenDropDown/RadzenTextBox need aria-label=, not AriaLabel=");
    }

    // Profile 1 standard: interactive controls in Razor use Radzen components only (no raw <button>/<input>/<select>/<textarea>).
    private static void RazorPagesUseRadzenControlsOnly()
    {
        var offenders = RazorFiles()
            .SelectMany(f => RawHtmlControl().Matches(File.ReadAllText(f)).Select(m => $"{Path.GetFileName(f)}: {m.Value}"));
        offenders.Should().BeEmpty("interactive controls in Razor must use Radzen components, not raw HTML form elements");
    }

    [GeneratedRegex(@"<(button|input|select|textarea)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RawHtmlControl();

    [GeneratedRegex(@"<Radzen(Button|DropDown|TextBox)\b(?:[^>]|=>)*?\sAriaLabel=", RegexOptions.Singleline)]
    private static partial Regex IgnoredAriaParameter();

    [GeneratedRegex(@"^@page\s+""([^""]+)""", RegexOptions.Multiline)]
    private static partial Regex PageDirective();

    [GeneratedRegex(@"<Radzen(CheckBox|ProgressBar)\b[^>]*\saria-label=", RegexOptions.Singleline)]
    private static partial Regex DroppedAria();
}
