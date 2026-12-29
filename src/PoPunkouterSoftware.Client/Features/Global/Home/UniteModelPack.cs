using System.Text.RegularExpressions;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>
/// What "Copy pack" on UNITE Home copies for one model (owner, 2026-12-11: "copy the model and ALL the behaviours"):
/// <see cref="Brains"/> selects the default one brain per skill (a behaviour's Complete brain wins its skill; every other
/// skill gets its newest brain in the shared store, breaking same-day ties by highest version number).
/// <see cref="AvailableBrains"/> lists every non-legacy published brain for the model so users can pick alternate or newer
/// versions of the same skill in the Export modal. Legacy brains are never included (every loader refuses them).
/// </summary>
public static partial class UniteModelPack
{
    /// <summary>All non-legacy published brains for a model that can be picked in the Export modal (not deduplicated by skill).</summary>
    public static List<string> AvailableBrains(IEnumerable<UniteInventoryItemDto> items, string modelId)
    {
        var mine = items.Where(i => string.Equals(i.ModelId, modelId, StringComparison.Ordinal)).ToList();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var b in mine.Where(IsExportableStoreBrain))
            names.Add(b.Name);
        foreach (var beh in mine.Where(i => i.Category == UniteInventoryCategories.Behaviour
                && i.PublishedBrain.Length > 0
                && !string.Equals(i.Status, "Retired", StringComparison.OrdinalIgnoreCase)))
            names.Add(beh.PublishedBrain);
        return [.. names.Order(StringComparer.Ordinal)];
    }

    public static List<string> Brains(IEnumerable<UniteInventoryItemDto> items, string modelId)
    {
        var mine = items.Where(i => string.Equals(i.ModelId, modelId, StringComparison.Ordinal)).ToList();
        var store = mine.Where(IsExportableStoreBrain).ToList();

        var picked = mine.Where(i => i.Category == UniteInventoryCategories.Behaviour
                && i.PublishedBrain.Length > 0
                && !string.Equals(i.Status, "Retired", StringComparison.OrdinalIgnoreCase))
            .Select(i => i.PublishedBrain)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var covered = store.Where(b => picked.Contains(b.Name, StringComparer.Ordinal))
            .Select(SkillOf)
            .ToHashSet(StringComparer.Ordinal);

        picked.AddRange(store.GroupBy(SkillOf, StringComparer.Ordinal)
            .Where(g => !covered.Contains(g.Key))
            .Select(g => g
                .OrderByDescending(b => b.UpdatedAt ?? DateTimeOffset.MinValue)
                .ThenByDescending(b => VersionNumber(b.Name))
                .ThenByDescending(b => b.Name, StringComparer.Ordinal)
                .First().Name));
        return [.. picked.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    /// <summary>Passing behaviours for a model (5/5 virtual or 10/10 physical) not yet published to the shared brain store.</summary>
    public static List<UniteInventoryItemDto> UnpublishedReadyBehaviours(IEnumerable<UniteInventoryItemDto> items, string modelId) =>
        [.. items
            .Where(i => string.Equals(i.ModelId, modelId, StringComparison.Ordinal)
                && UniteHomeTree.IsReadyToComplete(i)
                && string.IsNullOrWhiteSpace(i.PublishedBrain))
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)];

    private static bool IsExportableStoreBrain(UniteInventoryItemDto item) =>
        item.Category == UniteInventoryCategories.Brain
        && item.InStore
        && !item.Status.StartsWith("Legacy", StringComparison.OrdinalIgnoreCase);

    /// <summary>A brain without a skill is its own group, so it is never dropped in favour of another.</summary>
    private static string SkillOf(UniteInventoryItemDto brain) =>
        string.IsNullOrWhiteSpace(brain.Skill) ? $"brain:{brain.Name}" : brain.Skill;

    private static int VersionNumber(string name)
    {
        var match = VersionToken().Match(name);
        return match.Success && int.TryParse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    [GeneratedRegex(@"_v(\d+)(?:_|$)", RegexOptions.CultureInvariant)]
    private static partial Regex VersionToken();
}
