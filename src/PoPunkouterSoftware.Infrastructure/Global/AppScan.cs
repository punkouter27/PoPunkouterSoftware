using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// The pure half of the app scan (owner 2026-12-15): which files of an Unreal app's repo to read, the digest the AI gets,
/// checking the AI's reply, merging every app's needs into one ranked list, and the saved file
/// (<c>docs/unite/apps/app_scan.json</c>). The GitHub and AI calls are in the Api's AppRepoScanner.
/// </summary>
public static partial class AppScan
{
    public const string RelativePath = "docs/unite/apps/app_scan.json";

    public const int MaxDocs = 6;
    public const int MaxDocChars = 5000;
    public const int MaxDigestDocChars = 22000;
    private const int MaxClasses = 120;
    private const int MaxAssets = 200;
    private const int MaxMoves = 10;
    private const int MaxCreatures = 6;
    private const int MaxCharacters = 8;

    /// <summary>The docs that say most about a game, best first; then the other top-level docs.</summary>
    private static readonly string[] PreferredDocs =
        ["README.md", "SPEC.md", "docs/PRD.md", "docs/SPEC.md", "docs/ROADMAP.md", "PRD.md", "ROADMAP.md"];

    /// <summary>Folders whose asset names say nothing about the game (engine samples, one-file-per-actor hashes).</summary>
    private static readonly string[] NoiseFolders =
        ["/StarterContent/", "/Developers/", "/Collections/", "/__ExternalActors__/", "/__ExternalObjects__/", "/ThirdParty/"];

    [GeneratedRegex("^[A-Z0-9]{16,}$")]
    private static partial Regex HashName();

    [GeneratedRegex("[^a-z0-9_]+")]
    private static partial Regex NonSkill();

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static string PathIn(string repoRoot) => Path.Combine(repoRoot, RelativePath.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>The docs to read from a repo tree: the preferred ones, other top-level docs (not agent rules), the .uproject.</summary>
    public static IReadOnlyList<string> PickDocs(IEnumerable<string> paths)
    {
        var all = paths.ToList();
        var picked = new List<string>();
        foreach (var want in PreferredDocs)
        {
            if (all.FirstOrDefault(p => string.Equals(p, want, StringComparison.OrdinalIgnoreCase)) is { } hit && !picked.Contains(hit))
                picked.Add(hit);
        }
        picked.AddRange(all.Where(p => p.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                                       && p.Count(c => c == '/') <= 1
                                       && (!p.Contains('/') || p.StartsWith("docs/", StringComparison.OrdinalIgnoreCase))
                                       && !Path.GetFileName(p).Contains("AGENTS", StringComparison.OrdinalIgnoreCase)
                                       && !Path.GetFileName(p).Contains("CHANGELOG", StringComparison.OrdinalIgnoreCase)
                                       && !picked.Contains(p))
            .OrderBy(p => p.Count(c => c == '/')).ThenBy(p => p, StringComparer.OrdinalIgnoreCase));
        var docs = picked.Take(MaxDocs - 1).ToList();
        if (all.FirstOrDefault(p => !p.Contains('/') && p.EndsWith(".uproject", StringComparison.OrdinalIgnoreCase)) is { } project)
            docs.Add(project);
        return docs;
    }

    /// <summary>The digest the AI reads: the docs (each cut to <see cref="MaxDocChars"/>), C++ class names, map and asset names.</summary>
    public static string BuildDigest(string repo, IReadOnlyList<string> paths, IReadOnlyList<(string Path, string Text)> docs)
    {
        var sb = new StringBuilder();
        sb.Append("APP: ").AppendLine(repo);
        var budget = MaxDigestDocChars;
        foreach (var (path, text) in docs)
        {
            if (budget <= 0)
                break;
            var cut = text.Length > Math.Min(MaxDocChars, budget) ? text[..Math.Min(MaxDocChars, budget)] + "\n[...cut]" : text;
            budget -= cut.Length;
            sb.Append("\n=== FILE ").Append(path).AppendLine(" ===").AppendLine(cut.Trim());
        }

        var classes = paths.Where(p => p.StartsWith("Source/", StringComparison.OrdinalIgnoreCase) && p.EndsWith(".h", StringComparison.OrdinalIgnoreCase))
            .Select(p => Path.GetFileNameWithoutExtension(p)).Distinct(StringComparer.Ordinal).Take(MaxClasses).ToList();
        var maps = paths.Where(p => p.EndsWith(".umap", StringComparison.OrdinalIgnoreCase) && !IsNoise(p))
            .Select(p => Path.GetFileNameWithoutExtension(p)).Distinct(StringComparer.Ordinal).ToList();
        var assets = paths.Where(p => p.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) && !IsNoise(p))
            .Select(p => Path.GetFileNameWithoutExtension(p)).Where(n => !HashName().IsMatch(n))
            .Distinct(StringComparer.Ordinal).Take(MaxAssets).ToList();
        sb.Append("\n=== C++ CLASSES (").Append(classes.Count).AppendLine(") ===").AppendLine(string.Join(", ", classes));
        sb.Append("\n=== MAPS (").Append(maps.Count).AppendLine(") ===").AppendLine(string.Join(", ", maps));
        sb.Append("\n=== ASSET NAMES (").Append(assets.Count).AppendLine(", Blueprint logic itself is binary and not shown) ===").AppendLine(string.Join(", ", assets));
        return sb.ToString();

        static bool IsNoise(string p) => NoiseFolders.Any(f => ("/" + p).Contains(f, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The skill list the AI maps needs onto: <c>id: label</c>, one per line.</summary>
    public static string CatalogText() =>
        string.Join("\n", BehaviourSkills.Catalog.Select(s => $"{s.Id}: {s.Label}"));

    /// <summary>
    /// Reads the AI's JSON reply into <paramref name="app"/>. Skill ids are cleaned, checked against the catalog
    /// (<see cref="AppScanMoveDto.Known"/>), importance kept to 1..10, lists and texts capped. Returns the error, or null.
    /// </summary>
    public static string? ApplyReply(AppScanAppDto app, string? reply)
    {
        var text = reply?.Trim() ?? "";
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
            return "The AI's answer had no JSON object.";
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(text[start..(end + 1)]) as JsonObject;
        }
        catch (JsonException ex)
        {
            return "The AI's answer was not valid JSON: " + ex.Message;
        }
        if (root is null)
            return "The AI's answer was not a JSON object.";

        app.Summary = Cap(Str(root["summary"]), 600);
        if (string.IsNullOrWhiteSpace(app.Summary))
            return "The AI's answer had no summary.";
        app.Characters = [.. Items(root["characters"]).Select(n => Cap(Str(n), 120)).OfType<string>().Where(s => s.Length > 0).Take(MaxCharacters)];

        var moves = new Dictionary<string, AppScanMoveDto>(StringComparer.Ordinal);
        foreach (var o in Items(root["moves"]).OfType<JsonObject>())
        {
            var skill = SkillId(Str(o["skill"]));
            var title = Cap(Str(o["title"]), 100) ?? "";
            if (skill.Length == 0 || title.Length == 0)
                continue;
            var importance = o["importance"] is JsonValue v && v.TryGetValue<double>(out var d) ? (int)Math.Round(d) : 5;
            var move = new AppScanMoveDto
            {
                Skill = skill,
                Title = title,
                Evidence = Cap(Str(o["evidence"]), 240),
                Importance = Math.Clamp(importance, 1, 10),
                Known = BehaviourSkills.Find(skill) is not null,
            };
            if (!moves.TryGetValue(skill, out var had) || had.Importance < move.Importance)
                moves[skill] = move;
        }
        app.Moves = [.. moves.Values.OrderByDescending(m => m.Importance).Take(MaxMoves)];
        app.Creatures = [.. Items(root["creatures"]).OfType<JsonObject>()
            .Select(o => new AppScanCreatureDto { Title = Cap(Str(o["title"]), 100) ?? "", Why = Cap(Str(o["why"]), 240) })
            .Where(c => c.Title.Length > 0).Take(MaxCreatures)];
        return null;
    }

    /// <summary>Every app's moves by skill: needed by more apps first, then by summed importance.</summary>
    public static List<AppScanNeedDto> Merge(IEnumerable<AppScanAppDto> apps) =>
        [.. apps.Where(a => a.Error is null)
            .SelectMany(a => a.Moves.Select(m => (a.Repo, Move: m)))
            .GroupBy(x => x.Move.Skill, StringComparer.Ordinal)
            .Select(g =>
            {
                var best = g.OrderByDescending(x => x.Move.Importance).ToList();
                var top = best[0];
                return new AppScanNeedDto
                {
                    Skill = g.Key,
                    Title = BehaviourSkills.Find(g.Key) is { Label.Length: > 0 } known ? Capitalize(known.Label) : top.Move.Title,
                    Known = top.Move.Known,
                    Apps = [.. best.Select(x => x.Repo).Distinct(StringComparer.Ordinal)],
                    Score = best.Sum(x => x.Move.Importance),
                    Why = top.Move.Evidence is { Length: > 0 } ev ? $"{top.Repo}: {ev}" : top.Repo,
                };
            })
            .OrderByDescending(n => n.Apps.Count).ThenByDescending(n => n.Score).ThenBy(n => n.Skill, StringComparer.Ordinal)];

    public static AppScanDto? Load(string repoRoot)
    {
        try
        {
            var path = PathIn(repoRoot);
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), GlobalJsonContext.Default.AppScanDto) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Writes the scan atomically, indented so a diff shows what changed in an app.</summary>
    public static void Save(string repoRoot, AppScanDto scan)
    {
        var path = PathIn(repoRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var stored = new AppScanDto
        {
            Owner = scan.Owner,
            ScannedAt = scan.ScannedAt,
            Message = scan.Message,
            Apps = scan.Apps,
            Needs = scan.Needs,
        };
        var json = JsonNode.Parse(JsonSerializer.Serialize(stored, GlobalJsonContext.Default.AppScanDto))!.ToJsonString(Indented);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, json + "\n");
        File.Move(temp, path, overwrite: true);
    }

    public static string SkillId(string? raw)
    {
        var id = NonSkill().Replace((raw ?? "").Trim().ToLowerInvariant(), "_").Trim('_');
        return id.Length > 40 ? id[..40].TrimEnd('_') : id;
    }

    private static IEnumerable<JsonNode?> Items(JsonNode? node) => node as JsonArray ?? [];

    private static string? Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : null;

    private static string? Cap(string? s, int max) => s is null ? null : s.Length > max ? s[..max].TrimEnd() + "…" : s;

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
