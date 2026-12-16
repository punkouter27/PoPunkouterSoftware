using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Unit;

/// <summary>The app scan's pure half (owner 2026-12-15): which repo files are read, the AI reply check, and the merged ranking. Two grouped facts.</summary>
public sealed class AppScanTests
{
    [Fact]
    public void PickDocsAndDigest_PreferGameDocs_AndDropNoise()
    {
        string[] tree =
        [
            "AGENTS.md", "docs/AGENTS_REFERENCE.md", "docs/ROADMAP.md", "README.md", "docs/PRD.md", "docs/deep/notes.md",
            "PoBoxUnreal.uproject", "Source/PoBox/BoxerCharacter.h", "Source/PoBox/BoxerCharacter.cpp",
            "Content/Maps/Ring.umap", "Content/Boxing/AM_Uppercut.uasset", "Content/StarterContent/SM_Chair.uasset",
            "Content/__ExternalActors__/Ring/0/AB/4F3C9A1B2C3D4E5F6A7B8C9D.uasset",
        ];

        var docs = AppScan.PickDocs(tree);
        docs.Should().StartWith(["README.md", "docs/PRD.md", "docs/ROADMAP.md"]);
        docs.Should().NotContain(d => d.Contains("AGENTS"), "agent rules say little about the game");
        docs.Should().NotContain("docs/deep/notes.md");
        docs[^1].Should().Be("PoBoxUnreal.uproject");

        var digest = AppScan.BuildDigest("PoBoxUnreal", tree, [("README.md", new string('x', AppScan.MaxDocChars + 50))]);
        digest.Should().Contain("[...cut]").And.Contain("BoxerCharacter").And.Contain("Ring").And.Contain("AM_Uppercut");
        digest.Should().NotContain("SM_Chair").And.NotContain("4F3C9A1B2C3D4E5F6A7B8C9D");
    }

    [Fact]
    public void ApplyReplyAndMerge_CleanTheAiAnswer_AndRankSharedSkillsFirst()
    {
        var box = new AppScanAppDto { Repo = "PoBoxUnreal" };
        AppScan.ApplyReply(box, """
            Here it is:
            ```json
            {"summary": "A boxing game.", "characters": ["the boxer"],
             "moves": [{"skill": "Hold Centre", "title": "Stay up when punched", "importance": 14, "evidence": "PRD: push shock"},
                       {"skill": "throw_punch", "title": "Punch", "importance": 9},
                       {"skill": "", "title": "dropped"}],
             "creatures": [{"title": "Cheering worm", "why": "ringside"}]}
            ```
            """).Should().BeNull();
        box.Moves.Select(m => m.Skill).Should().Equal("hold_centre", "throw_punch");
        box.Moves[0].Importance.Should().Be(10, "importance is kept to 1..10");
        box.Moves[0].Known.Should().BeTrue("hold_centre is in the catalog");
        box.Moves[1].Known.Should().BeFalse();
        box.Creatures.Should().ContainSingle();

        var hill = new AppScanAppDto { Repo = "PoHillKingUnreal" };
        AppScan.ApplyReply(hill, """{"summary": "King of the hill.", "moves": [{"skill": "hold_centre", "title": "Resist pushes", "importance": 6}]}""").Should().BeNull();
        AppScan.ApplyReply(new AppScanAppDto(), "no json here").Should().NotBeNull();
        var broken = new AppScanAppDto { Repo = "PoRaceUnreal", Error = "GitHub answered 500", Moves = [new() { Skill = "walk", Title = "Run", Importance = 10 }] };

        var needs = AppScan.Merge([box, hill, broken]);
        needs.Select(n => n.Skill).Should().Equal(["hold_centre", "throw_punch"], "two apps beat one; a failed app counts for nothing");
        needs[0].Apps.Should().Equal("PoBoxUnreal", "PoHillKingUnreal");
        needs[0].Score.Should().Be(16);
        needs[0].Why.Should().Be("PoBoxUnreal: PRD: push shock");
    }
}
