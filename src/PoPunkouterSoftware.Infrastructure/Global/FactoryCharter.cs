using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Reads and atomically appends the owner's requests in <c>scripts/global/unite_factory.json</c>
/// from <c>/global/factory</c>, so every UNITE request lives in <c>PoPunkouterSoftware</c>. New things to train are behaviours, added on UNITE Home.
/// </summary>
public static partial class FactoryCharter
{
    public const string RelativePath = "scripts/global/unite_factory.json";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonSlug();

    public static string PathIn(string repoRoot) =>
        Path.Combine(repoRoot, RelativePath.Replace('/', Path.DirectorySeparatorChar));

    public static (JsonObject? Entry, string? Id, Dictionary<string, string[]> Errors) BuildRequestEntry(
        FactoryAddRequestDto? input, IReadOnlyCollection<string> existingIds, DateTimeOffset now)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var kind = (input?.Kind ?? "asset").Trim().ToLowerInvariant();
        if (kind is not ("asset" or "decision"))
            errors["kind"] = ["Kind must be 'asset' or 'decision'."];
        var title = (input?.Title ?? "").Trim();
        if (title.Length is 0 or > 120)
            errors["title"] = ["Write a title of 1 to 120 characters."];
        var detail = (input?.Detail ?? "").Trim();
        if (detail.Length > 600)
            errors["detail"] = ["Detail must be at most 600 characters."];
        var app = (input?.App ?? "").Trim();
        if (app.Length > 80)
            errors["app"] = ["App must be at most 80 characters."];
        var character = Slugify(input?.Character, '_');
        if (errors.Count > 0)
            return (null, null, errors);

        var existing = new HashSet<string>(existingIds, StringComparer.Ordinal);
        var prefix = kind == "asset" ? "mesh" : "decision";
        var baseSlug = Slugify(character.Length > 0 ? character : title, '-');
        if (baseSlug.Length == 0)
            baseSlug = "item";
        var id = UniqueId($"{prefix}-{baseSlug}", existing);

        var entry = new JsonObject
        {
            ["id"] = id,
            ["kind"] = kind,
            ["status"] = "open",
            ["title"] = kind == "asset" && !title.StartsWith("Human skinned mesh:", StringComparison.OrdinalIgnoreCase)
                ? $"Human skinned mesh: {title}"
                : title,
            ["detail"] = detail.Length > 0 ? detail : (kind == "asset" ? "Submitted from /global/factory." : title),
            ["app"] = app.Length > 0 ? app : "all Unreal apps",
            ["blocks"] = new JsonArray(),
            ["created_at"] = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        };
        if (kind == "asset" && character.Length > 0)
            entry["character"] = character;

        return (entry, id, errors);
    }

    public static (string? Id, Dictionary<string, string[]> Errors) AddRequest(
        string repoRoot, FactoryAddRequestDto? input, DateTimeOffset now)
    {
        var root = Load(repoRoot);
        if (root is null)
            return (null, new() { ["charter"] = ["The factory charter (scripts/global/unite_factory.json) could not be read."] });

        var list = root["requests"] as JsonArray ?? [];
        var existing = list.OfType<JsonObject>()
            .Select(o => o["id"]?.GetValue<string>())
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

        var (entry, id, errors) = BuildRequestEntry(input, existing, now);
        if (errors.Count > 0 || entry is null)
            return (null, errors);

        list.Add(entry);
        root["requests"] = list;
        Save(repoRoot, root);
        return (id, errors);
    }

    /// <summary>Merges requests submitted on the Azure site into <paramref name="status"/> without duplicates, and removes deleted request IDs.</summary>
    public static void OverlayCloudRequests(FactoryStatusDto status, JsonArray? cloudRequests, IReadOnlyCollection<string>? deletedIds = null)
    {
        if (deletedIds is { Count: > 0 })
        {
            var dead = deletedIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            status.Requests.RemoveAll(r => !string.IsNullOrWhiteSpace(r.Id) && dead.Contains(r.Id));
            status.Queue.RemoveAll(q =>
                q.Id is { Length: > 8 } qid
                && qid.StartsWith("request:", StringComparison.OrdinalIgnoreCase)
                && dead.Contains(qid["request:".Length..]));
        }
        if (cloudRequests is null || cloudRequests.Count == 0)
            return;
        var seen = status.Requests.Select(r => r.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var o in cloudRequests.OfType<JsonObject>())
        {
            var id = o["id"]?.GetValue<string>();
            if (string.IsNullOrEmpty(id) || !seen.Add(id))
                continue;
            status.Requests.Add(ToRequestDto(o, id, defaultSpec: null));
        }
    }

    /// <summary>Imports any new cloud-submitted requests into <c>scripts/global/unite_factory.json</c>. Returns count added.</summary>
    public static int ImportRequests(string repoRoot, JsonArray? cloudRequests)
    {
        if (cloudRequests is null || cloudRequests.Count == 0)
            return 0;
        var root = Load(repoRoot);
        if (root is null)
            return 0;

        var list = root["requests"] as JsonArray ?? [];
        var existing = list.OfType<JsonObject>()
            .Select(o => o["id"]?.GetValue<string>())
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

        var added = 0;
        foreach (var o in cloudRequests.OfType<JsonObject>())
        {
            var id = o["id"]?.GetValue<string>();
            if (string.IsNullOrEmpty(id) || !existing.Add(id))
                continue;
            list.Add(o.DeepClone());
            added++;
        }

        if (added > 0)
        {
            root["requests"] = list;
            Save(repoRoot, root);
        }
        return added;
    }

    /// <summary>Removes a request by <paramref name="id"/> from <c>scripts/global/unite_factory.json</c>. Returns true if removed.</summary>
    public static bool RemoveRequest(string repoRoot, string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;
        var root = Load(repoRoot);
        if (root?["requests"] is not JsonArray reqs)
            return false;

        var removed = false;
        for (var i = reqs.Count - 1; i >= 0; i--)
        {
            if (reqs[i] is JsonObject o && string.Equals(o["id"]?.GetValue<string>(), id, StringComparison.Ordinal))
            {
                reqs.RemoveAt(i);
                removed = true;
            }
        }
        if (removed)
            Save(repoRoot, root);
        return removed;
    }

    /// <summary>Merges newly added charter requests into <paramref name="status"/> so they show immediately before the next Python cycle.</summary>
    public static void OverlayPending(FactoryStatusDto status, string repoRoot)
    {
        var root = Load(repoRoot);
        if (root is null)
            return;

        var defaultSpec = root["mesh_spec"]?.GetValue<string>();
        if (root["requests"] is JsonArray reqs)
        {
            var seen = status.Requests.Select(r => r.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
            foreach (var o in reqs.OfType<JsonObject>())
            {
                var id = o["id"]?.GetValue<string>();
                if (string.IsNullOrEmpty(id) || !seen.Add(id))
                    continue;
                status.Requests.Add(ToRequestDto(o, id, defaultSpec));
            }
        }
    }

    private static FactoryRequestDto ToRequestDto(JsonObject o, string id, string? defaultSpec) => new()
    {
        Id = id,
        Kind = o["kind"]?.GetValue<string>() ?? "asset",
        Title = o["title"]?.GetValue<string>(),
        Detail = o["detail"]?.GetValue<string>(),
        App = o["app"]?.GetValue<string>(),
        Status = o["status"]?.GetValue<string>() ?? "open",
        Spec = o["spec"]?.GetValue<string>() ?? defaultSpec,
        Character = o["character"]?.GetValue<string>(),
        KeepOpen = o["keep_open"] is JsonValue k && k.TryGetValue<bool>(out var keep) && keep,
    };

    /// <summary>Removes requests and <c>characters.per_character</c> entries referencing <paramref name="modelId"/>.</summary>
    public static bool RemoveModelReferences(string repoRoot, string modelId)
    {
        var root = Load(repoRoot);
        if (root is null)
            return false;

        var changed = false;
        if (root["requests"] is JsonArray reqs)
        {
            for (var i = reqs.Count - 1; i >= 0; i--)
            {
                if (reqs[i] is not JsonObject o)
                    continue;
                var character = o["character"]?.GetValue<string>();
                var id = o["id"]?.GetValue<string>();
                if (string.Equals(character, modelId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(id, modelId, StringComparison.OrdinalIgnoreCase))
                {
                    reqs.RemoveAt(i);
                    changed = true;
                }
            }
        }

        if (root["characters"] is JsonObject chars
            && chars["per_character"] is JsonObject perChar
            && perChar.Remove(modelId))
        {
            changed = true;
        }

        if (changed)
            Save(repoRoot, root);
        return changed;
    }

    private static string Slugify(string? text, char sep)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";
        var clean = NonSlug().Replace(text.Trim().ToLowerInvariant(), sep.ToString()).Trim(sep);
        return clean.Length > 40 ? clean[..40].TrimEnd(sep) : clean;
    }

    private static string UniqueId(string candidate, HashSet<string> existing)
    {
        var baseId = candidate.Length > 58 ? candidate[..58].TrimEnd('-') : candidate;
        if (!existing.Contains(baseId))
            return baseId;
        for (var n = 2; ; n++)
        {
            var next = $"{baseId}-{n}";
            if (!existing.Contains(next))
                return next;
        }
    }

    private static JsonObject? Load(string repoRoot)
    {
        try
        {
            var path = PathIn(repoRoot);
            return File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject o ? o : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static void Save(string repoRoot, JsonObject root)
    {
        var path = PathIn(repoRoot);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, root.ToJsonString(Indented) + "\n");
        File.Move(temp, path, overwrite: true);
    }
}
