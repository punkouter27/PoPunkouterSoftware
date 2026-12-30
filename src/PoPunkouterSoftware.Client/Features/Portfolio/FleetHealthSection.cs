using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>
/// Pure Fleet health projection and unified home-grid row builder: merges Web apps, RL training games, and (when
/// signed in) owner-only Fleet git/CI status into one single table on <c>/</c>.
/// </summary>
public static class FleetHealthSection
{
    /// <summary>The filter bar's anchor on the home page; /global/fleet redirects to it (Program.cs).</summary>
    public const string SectionId = "fleet";

    /// <summary>GLOBAL's threshold for "stale": no commit for this many days.</summary>
    public const int StaleDays = 14;

    public static readonly (string Key, string Label)[] PublicChips =
    [
        ("all", "All"),
        ("apps", "Web apps"),
        ("rl", "RL games"),
        ("ai", "AI-powered"),
    ];

    public static readonly (string Key, string Label)[] Chips =
    [
        ("all", "All"),
        ("apps", "Web apps"),
        ("rl", "RL games"),
        ("ai", "AI-powered"),
        ("alerts", "Needs attention"),
    ];

    public static readonly Dictionary<string, string> TileFilters = new()
    {
        ["ci"] = "CI failing",
        ["dirty"] = "uncommitted",
        ["unpushed"] = "unpushed",
        ["stale"] = "stale",
    };

    public sealed record Alert(StatusTone Tone, string Text, int Weight);

    public sealed record Row(GlobalRepoDto Repo, List<Alert> Alerts, string? Ci, bool CiFailing, int Weight);

    /// <summary>The four tile counts, shared with <see cref="FleetGlance"/> so both always agree.</summary>
    public sealed record Tally(IReadOnlyList<string> CiFailing, int Dirty, int Unpushed, int Stale);

    /// <summary>One row in the unified Home table: a portfolio app, optionally enriched with owner-only Fleet status, or a workspace-only git repo.</summary>
    public sealed record UnifiedAppRow(string Key, string Name, PortfolioApp? App, Row? Fleet)
    {
        public bool IsRl => App?.Category == PortfolioApp.RlTraining || Fleet?.Repo.IsRl == true;
        public string? Url => !string.IsNullOrWhiteSpace(App?.Url) ? App.Url : Fleet?.Repo.Docs.LiveUrl;
        public string? SourceUrl => App?.SourceUrl;
        public string? PlayStoreUrl => App?.PlayStoreUrl;
        public string? Description => App?.Description;
        public string CategoryBadge => App is not null
            ? (IsRl ? "RL game" : "Web app")
            : (Fleet is not null ? GlobalFormat.KindLabel(Fleet.Repo.Kind) : "App");
    }

    public static bool IsStale(GlobalGitDto git) => (git.DaysSinceCommit ?? 0) > StaleDays;

    public static List<Alert> Alerts(GlobalRepoDto repo)
    {
        var git = repo.Git;
        var alerts = new List<Alert>();
        if (string.IsNullOrEmpty(git.Remote))
            alerts.Add(new(StatusTone.Warn, "no upstream", 1));
        if (git.Ahead > 0)
            alerts.Add(new(StatusTone.Warn, $"{git.Ahead} unpushed", 1));
        if (git.Behind > 0)
            alerts.Add(new(StatusTone.Info, $"{git.Behind} behind remote", 0));
        if (repo.Ci.Workflows.Count == 0)
            alerts.Add(new(StatusTone.Warn, "no CI workflow", 1));
        if (repo.Docs.Tests.Count == 0)
            alerts.Add(new(StatusTone.Warn, "no tests", 1));
        if (IsStale(git))
            alerts.Add(new(StatusTone.Info, $"stale {(int)git.DaysSinceCommit!.Value}d", 0));
        return alerts;
    }

    public static Row ToRow(GlobalRepoDto repo)
    {
        var alerts = Alerts(repo);
        var ci = repo.Ci.LatestRun is { } run ? run.Conclusion ?? run.Status : null;
        var failing = GlobalFormat.CiFailing(ci);
        var weight = alerts.Sum(a => a.Weight)
            + (failing ? 3 : 0)
            + (string.Equals(ci, "cancelled", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            + (repo.Git.DirtyCount > 0 ? 1 : 0);
        return new Row(repo, alerts, ci, failing, weight);
    }

    /// <summary>Counts over the git repos of a crawl; CI failing lists repo names in alphabetical order.</summary>
    public static Tally Count(GlobalFleetDto fleet)
    {
        var git = fleet.Repos.Where(r => r.Git.IsGit).ToList();
        var ciFailing = git
            .Where(r => GlobalFormat.CiFailing(r.Ci.LatestRun is { } run ? run.Conclusion ?? run.Status : null))
            .Select(r => r.Name)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new Tally(ciFailing,
            git.Count(r => r.Git.DirtyCount > 0),
            git.Count(r => r.Git.Ahead > 0),
            git.Count(r => IsStale(r.Git)));
    }

    /// <summary>The home page URL for a fleet filter, anchored on the filter bar.</summary>
    public static string FilterHref(string key) =>
        key == "all" ? $"/#{SectionId}" : $"/?fleet={Uri.EscapeDataString(key)}#{SectionId}";

    /// <summary>
    /// Merges all portfolio apps (Web apps + RL games) with optional owner-only Fleet git repos into one list.
    /// Public visitors pass <paramref name="fleet"/> as null and receive portfolio apps only.
    /// </summary>
    public static List<UnifiedAppRow> BuildUnifiedRows(IReadOnlyList<PortfolioApp> apps, GlobalFleetDto? fleet)
    {
        var fleetByName = new Dictionary<string, Row>(StringComparer.OrdinalIgnoreCase);
        if (fleet is not null)
        {
            foreach (var repo in fleet.Repos.Where(r => r.Git.IsGit))
                fleetByName[repo.Name] = ToRow(repo);
        }

        var matchedRepos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<UnifiedAppRow>(apps.Count + fleetByName.Count);

        foreach (var app in apps)
        {
            Row? match = null;
            foreach (var candidate in RepoCandidates(app))
            {
                if (fleetByName.TryGetValue(candidate, out match))
                {
                    matchedRepos.Add(match.Repo.Name);
                    break;
                }
            }
            rows.Add(new UnifiedAppRow(app.Id, app.Name, app, match));
        }

        foreach (var kv in fleetByName)
        {
            if (matchedRepos.Contains(kv.Key))
                continue;
            rows.Add(new UnifiedAppRow($"repo:{kv.Key}", kv.Key, null, kv.Value));
        }

        return fleet is not null
            ? rows
                .OrderByDescending(r => r.Fleet?.CiFailing == true)
                .ThenByDescending(r => (r.Fleet?.Repo.Git.DirtyCount ?? 0) > 0)
                .ThenByDescending(r => r.Fleet?.Weight ?? 0)
                .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .ToList()
            : rows
                .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
    }

    public static List<UnifiedAppRow> FilterRows(IReadOnlyList<UnifiedAppRow> rows, string filter, string? search)
    {
        IEnumerable<UnifiedAppRow> filtered = filter switch
        {
            "rl" => rows.Where(r => r.IsRl),
            "apps" => rows.Where(r => !r.IsRl),
            "ai" => rows.Where(r => r.App is { Stack: { } s } && (s.AiServices.Count > 0 || !string.IsNullOrWhiteSpace(s.Ai))),
            "alerts" => rows.Where(r => r.Fleet is { Weight: > 0 }),
            "ci" => rows.Where(r => r.Fleet is { CiFailing: true }),
            "dirty" => rows.Where(r => r.Fleet is { Repo.Git.DirtyCount: > 0 }),
            "unpushed" => rows.Where(r => r.Fleet is { Repo.Git.Ahead: > 0 }),
            "stale" => rows.Where(r => r.Fleet is not null && IsStale(r.Fleet.Repo.Git)),
            _ => rows,
        };

        if (!string.IsNullOrWhiteSpace(search))
        {
            var q = search.Trim();
            filtered = filtered.Where(r =>
                r.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || (r.Description ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                || MatchesStack(r.App?.Stack, q)
                || (r.Fleet?.Repo.Git.Branch ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                || (r.Fleet?.Repo.Git.LastCommitMsg ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                || (r.Fleet?.Repo.Kind ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                || (r.Fleet?.Alerts.Any(a => a.Text.Contains(q, StringComparison.OrdinalIgnoreCase)) == true));
        }

        return filtered.ToList();
    }

    private static bool MatchesStack(AppStack? s, string q)
    {
        if (s is null)
            return false;
        return (s.Frontend?.Contains(q, StringComparison.OrdinalIgnoreCase) == true)
            || (s.Backend?.Contains(q, StringComparison.OrdinalIgnoreCase) == true)
            || (s.Realtime?.Contains(q, StringComparison.OrdinalIgnoreCase) == true)
            || (s.Physics?.Contains(q, StringComparison.OrdinalIgnoreCase) == true)
            || (s.Training?.Contains(q, StringComparison.OrdinalIgnoreCase) == true)
            || (s.Data?.Contains(q, StringComparison.OrdinalIgnoreCase) == true)
            || (s.Extras?.Contains(q, StringComparison.OrdinalIgnoreCase) == true)
            || (s.Ai?.Contains(q, StringComparison.OrdinalIgnoreCase) == true)
            || (s.SignIn?.Contains(q, StringComparison.OrdinalIgnoreCase) == true)
            || s.AiServices.Any(a => a.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || a.Cloud.Contains(q, StringComparison.OrdinalIgnoreCase)
                || a.Use.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> RepoCandidates(PortfolioApp app)
    {
        if (!string.IsNullOrWhiteSpace(app.GithubRepo))
        {
            var slash = app.GithubRepo.LastIndexOf('/');
            yield return slash >= 0 ? app.GithubRepo[(slash + 1)..] : app.GithubRepo;
        }
        if (!string.IsNullOrWhiteSpace(app.Name))
            yield return app.Name;
        if (!string.IsNullOrWhiteSpace(app.Id))
            yield return app.Id;
    }
}
