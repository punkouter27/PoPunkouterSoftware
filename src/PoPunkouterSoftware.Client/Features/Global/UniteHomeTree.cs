using System.Globalization;
using System.Text.RegularExpressions;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>
/// Pure ordering, run-collapse filtering, and concise row formatting for the UNITE Home child grid.
/// Keeps one row per Behaviour by default (hiding historical/failed runs behind an inline expand toggle)
/// while always surfacing actively running runs, search matches, and the Training runs filter.
/// </summary>
public static partial class UniteHomeTree
{
    public static bool ForcesRunsOpen(string filter, string? search) =>
        string.Equals(filter, UniteInventoryCategories.Training, StringComparison.Ordinal)
        || !string.IsNullOrWhiteSpace(search);

    public static bool IsActiveRun(UniteInventoryItemDto item) =>
        item.Category == UniteInventoryCategories.Training
        && item.Status.StartsWith("Running", StringComparison.OrdinalIgnoreCase);

    public static List<UniteInventoryItemDto> OrderChildren(
        IReadOnlyList<UniteInventoryItemDto> items,
        string filter,
        string? search,
        IReadOnlySet<string> expandedBehaviours,
        string? pinnedRunId = null)
    {
        var ordered = new List<UniteInventoryItemDto>(items.Count);
        var behaviours = items.Where(i => i.Category == UniteInventoryCategories.Behaviour)
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var runsByBehaviour = items.Where(i => i.Category == UniteInventoryCategories.Training && !string.IsNullOrWhiteSpace(i.BehaviourId))
            .GroupBy(i => i.BehaviourId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.UpdatedAt).ToList(), StringComparer.Ordinal);
        var placedRuns = new HashSet<string>(StringComparer.Ordinal);
        var forceOpen = ForcesRunsOpen(filter, search);

        foreach (var b in behaviours)
        {
            ordered.Add(b);
            if (runsByBehaviour.TryGetValue(b.BehaviourId, out var runs))
            {
                var showAll = forceOpen || expandedBehaviours.Contains(b.BehaviourId);
                foreach (var r in runs)
                {
                    placedRuns.Add(r.Id);
                    if (showAll || IsActiveRun(r) || string.Equals(r.Id, pinnedRunId, StringComparison.Ordinal))
                        ordered.Add(r);
                }
            }
        }

        ordered.AddRange(items.Where(i => i.Category == UniteInventoryCategories.Training && !placedRuns.Contains(i.Id))
            .OrderByDescending(i => i.UpdatedAt));
        ordered.AddRange(items.Where(i => i.Category == UniteInventoryCategories.Brain)
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase));
        ordered.AddRange(items.Where(i => i.Category is not (UniteInventoryCategories.Behaviour or UniteInventoryCategories.Training or UniteInventoryCategories.Brain)));
        return ordered;
    }

    public static string DisplayName(UniteInventoryItemDto item, bool isNestedRun, TimeZoneInfo? timeZone = null)
    {
        if (!isNestedRun)
            return item.Name;

        var stamp = FormatRunTimestamp(item, timeZone);
        if (stamp is null)
            return item.Id.Length > 0 ? item.Id : item.Name;

        return string.IsNullOrWhiteSpace(item.Where)
            ? stamp
            : $"{stamp} · {item.Where}";
    }

    /// <summary>The items that belong to no model in the inventory: deployed brains whose model is gone, orphan runs, AI skills.</summary>
    public static List<UniteInventoryItemDto> Unlinked(IReadOnlyCollection<UniteInventoryItemDto> items)
    {
        var models = items.Where(IsModel).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        return [.. items.Where(i => !IsModel(i) && (string.IsNullOrWhiteSpace(i.ModelId) || !models.Contains(i.ModelId)))];
    }

    private static bool IsModel(UniteInventoryItemDto item) =>
        item.Category is UniteInventoryCategories.Model or UniteInventoryCategories.GeneratedObject;

    public static string ItemLine(UniteInventoryItemDto item, bool isNestedRun)
    {
        var where = item.DeployedTo.Count > 0
            ? $"in {string.Join(", ", item.DeployedTo)}"
            : isNestedRun ? "" : item.Where;
        return string.Join(" · ", new[] { item.Details, where }.Where(p => !string.IsNullOrWhiteSpace(p)));
    }

    private static string? FormatRunTimestamp(UniteInventoryItemDto item, TimeZoneInfo? timeZone)
    {
        if (item.UpdatedAt is { } when)
        {
            var local = TimeZoneInfo.ConvertTime(when, timeZone ?? TimeZoneInfo.Local);
            return local.ToString("MMM d, HH:mm", CultureInfo.InvariantCulture);
        }

        var match = RunIdTimestampRegex().Match(item.Id);
        if (match.Success && DateTime.TryParseExact(
                match.Groups[1].Value, "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return parsed.ToString("MMM d, HH:mm", CultureInfo.InvariantCulture);
        }

        return null;
    }

    [GeneratedRegex(@"_(\d{8}_\d{6})$")]
    private static partial Regex RunIdTimestampRegex();
}
