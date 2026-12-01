using PoPunkouterSoftware.Client;

namespace PoPunkouterSoftware.Unit;

/// <summary>
/// <see cref="UniteRules"/>: /global/contract lists RULES.md section 4 as groups of numbered rules. Runs on the real
/// docs/unite/RULES.md so a renamed heading or a reformatted rule cannot quietly empty the page.
/// </summary>
public sealed class UniteRulesTests
{
    private static string RulesMarkdown()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PoPunkouterSoftware.slnx")))
            dir = dir.Parent;
        var root = dir?.FullName ?? throw new InvalidOperationException("Repo root not found");
        return File.ReadAllText(Path.Combine(root, "docs", "unite", "RULES.md"));
    }

    [Fact]
    public void RealRules_AreEveryRuleOnce_InOrder_GroupedBySubsection()
    {
        var groups = UniteRules.Parse(RulesMarkdown());
        var numbers = groups.SelectMany(g => g.Rules).Select(r => r.Number).ToList();

        numbers.Should().NotBeEmpty();
        numbers.Should().Equal(Enumerable.Range(1, numbers.Count), "every rule R1..Rn appears once, in order");
        numbers.Should().Contain(46, "R46 (contract versions) is on the page");
        groups.Select(g => g.Title).Should().Contain(["Creature", "Brain", "Runtime", "Contract versions"]);
        groups.Select(g => g.Title).Should().Contain("Unreal humanoid (render side)", "the '— details in' tail is cut");
        groups.SelectMany(g => g.Rules).Should().OnlyContain(r => !string.IsNullOrWhiteSpace(r.Markdown));
    }

    [Fact]
    public void RealCoreRules_AreC1ToC8_AndEveryCheckIsARealRule()
    {
        var md = RulesMarkdown();
        var core = UniteRules.ParseCore(md);
        var numbers = UniteRules.Parse(md).SelectMany(g => g.Rules).Select(r => r.Number).ToHashSet();

        core.Select(c => c.Id).Should().Equal("C1", "C2", "C3", "C4", "C5", "C6", "C7", "C8");
        core.Should().OnlyContain(c => c.Checks.Count > 0 && !c.Markdown.Contains("Checked by"));
        core.SelectMany(c => c.Checks).Should().OnlyContain(n => numbers.Contains(n), "a core rule may only cite rules that exist");
        core[1].Checks.Should().Equal([6, 7, 8, 9, 10, 11, 12, 13], "R6–R13 expands to every rule in the range");
    }

    [Fact]
    public void Parse_KeepsSubBulletsWithTheirRule_AndIgnoresOtherSections()
    {
        const string md = """
            ## 3. Before
            - **R99.** Not a rule section.
            ## 4. The rules — R1 to R2
            ### First group — details in [x](y)
            - **R1.** One.
              - nested a
              - nested b
            - **R2.** Two,
              wrapped.
            ---
            ## 5. After
            - **R3.** Never parsed.
            """;

        var groups = UniteRules.Parse(md);

        groups.Should().ContainSingle().Which.Title.Should().Be("First group");
        var rules = groups[0].Rules;
        rules.Select(r => r.Id).Should().Equal("R1", "R2");
        rules[0].Markdown.Should().Contain("One.").And.Contain("- nested a").And.Contain("- nested b");
        rules[1].Markdown.Should().Be("Two, wrapped.", "a hard-wrapped line rejoins its sentence");
        UniteRules.Parse(null).Should().BeEmpty();
    }
}
