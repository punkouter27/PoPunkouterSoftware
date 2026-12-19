using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>
/// What "Copy pack" on UNITE Home copies for one model (owner, 2026-12-11: "copy the model and ALL the behaviours"): one
/// brain per skill. A behaviour's Complete brain wins its skill; every other skill of the model gets its newest brain in
/// the shared store. Legacy brains are never included (every loader refuses them).
/// </summary>
public static class UniteModelPack
{
    public static List<string> Brains(IEnumerable<UniteInventoryItemDto> items, string modelId)
    {
        var mine = items.Where(i => string.Equals(i.ModelId, modelId, StringComparison.Ordinal)).ToList();
        var store = mine.Where(i => i.Category == UniteInventoryCategories.Brain && i.InStore
                && !i.Status.StartsWith("Legacy", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var picked = mine.Where(i => i.Category == UniteInventoryCategories.Behaviour && i.PublishedBrain.Length > 0)
            .Select(i => i.PublishedBrain)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var covered = store.Where(b => picked.Contains(b.Name, StringComparer.Ordinal))
            .Select(SkillOf)
            .ToHashSet(StringComparer.Ordinal);

        picked.AddRange(store.GroupBy(SkillOf, StringComparer.Ordinal)
            .Where(g => !covered.Contains(g.Key))
            .Select(g => g.OrderByDescending(b => b.UpdatedAt ?? DateTimeOffset.MinValue).ThenBy(b => b.Name, StringComparer.Ordinal).First().Name));
        return [.. picked.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    /// <summary>Passing behaviours for a model (5/5 virtual or 10/10 physical) not yet published to the shared brain store.</summary>
    public static List<UniteInventoryItemDto> UnpublishedReadyBehaviours(IEnumerable<UniteInventoryItemDto> items, string modelId) =>
        [.. items
            .Where(i => string.Equals(i.ModelId, modelId, StringComparison.Ordinal)
                && UniteHomeTree.IsReadyToComplete(i)
                && string.IsNullOrWhiteSpace(i.PublishedBrain))
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)];

    /// <summary>A brain without a skill is its own group, so it is never dropped in favour of another.</summary>
    private static string SkillOf(UniteInventoryItemDto brain) =>
        string.IsNullOrWhiteSpace(brain.Skill) ? $"brain:{brain.Name}" : brain.Skill;
}
