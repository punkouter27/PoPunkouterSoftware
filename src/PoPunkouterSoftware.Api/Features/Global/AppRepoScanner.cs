using System.Text.Json;
using System.Text.Json.Nodes;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// The app scan (owner 2026-12-15): reads every Unreal app in the factory charter (<c>apps</c>) from GitHub and asks the
/// site's AI (<see cref="AiTriageService"/>) what the game is and which R1 movements and creatures it needs. One GitHub
/// API call per repo (the tree); docs come from raw.githubusercontent.com. A repo whose tree is unchanged since the last
/// scan is reused without asking the AI again. The factory ranks its work by this file (charter app_scan, owner 2026-12-15) and starts the top trainable item.
/// </summary>
public sealed class AppRepoScanner(
    AiTriageService ai,
    LocalTrainingService local,
    IHttpClientFactory http,
    IConfiguration config,
    TimeProvider clock,
    ILogger<AppRepoScanner> logger)
{
    private const int MaxCompletionTokens = 6000;
    private const int MaxApps = 12;
    private int _running; // 1 while a scan runs: one at a time

    private const string SystemPrompt = """
        You read a video game's repository and say what the game needs from a robot character trainer.
        The games are Unreal Engine apps whose characters are driven by trained neural-network brains on one body:
        the Unitree R1 humanoid robot (also skinned as human characters). Brains are trained in MuJoCo with reinforcement
        learning, one skill per brain. Small extra creatures (worms, spiders, jointed props such as a lamp or cabinet) can be
        built and trained for crowds and scenery.

        Reply with ONE JSON object and nothing else:
        {
          "summary": "2-3 plain sentences: what the game is and how a player plays it",
          "characters": ["who moves in the game, e.g. 'the boxer (player)', 'opponent', 'crowd'"],
          "moves": [{"skill": "<id>", "title": "short plain name", "importance": 1-10, "evidence": "the file, doc line, class or asset that shows it"}],
          "creatures": [{"title": "a non-R1 creature the game could use", "why": "where it would appear"}]
        }

        Rules for "moves": use an id from the SKILL CATALOG (or its PROPOSED list) whenever one fits; otherwise invent a short snake_case id for a
        new skill (e.g. "get_up", "throw_punch"). Importance 10 = the game cannot work without it, 1 = nice to have.
        Only list movements of characters that are physically simulated or could be. Base every claim on the repo text;
        when the repo does not show something, leave it out. At most 10 moves and 6 creatures.
        """;

    public bool IsAvailable => ai.IsEnabled;

    private string Owner => config["AppScan:Owner"] is { Length: > 0 } owner ? owner : "punkouter27";

    private string? Deployment =>
        config["AppScan:Deployment"] is { Length: > 0 } dep ? dep
        : config["BehaviourGenerator:Deployment"] is { Length: > 0 } fallback ? fallback : null;

    /// <summary>The last saved scan, with <see cref="AppScanDto.CanScan"/> set for this host.</summary>
    public AppScanDto Read()
    {
        var root = local.RepoRoot;
        var scan = (root is null ? null : AppScan.Load(root)) ?? new AppScanDto
        {
            Owner = Owner,
            Message = root is null
                ? "App scans run on your PC, where the site can save them into the repo."
                : "Not scanned yet. Scan reads each app's repo on GitHub and lists what it needs.",
        };
        scan.CanScan = root is not null && IsAvailable;
        return scan;
    }

    /// <summary>Scans every charter app (in parallel). Null when a scan is already running.</summary>
    public async Task<AppScanDto?> ScanAsync(bool force, CancellationToken ct)
    {
        if (local.RepoRoot is not { } root)
            return Read();
        if (Interlocked.Exchange(ref _running, 1) == 1)
            return null;
        try
        {
            var previous = AppScan.Load(root);
            var apps = CharterApps(root);
            if (apps.Count == 0)
                return new AppScanDto { Owner = Owner, CanScan = true, Message = "The factory charter lists no apps (scripts/global/unite_factory.json, \"apps\")." };

            var catalog = AppScan.CatalogText() + CharterProposalsText(root);
            var results = await Task.WhenAll(apps.Select(repo =>
                ScanOneAsync(repo, previous?.Apps.FirstOrDefault(a => a.Repo == repo), force, catalog, ct)));
            var reused = results.Count(r => r.Reused);
            var failed = results.Count(r => r.App.Error is not null);
            var scan = new AppScanDto
            {
                Owner = Owner,
                ScannedAt = clock.GetUtcNow(),
                Apps = [.. results.Select(r => r.App)],
                Message = $"Scanned {apps.Count} app{(apps.Count == 1 ? "" : "s")} on {Owner}"
                          + (reused > 0 ? $"; {reused} unchanged since the last scan, reused" : "")
                          + (failed > 0 ? $"; {failed} could not be read" : "") + ".",
            };
            scan.Needs = AppScan.Merge(scan.Apps);
            AppScan.Save(root, scan);
            scan.CanScan = true;
            return scan;
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private async Task<(AppScanAppDto App, bool Reused)> ScanOneAsync(
        string repo, AppScanAppDto? previous, bool force, string catalog, CancellationToken ct)
    {
        var app = new AppScanAppDto { Repo = repo, ScannedAt = clock.GetUtcNow() };
        try
        {
            var client = http.CreateClient("github");
            var (tree, paths, treeError) = await ReadTreeAsync(client, repo, ct);
            if (treeError is not null)
            {
                app.Error = treeError;
                return (app, false);
            }
            if (!force && previous is { Error: null } && previous.Tree == tree)
                return (previous, true);

            app.Tree = tree;
            var docs = new List<(string Path, string Text)>();
            foreach (var path in AppScan.PickDocs(paths))
            {
                var url = $"https://raw.githubusercontent.com/{Owner}/{repo}/HEAD/{string.Join('/', path.Split('/').Select(Uri.EscapeDataString))}";
                using var resp = await client.GetAsync(url, ct);
                if (resp.IsSuccessStatusCode)
                    docs.Add((path, await resp.Content.ReadAsStringAsync(ct)));
            }
            app.Sources = [.. docs.Select(d => d.Path)];

            var prompt = $"SKILL CATALOG (id: what it is):\n{catalog}\n\n{AppScan.BuildDigest(repo, paths, docs)}";
            var completion = await ai.CompleteAsync(SystemPrompt, prompt, MaxCompletionTokens, Deployment, imageDataUrl: null, bypassCache: force, ct: ct);
            app.Model = completion.Model;
            if (!completion.Available || string.IsNullOrWhiteSpace(completion.Summary))
            {
                app.Error = AiTriageService.FormatConfigError(completion.Reason, "app summary");
                return (app, false);
            }
            app.Error = AppScan.ApplyReply(app, completion.Summary);
            if (app.Error is not null)
                logger.LogInformation("App scan of {Repo}: {Error}", repo, app.Error);
            return (app, false);
        }
        // Any failure of one repo (HTTP, timeout, an open circuit on the github client, bad JSON) stays that app's error.
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            logger.LogWarning(ex, "App scan of {Repo} failed", repo);
            app.Error = "GitHub or the AI did not answer: " + ex.Message;
            return (app, false);
        }
    }

    /// <summary>The repo's whole file list and its tree hash, in one GitHub API call.</summary>
    private async Task<(string? Tree, List<string> Paths, string? Error)> ReadTreeAsync(HttpClient client, string repo, CancellationToken ct)
    {
        using var resp = await client.GetAsync($"https://api.github.com/repos/{Owner}/{repo}/git/trees/HEAD?recursive=1", ct);
        if (!resp.IsSuccessStatusCode)
            return (null, [], resp.StatusCode == System.Net.HttpStatusCode.NotFound
                ? $"No repo {Owner}/{repo} on GitHub (or it is private and the site's token cannot read it)."
                : $"GitHub answered {(int)resp.StatusCode} for {Owner}/{repo}.");
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var tree = doc.RootElement.TryGetProperty("sha", out var sha) ? sha.GetString() : null;
        var paths = doc.RootElement.TryGetProperty("tree", out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray()
                .Where(i => i.TryGetProperty("type", out var t) && t.GetString() == "blob")
                .Select(i => i.TryGetProperty("path", out var p) ? p.GetString() : null)
                .OfType<string>().ToList()
            : [];
        return (tree, paths, null);
    }

    /// <summary>
    /// The charter's proposed skills that have no trainer code yet (get_up, ...), so every app names the same need the
    /// same way instead of get_up in one and fall_recovery in another.
    /// </summary>
    private static string CharterProposalsText(string root)
    {
        try
        {
            var path = FactoryCharter.PathIn(root);
            if (!File.Exists(path) || JsonNode.Parse(File.ReadAllText(path))?["proposals"] is not JsonArray proposals)
                return "";
            var lines = proposals.OfType<JsonObject>()
                .Select(o => (Skill: AppScan.SkillId(o["skill"] is JsonValue s && s.TryGetValue<string>(out var id) ? id : null),
                              Title: o["title"] is JsonValue t && t.TryGetValue<string>(out var title) ? title : ""))
                .Where(p => p.Skill.Length > 0 && BehaviourSkills.Find(p.Skill) is null)
                .Select(p => $"{p.Skill}: {p.Title} (proposed, no code yet)").ToList();
            return lines.Count == 0 ? "" : "\nPROPOSED:\n" + string.Join("\n", lines);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return "";
        }
    }

    /// <summary>The charter's <c>apps</c> list (owner-edited), valid repo names only.</summary>
    private static List<string> CharterApps(string root)
    {
        try
        {
            var path = FactoryCharter.PathIn(root);
            if (!File.Exists(path) || JsonNode.Parse(File.ReadAllText(path))?["apps"] is not JsonArray apps)
                return [];
            return [.. apps.Select(a => a is JsonValue v && v.TryGetValue<string>(out var s) ? s : null)
                .OfType<string>()
                .Where(s => s.Length is > 0 and <= 100 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                .Distinct(StringComparer.Ordinal).Take(MaxApps)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }
}
