using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// The handover from UNITE Home to the factory (owner 2026-12-15: meshes are added in one place, Home's Add model). Home
/// builds the model; this writes it to <c>characters.json</c> next to status.json, and on its next cycle the factory
/// trains it to stand and then walk and closes the request it was made for.
/// </summary>
public static partial class FactoryCharacters
{
    public const string FileName = "characters.json";

    public sealed record Entry(string File, string? Request, bool Train);

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$")]
    private static partial Regex RequestIdPattern();

    public static bool IsValidRequestId(string? id) => id is not null && RequestIdPattern().IsMatch(id);

    public static IReadOnlyDictionary<string, Entry> Read(string repoRoot)
    {
        var all = new Dictionary<string, Entry>(StringComparer.Ordinal);
        if (FactoryControls.Load(repoRoot, FileName)["characters"] is not JsonObject saved)
            return all;
        foreach (var (id, value) in saved)
        {
            if (value is JsonObject c)
                all[id] = new Entry(Text(c, "file") ?? "", Text(c, "request"), c["train"] is JsonValue t && t.TryGetValue<bool>(out var train) && train);
        }
        return all;
    }

    /// <summary>Hands a finished model over; adding the same model again replaces its entry.</summary>
    public static void Add(string repoRoot, string modelId, string file, string? request, bool train, DateTimeOffset now)
    {
        var node = FactoryControls.Load(repoRoot, FileName);
        var all = node["characters"] as JsonObject ?? [];
        all[modelId] = new JsonObject
        {
            ["file"] = file,
            ["request"] = request,
            ["train"] = train,
            ["at"] = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        };
        node["characters"] = all;
        FactoryControls.Save(repoRoot, FileName, node);
    }

    /// <summary>Removes <paramref name="modelId"/> from <c>characters.json</c> when present.</summary>
    public static void Remove(string repoRoot, string modelId)
    {
        var node = FactoryControls.Load(repoRoot, FileName);
        if (node["characters"] is not JsonObject all || !all.Remove(modelId))
            return;
        FactoryControls.Save(repoRoot, FileName, node);
    }

    private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}
