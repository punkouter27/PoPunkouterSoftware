using PoPunkouterSoftware.Client;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Unit;

/// <summary>Copy pack on UNITE Home copies one brain per skill of the model: a behaviour's Complete brain, else the newest.</summary>
public sealed class UniteModelPackTests
{
    private static UniteInventoryItemDto Brain(string name, string skill, int day, string model = "r1", string status = "Complete") => new()
    {
        Category = UniteInventoryCategories.Brain,
        Name = name,
        ModelId = model,
        Skill = skill,
        InStore = true,
        Status = status,
        UpdatedAt = new DateTimeOffset(2026, 12, day, 0, 0, 0, TimeSpan.Zero),
    };

    [Fact]
    public void Pack_TakesEachBehavioursCompleteBrain_ThenTheNewestBrainOfEveryOtherSkill_NeverLegacyOrAnotherModels()
    {
        UniteInventoryItemDto[] items =
        [
            Brain("walk_v1", "walk", 1),
            Brain("walk_v2", "walk", 3),
            Brain("stand_old", "stand", 9),
            Brain("stand_v5", "stand", 4), // older, but the behaviour marked it Complete: it wins its skill
            Brain("wave_v1", "wave", 2, status: "Legacy (not deployed)"),
            Brain("worm_crawl", "crawl", 5, model: "worm"),
            new() { Category = UniteInventoryCategories.Behaviour, Name = "Stand", ModelId = "r1", PublishedBrain = "stand_v5" },
            new() { Category = UniteInventoryCategories.Behaviour, Name = "Kick", ModelId = "r1" }, // no Complete brain yet
        ];

        UniteModelPack.Brains(items, "r1").Should().Equal("stand_v5", "walk_v2");
        UniteModelPack.Brains(items, "worm").Should().Equal("worm_crawl");
        UniteModelPack.Brains(items, "nobody").Should().BeEmpty();
    }

    [Fact]
    public void Pack_BreaksSameDayTiesByHighestVersionNumber()
    {
        UniteInventoryItemDto[] items =
        [
            Brain("go2_getup_v2", "getup", 28, model: "go2"),
            Brain("go2_getup_v3", "getup", 28, model: "go2"),
            Brain("r1_walk_v2", "walk", 4, model: "r1"),
            Brain("r1_walk_v12_portable", "walk", 4, model: "r1"),
        ];

        UniteModelPack.Brains(items, "go2").Should().Equal("go2_getup_v3");
        UniteModelPack.Brains(items, "r1").Should().Equal("r1_walk_v12_portable");
    }

    [Fact]
    public void AvailableBrains_ListsAllNonLegacyVersionsForModelSoModalCanPickAnyVersion()
    {
        UniteInventoryItemDto[] items =
        [
            Brain("go2_getup_v2", "getup", 28, model: "go2"),
            Brain("go2_getup_v3", "getup", 28, model: "go2"),
            Brain("go2_walk_v1", "walk", 22, model: "go2"),
            Brain("go2_walk_v2", "walk", 28, model: "go2"),
            Brain("go2_legacy_v0", "walk", 1, model: "go2", status: "Legacy (not deployed)"),
            Brain("r1_run_v2", "run", 28, model: "r1"),
        ];

        UniteModelPack.AvailableBrains(items, "go2").Should().Equal("go2_getup_v2", "go2_getup_v3", "go2_walk_v1", "go2_walk_v2");
    }
}
