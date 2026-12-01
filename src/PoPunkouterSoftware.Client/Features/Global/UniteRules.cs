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

    public sealed record Group(string Title, IReadOnlyList<Rule> Rules)
    {
        /// <summary>The Unreal render rules and the legacy rules: an appendix, not core reading (RULES.md §3a).</summary>
        public bool IsAppendix => Title.StartsWith("Unreal", StringComparison.Ordinal) || Title.StartsWith("Legacy", StringComparison.Ordinal);
    }

    /// <summary>One of the core rules (RULES.md §3a, C1–C8) with the R-numbers of the checks that enforce it.</summary>
    public sealed record CoreRule(string Id, int Number, string Markdown, IReadOnlyList<int> Checks);

    /// <summary>RULES.md §3a ("## 3a. Core rules"): each <c>- **Cn.**</c> bullet, wrapped lines joined, and the
    /// "Checked by R1–R5, R21" list expanded to rule numbers.</summary>
    public static IReadOnlyList<CoreRule> ParseCore(string? markdown)
    {
        var rules = new List<CoreRule>();
        if (string.IsNullOrWhiteSpace(markdown))
            return rules;
        var inSection = false;
        (int Number, StringBuilder Text)? current = null;

        void End()
        {
            if (current is not { } c)
                return;
            var text = c.Text.ToString().Trim();
            var checks = new List<int>();
            if (CheckedBy().Match(text) is { Success: true } m)
            {
                foreach (Match r in RuleRef().Matches(m.Groups[1].Value))
                {
                    var lo = int.Parse(r.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                    var hi = r.Groups[2].Success ? int.Parse(r.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) : lo;
                    for (var n = lo; n <= hi; n++)
                        checks.Add(n);
                }
                text = text[..m.Index].TrimEnd();
            }
            rules.Add(new CoreRule($"C{c.Number}", c.Number, text, checks));
            current = null;
        }

        foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.StartsWith("## ", StringComparison.Ordinal))
            {
                if (inSection)
                    break;
                inSection = CoreSection().IsMatch(raw);
                continue;
            }
            if (!inSection)
                continue;
            var m = CoreStart().Match(raw);
            if (m.Success)
            {
                End();
                current = (int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), new StringBuilder(raw[m.Length..].TrimStart()));
            }
            else if (current is { } c && raw.Trim().Length > 0 && !raw.StartsWith("---", StringComparison.Ordinal))
            {
                c.Text.Append(' ').Append(raw.Trim());
            }
            else if (raw.Trim().Length == 0 || raw.StartsWith("---", StringComparison.Ordinal))
            {
                End();
            }
        }
        End();
        return rules;
    }

    [GeneratedRegex(@"^## 3a\.")]
    private static partial Regex CoreSection();

    [GeneratedRegex(@"^- \*\*C(\d+)\.\*\*\s*")]
    private static partial Regex CoreStart();

    [GeneratedRegex(@"\*Checked by ([^*]+)\.\*\s*$")]
    private static partial Regex CheckedBy();

    [GeneratedRegex(@"R(\d+)(?:[–-]R(\d+))?")]
    private static partial Regex RuleRef();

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
