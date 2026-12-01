using System.Text;
using System.Text.RegularExpressions;

namespace PoPunkouterSoftware.Client;

/// <summary>
/// Splits RULES.md §4 ("The rules — R1 to Rn") into its subsections and numbered rules, for /global/contract.
/// A rule starts at a top-level bullet <c>- **Rnn.**</c> and runs until the next rule, heading or section; its
/// indented sub-bullets stay with it. Everything outside §4 (mission, definitions, what to change) is left out.
/// </summary>
public static partial class UniteRules
{
    public sealed record Rule(string Id, int Number, string Markdown);

    public sealed record Group(string Title, IReadOnlyList<Rule> Rules);

    public static IReadOnlyList<Group> Parse(string? markdown)
    {
        var groups = new List<Group>();
        if (string.IsNullOrWhiteSpace(markdown))
            return groups;

        var inSection = false;
        string? title = null;
        var rules = new List<Rule>();
        Rule? current = null;
        var lines = new List<string>();

        void EndRule()
        {
            if (current is not null)
                rules.Add(current with { Markdown = string.Join('\n', lines).TrimEnd() });
            current = null;
            lines.Clear();
        }

        // RULES.md hard-wraps at ~120 columns; a wrapped line continues the sentence above it, so it is joined back
        // (the renderer would otherwise break the line mid-sentence). Bullets, blank lines and code stay separate.
        void Append(string line)
        {
            var t = line.TrimStart();
            var startsBlock = t.Length == 0 || t.StartsWith("- ", StringComparison.Ordinal) || t.StartsWith("* ", StringComparison.Ordinal)
                || t.StartsWith('|') || t.StartsWith("```", StringComparison.Ordinal) || OrderedItem().IsMatch(t);
            if (!startsBlock && lines.Count > 0 && lines[^1].Trim().Length > 0)
                lines[^1] = lines[^1].TrimEnd() + " " + t;
            else
                lines.Add(line);
        }

        void EndGroup()
        {
            EndRule();
            if (rules.Count > 0)
                groups.Add(new Group(title ?? "Rules", rules.ToList()));
            rules.Clear();
        }

        foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.StartsWith("## ", StringComparison.Ordinal))
            {
                if (inSection)
                {
                    EndGroup();
                    break;
                }
                inSection = RulesSection().IsMatch(raw);
                continue;
            }
            if (!inSection)
                continue;
            if (raw.StartsWith("### ", StringComparison.Ordinal))
            {
                EndGroup();
                title = HeadingTitle(raw[4..]);
                continue;
            }
            if (raw.StartsWith("---", StringComparison.Ordinal))
            {
                EndRule();
                continue;
            }
            var m = RuleStart().Match(raw);
            if (m.Success)
            {
                EndRule();
                var n = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                current = new Rule($"R{n}", n, "");
                lines.Add(raw[m.Length..].TrimStart());
                continue;
            }
            if (current is not null)
            {
                // Continuation lines are indented two spaces under the rule's bullet; drop that indent so nested
                // bullets render as a list of their own.
                Append(raw.StartsWith("  ", StringComparison.Ordinal) ? raw[2..] : raw);
            }
        }
        if (inSection)
            EndGroup();
        return groups;
    }

    /// <summary>"Unreal humanoid (render side) — details in [x](y)" → "Unreal humanoid (render side)".</summary>
    private static string HeadingTitle(string heading)
    {
        var t = heading.Trim();
        var cut = t.IndexOf(" — ", StringComparison.Ordinal);
        if (cut > 0)
            t = t[..cut];
        cut = t.IndexOf(" (details", StringComparison.Ordinal);
        return cut > 0 ? t[..cut].Trim() : t;
    }

    [GeneratedRegex(@"^\d+\.\s")]
    private static partial Regex OrderedItem();

    [GeneratedRegex(@"^## 4\.")]
    private static partial Regex RulesSection();

    [GeneratedRegex(@"^- \*\*R(\d+)\.\*\*\s*")]
    private static partial Regex RuleStart();
}
