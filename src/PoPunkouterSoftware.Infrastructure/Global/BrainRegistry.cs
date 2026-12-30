using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Export to repo's one write besides the copied files: the brain's entry in a target repo's own brain index (PoBoxUnreal's
/// <c>agents/registry.json</c>, <c>{"policies": [{name, path, app, policy_sha256, ...}]}</c>). No I/O: the exporter reads the
/// index and the fetched sidecar and writes back what this returns. The entry is keyed by <c>policy_sha256</c>, so a second
/// export of the same brain changes nothing; keys this does not set (a hand-written <c>training_note</c>) are kept.
/// The text is written the way the index's own tools write it (2-space indent, no ASCII escaping, the file's line ending
/// and final newline), so an update touches only the entry's lines.
/// </summary>
public static partial class BrainRegistry
{
    private static readonly JsonSerializerOptions LfOptions = new()
    {
        WriteIndented = true,
        IndentSize = 2,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions CrLfOptions = new()
    {
        WriteIndented = true,
        IndentSize = 2,
        NewLine = "\r\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public const string Added = "added";
    public const string Updated = "updated";
    public const string Unchanged = "already listed";

    /// <summary>What the exporter knows about the brain: the store entry and the sidecar it fetched next to the .onnx.</summary>
    public sealed record Brain(string Name, string App, string Status, string PolicySha256, string RelativeOnnxPath, JsonObject? Sidecar,
        int? Version = null, int? ModelVersion = null);

    public static int ParseVersion(string? brainName)
    {
        if (string.IsNullOrWhiteSpace(brainName))
            return 1;
        var m = VersionRegex().Match(brainName);
        return m.Success && int.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : 1;
    }

    [GeneratedRegex(@"_v(\d+)(?:_|$)", RegexOptions.CultureInvariant)]
    private static partial Regex VersionRegex();

    /// <summary>The index with the brain listed, and how (<see cref="Added"/>, <see cref="Updated"/>, <see cref="Unchanged"/>).
    /// Json is null when nothing needs writing; Problem is set (and nothing is written) when the index is not one.</summary>
    public sealed record Result(string? Json, string Outcome, string? Problem = null);

    public static Result Upsert(string indexJson, Brain brain)
    {
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(indexJson) as JsonObject;
        }
        catch (JsonException)
        {
            root = null;
        }

        if (root?["policies"] is not JsonArray policies)
            return new Result(null, "", "it has no \"policies\" list, so it was left as it is");

        var existing = policies.OfType<JsonObject>()
            .FirstOrDefault(p => string.Equals(p["policy_sha256"]?.GetValue<string>(), brain.PolicySha256, StringComparison.OrdinalIgnoreCase));
        var entry = existing is null ? new JsonObject() : (JsonObject)existing.DeepClone();
        foreach (var (key, value) in Fields(brain))
            entry[key] = value;

        if (existing is not null && JsonNode.DeepEquals(existing, entry))
            return new Result(null, Unchanged);

        if (existing is null)
            policies.Add(entry);
        else
            policies[policies.IndexOf(existing)] = entry;

        var crlf = indexJson.Contains("\r\n", StringComparison.Ordinal);
        var text = root.ToJsonString(crlf ? CrLfOptions : LfOptions);
        if (indexJson.EndsWith('\n'))
            text += crlf ? "\r\n" : "\n";
        return new Result(text, existing is null ? Added : Updated);
    }

    /// <summary>The keys the entry gets, in the order PoBoxUnreal's own entries list them.</summary>
    private static IEnumerable<(string Key, JsonNode? Value)> Fields(Brain b)
    {
        var sc = b.Sidecar;
        string? Str(string key) => sc?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        int? Int(string key) => sc?[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;
        bool Bool(string key) => sc?[key] is JsonValue v && v.TryGetValue<bool>(out var x) && x;
        string? Short(string key) => Str(key) is { Length: >= 16 } sha ? sha[..16] : null;

        yield return ("name", b.Name);
        yield return ("version", b.Version ?? Int("version") ?? ParseVersion(b.Name));
        if (b.ModelVersion is { } mv && mv > 0)
            yield return ("model_version", mv);
        yield return ("path", b.RelativeOnnxPath);
        yield return ("app", b.App);
        yield return ("creature", Str("creature"));
        yield return ("skill", Str("skill"));
        yield return ("tier", Str("tier") ?? b.Status);
        yield return ("n_obs", Int("n_obs"));
        yield return ("n_action", Int("n_action"));
        yield return ("interface_sha256_16", Str("interface_sha256_16") ?? Short("interface_sha256"));
        yield return ("policy_sha256", b.PolicySha256);
        yield return ("status", b.Status);
        yield return ("portable", Bool("portable"));
        yield return ("robot_ready", Bool("robot_ready"));
        yield return ("morphology_sha256_16", Short("morphology_sha256"));
        yield return ("source", "shared brain store (R44), copied by PoPunkouterSoftware Export to repo");
    }
}
