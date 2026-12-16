using Microsoft.AspNetCore.Components;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

public partial class FleetHealthSection
{
    /// <summary>The section's anchor on the home page; /global/fleet redirects to it (Program.cs).</summary>
    public const string SectionId = "fleet";

    /// <summary>GLOBAL's threshold for "stale": no commit for this many days.</summary>
    private const int StaleDays = 14;

    private static readonly (string Key, string Label)[] Chips =
    [
        ("all", "All"),
        ("rl", "RL games"),
        ("apps", "Apps & tools"),
        ("alerts", "Needs attention"),
    ];

    private static readonly Dictionary<string, string> TileFilters = new()
    {
        ["ci"] = "CI failing",
        ["dirty"] = "uncommitted",
        ["unpushed"] = "unpushed",
        ["stale"] = "stale",
    };

    /// <summary>The home page's <c>?fleet=</c> value: a chip or tile key; anything else shows every repo.</summary>
    [Parameter] public string? Filter { get; set; }

    private GlobalFleetDto? _fleet;
    private bool _loading = true;
    private string? _error;
    private string _search = "";
    private string _filter = "all";

    private List<Row> _rows = [];
    private List<Row> _visible = [];
    private List<string> _ciFailing = [];
    private int _dirty;
    private int _unpushed;
    private int _stale;

    private sealed record Alert(StatusTone Tone, string Text, int Weight);

    private sealed record Row(GlobalRepoDto Repo, List<Alert> Alerts, string? Ci, bool CiFailing, int Weight);

    private static List<Alert> Alerts(GlobalRepoDto repo)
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

    private static bool IsStale(GlobalGitDto git) => (git.DaysSinceCommit ?? 0) > StaleDays;

    private static Row ToRow(GlobalRepoDto repo)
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

    /// <summary>The four tile counts, shared with the home page's <see cref="FleetGlance"/> so both always agree.</summary>
    public sealed record Tally(IReadOnlyList<string> CiFailing, int Dirty, int Unpushed, int Stale);

    /// <summary>Counts over the git repos of a crawl; CI failing lists repo names in table order (by name).</summary>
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

    private void Index()
    {
        var git = _fleet?.Repos.Where(r => r.Git.IsGit).ToList() ?? [];

        _rows = git.Select(ToRow)
            .OrderByDescending(r => r.CiFailing)
            .ThenByDescending(r => r.Repo.Git.DirtyCount > 0)
            .ThenByDescending(r => r.Weight)
            .ThenBy(r => r.Repo.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var tally = _fleet is null ? new Tally([], 0, 0, 0) : Count(_fleet);
        _ciFailing = [.. tally.CiFailing];
        _dirty = tally.Dirty;
        _unpushed = tally.Unpushed;
        _stale = tally.Stale;
        Refilter();
    }

    /// <summary>The home page URL for a filter, anchored on this section so the page does not jump to the top.</summary>
    public static string FilterHref(string key) =>
        key == "all" ? $"/#{SectionId}" : $"/?fleet={Uri.EscapeDataString(key)}#{SectionId}";

    private string? Current(string key) => _filter == key ? "true" : null;

    private void SetFilter(string key) => Nav.NavigateTo(FilterHref(key), replace: true);

    private void Refilter()
    {
        IEnumerable<Row> rows = _filter switch
        {
            "rl" => _rows.Where(r => r.Repo.IsRl),
            "apps" => _rows.Where(r => !r.Repo.IsRl),
            "alerts" => _rows.Where(r => r.Weight > 0),
            "ci" => _rows.Where(r => r.CiFailing),
            "dirty" => _rows.Where(r => r.Repo.Git.DirtyCount > 0),
            "unpushed" => _rows.Where(r => r.Repo.Git.Ahead > 0),
            "stale" => _rows.Where(r => IsStale(r.Repo.Git)),
            _ => _rows,
        };

        if (!string.IsNullOrWhiteSpace(_search))
        {
            var q = _search.Trim();
            rows = rows.Where(r =>
                r.Repo.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || (r.Repo.Git.Branch ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                || (r.Repo.Git.LastCommitMsg ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                || r.Repo.Kind.Contains(q, StringComparison.OrdinalIgnoreCase)
                || r.Alerts.Any(a => a.Text.Contains(q, StringComparison.OrdinalIgnoreCase)));
        }

        _visible = rows.ToList();
    }

    protected override async Task OnParametersSetAsync()
    {
        var filter = Filter is { } q && (Chips.Any(c => c.Key == q) || TileFilters.ContainsKey(q)) ? q : "all";
        if (filter != _filter)
        {
            _filter = filter;
            if (_fleet is not null)
                Refilter();
        }
        if (_fleet is null && _loading)
            await LoadAsync();
    }

    private async Task LoadAsync()
    {
        _loading = true;
        _error = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            _fleet = await Api.GetGlobalFleetAsync(cts.Token);
            Index();
        }
        catch (Exception ex)
        {
            _error = FriendlyError.Describe(ex);
        }
        finally
        {
            _loading = false;
        }
    }
}
