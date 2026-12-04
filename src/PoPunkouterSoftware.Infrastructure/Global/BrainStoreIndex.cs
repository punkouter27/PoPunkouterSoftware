using System.Text.Json;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// The shared brain store index (<c>docs/unite/brains.json</c>, R44) as far as Export to repo needs it, with no I/O:
/// which brains are stored, and whether one may be exported.
/// </summary>
public static class BrainStoreIndex
{
    /// <summary>One index entry: its name, tier (<c>dev</c>, <c>release</c>, <c>robot</c>, <c>legacy</c>…), hash, training repo and creature.</summary>
    public sealed record Entry(string Name, string Status, string PolicySha256, string App = "", string Creature = "");

    /// <summary>The entries of a <c>brains.json</c> index (<c>{"brains": [{"name", "status", "policy_sha256", "creature"}, …]}</c>).</summary>
    public static List<Entry> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("brains", out var brains) || brains.ValueKind != JsonValueKind.Array)
            return [];

        static string Text(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

        return [.. brains.EnumerateArray().Select(b => new Entry(Text(b, "name"), Text(b, "status"), Text(b, "policy_sha256"), Text(b, "app"), Text(b, "creature")))
            .Where(b => b.Name.Length > 0)];
    }

    /// <summary>The entry named exactly <paramref name="name"/>, or null.</summary>
    public static Entry? Find(IEnumerable<Entry> index, string? name) =>
        index.FirstOrDefault(b => string.Equals(b.Name, name, StringComparison.Ordinal));

    /// <summary>Why <paramref name="name"/> cannot be exported, or null when it can (it is in the store and not legacy).</summary>
    public static string? ExportProblem(IEnumerable<Entry> index, string name) => Find(index, name) switch
    {
        null => $"{name} is not in the shared brain store yet. Mark Complete first: that publishes it there.",
        { Status: "legacy" } => $"{name} is a legacy brain, kept as evidence: every loader refuses it, so it is not exported.",
        _ => null,
    };
}
