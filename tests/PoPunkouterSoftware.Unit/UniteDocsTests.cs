using System.Text.RegularExpressions;

namespace PoPunkouterSoftware.Unit;

/// <summary>
/// The UNITE docs describe what exists. Runs on the real docs/unite tree: a doc that links a file that is gone, names
/// a tool that was removed, or states a contract version other than the one in tools/pocontract_lib.py fails here.
/// CHANGELOG.md is history (its entries name what existed on their date), so only its newest heading is checked.
/// </summary>
public sealed partial class UniteDocsTests
{
    private static readonly string Unite = RepoPaths.At("docs", "unite");

    private static IEnumerable<string> Docs() =>
        Directory.EnumerateFiles(Unite, "*.md", SearchOption.AllDirectories)
            // not the docs: .venv, and .local (the brain store cache holds copies of older model folders)
            .Where(p => !Path.GetRelativePath(Unite, p).Split(Path.DirectorySeparatorChar).Any(part => part.StartsWith('.')))
            .Where(p => Path.GetFileName(p) != "CHANGELOG.md");

    [Fact]
    public void Docs_LinkOnlyFilesThatExist_AndNameOnlyToolsThatExist()
    {
        var problems = new List<string>();
        foreach (var doc in Docs())
        {
            var text = File.ReadAllText(doc);
            var name = Path.GetRelativePath(Unite, doc);
            var folder = Path.GetDirectoryName(doc)!;

            foreach (Match m in MarkdownLink().Matches(text))
            {
                var target = m.Groups[1].Value.Split('#')[0];
                if (target.Length == 0 || target.Contains("://") || target.StartsWith("mailto:", StringComparison.Ordinal) || target.Contains('<'))
                    continue;
                var full = Path.GetFullPath(Path.Combine(folder, Uri.UnescapeDataString(target)));
                if (!File.Exists(full) && !Directory.Exists(full))
                    problems.Add($"{name}: link to missing {target}");
            }

            // tools/<name>.py written on its own (not another repo's tools folder, e.g. RobotControl/tools/x.py)
            foreach (Match m in ToolName().Matches(text))
            {
                if (!File.Exists(Path.Combine(Unite, "tools", m.Groups[1].Value)))
                    problems.Add($"{name}: names tools/{m.Groups[1].Value}, which does not exist");
            }
        }

        problems.Distinct().Should().BeEmpty("every UNITE doc points only at files and tools that exist");
    }

    [Fact]
    public void Docs_StateTheContractVersionTheToolsWrite()
    {
        var lib = File.ReadAllText(Path.Combine(Unite, "tools", "pocontract_lib.py"));
        var major = Regex.Match(lib, @"^CONTRACT_MAJOR = (\d+)", RegexOptions.Multiline).Groups[1].Value;
        var minor = Regex.Match(lib, @"^CONTRACT_MINOR = (\d+)", RegexOptions.Multiline).Groups[1].Value;
        major.Should().NotBeEmpty();
        minor.Should().NotBeEmpty();
        var current = $"v{major}.{minor}";

        var readme = File.ReadAllText(Path.Combine(Unite, "README.md"));
        Regex.Match(readme, @"Current contract: UNITE (v\d+\.\d+)").Groups[1].Value
            .Should().Be(current, "README.md states the current contract");
        readme.Should().Contain($"`contract_version: {major}`");

        var rules = File.ReadAllText(Path.Combine(Unite, "RULES.md"));
        Regex.Match(rules, @"the current contract is UNITE (v\d+\.\d+)").Groups[1].Value
            .Should().Be(current, "RULES.md R46 states the current contract");

        var changelog = File.ReadAllText(Path.Combine(Unite, "CHANGELOG.md"));
        Regex.Match(changelog, @"^## (v\d+\.\d+)", RegexOptions.Multiline).Groups[1].Value
            .Should().Be(current, "the newest CHANGELOG.md entry is the current contract");

        var contract = File.ReadAllText(Path.Combine(Unite, "creatures", "unitree_r1_a5", "contract.json"));
        contract.Should().Contain($"\"contract_version\": {major},", "the R1 contract is on the current major");

        var schema = File.ReadAllText(Path.Combine(Unite, "pocontract.schema.json"));
        Regex.IsMatch(schema, $@"""contract_version"":\s*\{{\s*""const"":\s*{major}\b")
            .Should().BeTrue("the schema pins the current major");
    }

    [GeneratedRegex(@"\]\(([^)\s]+)\)")]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"(?<![\w/.\-])(?:docs/unite/)?tools/([a-z_0-9]+\.py)")]
    private static partial Regex ToolName();
}
