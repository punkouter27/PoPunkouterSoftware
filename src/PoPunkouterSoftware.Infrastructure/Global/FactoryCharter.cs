using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Reads and atomically appends centralized owner requests and skill ideas in <c>scripts/global/unite_factory.json</c>
/// from <c>/global/factory</c>, so all UNITE requests and training ideas live in <c>PoPunkouterSoftware</c>.
/// </summary>
public static partial class FactoryCharter
{
    public const string RelativePath = "scripts/global/unite_factory.json";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    [GeneratedRegex("^[a-z][a-z0-9_]{0,47}$")]
    private static partial Regex SkillPattern();

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonSlug();

    public static string PathIn(string repoRoot) =>
        Path.Combine(repoRoot, RelativePath.Replace('/', Path.DirectorySeparatorChar));

    public static (string? Id, Dictionary<string, string[]> Errors) AddRequest(
        string repoRoot, FactoryAddRequestDto? input, DateTimeOffset now)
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
            return (null, errors);

        var root = Load(repoRoot);
        if (root is null)
            return (null, new() { ["charter"] = ["The factory charter (scripts/global/unite_factory.json) could not be read."] });

        var list = root["requests"] as JsonArray ?? [];
        var existing = list.OfType<JsonObject>()
            .Select(o => o["id"]?.GetValue<string>())
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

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

        list.Add(entry);
        root["requests"] = list;
        Save(repoRoot, root);
        return (id, errors);
    }

    public static (string? Skill, Dictionary<string, string[]> Errors) AddProposal(
        string repoRoot, FactoryAddIdeaDto? input)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var title = (input?.Title ?? "").Trim();
        if (title.Length is 0 or > 120)
            errors["title"] = ["Write a title of 1 to 120 characters."];
        var rawSkill = (input?.Skill ?? "").Trim().ToLowerInvariant();
        var skill = rawSkill.Length > 0 ? rawSkill : Slugify(title, '_');
        if (!SkillPattern().IsMatch(skill))
            errors["skill"] = ["Skill id must start with a letter and use lowercase letters, digits, or underscores (max 48 chars)."];
        var why = (input?.Why ?? "").Trim();
        if (why.Length is 0 or > 400)
            errors["why"] = ["Explain why this idea matters (1 to 400 characters)."];
        var score = input?.Score ?? 6.0;
        if (double.IsNaN(score) || score is < 1 or > 10)
            errors["score"] = ["Priority score must be between 1 and 10."];
        if (errors.Count > 0)
            return (null, errors);

        var root = Load(repoRoot);
        if (root is null)
            return (null, new() { ["charter"] = ["The factory charter (scripts/global/unite_factory.json) could not be read."] });

        var list = root["proposals"] as JsonArray ?? [];
        if (list.OfType<JsonObject>().Any(o => string.Equals(o["skill"]?.GetValue<string>(), skill, StringComparison.Ordinal)))
            return (null, new() { ["skill"] = [$"An idea for skill '{skill}' already exists in the charter."] });

        list.Add(new JsonObject
        {
            ["skill"] = skill,
            ["title"] = title,
            ["score"] = Math.Round(score, 1),
            ["why"] = why,
        });
        root["proposals"] = list;
        Save(repoRoot, root);
        return (skill, errors);
    }

    /// <summary>Merges newly added charter requests and proposals into <paramref name="status"/> so they show immediately before the next Python cycle.</summary>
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
                var kind = o["kind"]?.GetValue<string>() ?? "asset";
                status.Requests.Add(new FactoryRequestDto
                {
                    Id = id,
                    Kind = kind,
                    Title = o["title"]?.GetValue<string>(),
                    Detail = o["detail"]?.GetValue<string>(),
                    App = o["app"]?.GetValue<string>(),
                    Status = o["status"]?.GetValue<string>() ?? "open",
                    Spec = o["spec"]?.GetValue<string>() ?? defaultSpec,
                    Accept = [.. FactoryUploads.DefaultAccept],
                });
            }
        }

        if (root["proposals"] is JsonArray props)
        {
            var seen = status.Proposals.Select(p => p.Skill).OfType<string>().ToHashSet(StringComparer.Ordinal);
            foreach (var o in props.OfType<JsonObject>())
            {
                var skill = o["skill"]?.GetValue<string>();
                if (string.IsNullOrEmpty(skill) || !seen.Add(skill))
                    continue;
                status.Proposals.Add(new FactoryProposalDto
                {
                    Skill = skill,
                    Title = o["title"]?.GetValue<string>(),
                    Why = o["why"]?.GetValue<string>(),
                    Score = o["score"] is JsonValue v && v.TryGetValue<double>(out var s) ? s : 5.0,
                    Status = "suggested",
                });
            }
        }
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
