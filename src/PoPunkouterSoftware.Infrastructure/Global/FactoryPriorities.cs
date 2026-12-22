using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// The owner's order for the factory's work list: validation and the <c>priorities.json</c> file next to status.json.
/// The site writes only this file; the factory reads it on its next cycle.
/// </summary>
public static partial class FactoryPriorities
{
    public const int MaxItems = 200;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    public const string FileName = "priorities.json";

    [GeneratedRegex("^[a-z]+:[a-z0-9_-]{1,64}$")]
    private static partial Regex IdPattern();

    public static bool IsValidId(string? id) => id is not null && IdPattern().IsMatch(id);

    /// <summary>Problems with an order (empty list = fine). An empty order is valid: it means reset.</summary>
    public static List<string> Validate(IReadOnlyList<string>? order, IReadOnlyCollection<string> knownIds)
    {
        var problems = new List<string>();
        if (order is null)
            return ["Send an order list."];
        if (order.Count > MaxItems)
            problems.Add($"At most {MaxItems} items can be ordered.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in order.Take(MaxItems + 1))
        {
            if (!IsValidId(id))
                problems.Add($"'{id}' is not a valid item id.");
            else if (!seen.Add(id))
                problems.Add($"'{id}' appears more than once.");
            else if (!knownIds.Contains(id))
                problems.Add($"'{id}' is not in the factory's list.");
        }
        return problems;
    }

    private static string PathIn(string repoRoot) =>
        Path.Combine(repoRoot, "scripts", "global", ".local", "unite_factory", FileName);

    public static FactoryPrioritiesDto? Read(string repoRoot)
    {
        var (dto, _) = ReadWithLabels(repoRoot);
        return dto;
    }

    public static (FactoryPrioritiesDto? Priorities, Dictionary<string, string> Labels) ParseWithLabels(string? json)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json))
            return (null, labels);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("order", out var order) || order.ValueKind != JsonValueKind.Array)
                return (null, labels);
            if (doc.RootElement.TryGetProperty("labels", out var lbl) && lbl.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in lbl.EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { Length: > 0 } text)
                        labels[p.Name] = text;
                }
            }
            var items = order.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!).ToList();
            if (items.Count == 0)
                return (null, labels);
            DateTimeOffset? at = doc.RootElement.TryGetProperty("updated_at", out var u) && u.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(u.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) ? parsed : null;
            return (new FactoryPrioritiesDto
            {
                Order = items,
                UpdatedAt = at,
            }, labels);
        }
        catch (JsonException)
        {
            return (null, labels);
        }
    }

    public static DateTimeOffset? ReadUpdatedAt(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("updated_at", out var u)
                && u.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(u.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                ? parsed
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string Serialize(IReadOnlyList<string> order, DateTimeOffset now, IReadOnlyDictionary<string, string>? labels = null)
    {
        var keptLabels = labels is { Count: > 0 }
            ? order.Where(labels.ContainsKey).Distinct(StringComparer.Ordinal).ToDictionary(k => k, k => labels[k], StringComparer.Ordinal)
            : null;
        var updatedAt = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        return keptLabels is { Count: > 0 }
            ? JsonSerializer.Serialize(new { order, labels = keptLabels, updated_at = updatedAt, by = "owner" }, Indented)
            : JsonSerializer.Serialize(new { order, updated_at = updatedAt, by = "owner" }, Indented);
    }

    public static (FactoryPrioritiesDto? Priorities, Dictionary<string, string> Labels) ReadWithLabels(string repoRoot)
    {
        try
        {
            var path = PathIn(repoRoot);
            return File.Exists(path) ? ParseWithLabels(File.ReadAllText(path)) : (null, new Dictionary<string, string>(StringComparer.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, new Dictionary<string, string>(StringComparer.Ordinal));
        }
    }

    /// <summary>Saves the order atomically (temp file, then replace); an empty order deletes the file.</summary>
    public static FactoryPrioritiesDto? Save(string repoRoot, IReadOnlyList<string> order, DateTimeOffset now,
        IReadOnlyDictionary<string, string>? labels = null)
    {
        var path = PathIn(repoRoot);
        if (order.Count == 0)
        {
            File.Delete(path);
            return null;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = Serialize(order, now, labels);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, path, overwrite: true);
        return new FactoryPrioritiesDto { Order = [.. order], UpdatedAt = now };
    }

    /// <summary>Places <paramref name="itemId"/> at the front of the factory's queue (preserving any existing custom order behind it
    /// and removing any alias IDs referring to the same item so duplicates never accumulate).</summary>
    public static FactoryPrioritiesDto? EnqueueFront(string repoRoot, string itemId, DateTimeOffset now, string? label = null,
        IEnumerable<string>? aliases = null)
    {
        if (!IsValidId(itemId))
            return Read(repoRoot);
        var drop = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { itemId };
        if (aliases is not null)
        {
            foreach (var a in aliases)
            {
                if (!string.IsNullOrWhiteSpace(a))
                    drop.Add(a);
            }
        }
        var (current, labels) = ReadWithLabels(repoRoot);
        var existing = current?.Order ?? [];
        var next = new List<string>(Math.Min(existing.Count + 1, MaxItems)) { itemId };
        foreach (var id in existing)
        {
            if (next.Count >= MaxItems)
                break;
            if (!drop.Contains(id))
                next.Add(id);
        }
        if (!string.IsNullOrWhiteSpace(label))
            labels[itemId] = label.Trim();
        return Save(repoRoot, next, now, labels);
    }

    /// <summary>Removes every queued/priority entry belonging to <paramref name="modelId"/> or its behaviours.</summary>
    public static FactoryPrioritiesDto? RemoveForModel(string repoRoot, string modelId, IReadOnlyCollection<string> behaviourIds, DateTimeOffset now)
    {
        var (current, labels) = ReadWithLabels(repoRoot);
        if (current is null)
            return null;

        var behSet = behaviourIds.Count > 0
            ? new HashSet<string>(behaviourIds, StringComparer.OrdinalIgnoreCase)
            : null;
        var modelPrefix = modelId + "_";
        var modelDash = modelId + "-";
        var labelPrefix = modelId + ":";

        bool Matches(string itemId)
        {
            var rest = itemId.Contains(':') ? itemId[(itemId.IndexOf(':') + 1)..] : itemId;
            if (string.Equals(rest, modelId, StringComparison.OrdinalIgnoreCase)
                || rest.StartsWith(modelPrefix, StringComparison.OrdinalIgnoreCase)
                || rest.StartsWith(modelDash, StringComparison.OrdinalIgnoreCase))
                return true;
            if (behSet is not null && behSet.Contains(rest))
                return true;
            return labels.TryGetValue(itemId, out var lbl) && lbl.StartsWith(labelPrefix, StringComparison.OrdinalIgnoreCase);
        }

        var kept = current.Order.Where(id => !Matches(id)).ToList();
        if (kept.Count == current.Order.Count)
            return current;

        foreach (var key in labels.Keys.Where(Matches).ToList())
            labels.Remove(key);
        return Save(repoRoot, kept, now, labels);
    }

    /// <summary>Removes one completed behaviour and its aliases from <c>priorities.json</c>.</summary>
    public static FactoryPrioritiesDto? RemoveBehaviour(string repoRoot, string behaviourId, string? creature, string? skill, DateTimeOffset now)
    {
        var (current, labels) = ReadWithLabels(repoRoot);
        if (current is null)
            return null;

        var drop = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { $"behaviour:{behaviourId}" };
        if (!string.IsNullOrWhiteSpace(creature) && !string.IsNullOrWhiteSpace(skill))
        {
            drop.Add($"character:{creature}-{skill}");
            drop.Add($"behaviour:{creature}_{skill}");
        }

        var kept = current.Order.Where(id => !drop.Contains(id)).ToList();
        if (kept.Count == current.Order.Count)
            return current;

        foreach (var key in drop)
            labels.Remove(key);
        return Save(repoRoot, kept, now, labels);
    }
}
