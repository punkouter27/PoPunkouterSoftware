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
}
