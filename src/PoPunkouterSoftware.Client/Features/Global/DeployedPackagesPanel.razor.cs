using System.Globalization;
using Microsoft.AspNetCore.Components;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

public partial class DeployedPackagesPanel
{
    private DeployedPackagesDto? _data;
    private bool _loading = true;
    private string? _error;
    private string? _search;
    private bool _problemsOnly;

    /// <summary>Raised once the first load ended (well or not), so the page can scroll to a section.</summary>
    [Parameter] public EventCallback OnLoaded { get; set; }

    protected override async Task OnInitializedAsync()
    {
        await LoadAsync();
        await OnLoaded.InvokeAsync();
    }

    private async Task LoadAsync()
    {
        _loading = true;
        _error = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            _data = await Api.GetDeployedPackagesAsync(cts.Token);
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

    private bool Matches(DeployedAppDto app, DeployedPackageDto p)
    {
        if (_problemsOnly && p.Problems.Count == 0)
            return false;
        if (string.IsNullOrWhiteSpace(_search))
            return true;
        var q = _search.Trim();
        return Contains(p.Name, q) || Contains(p.Creature, q) || Contains(p.Skill, q) || Contains(p.Tier, q)
            || Contains(p.StoreName, q) || Contains(app.Repo, q);
    }

    private IEnumerable<DeployedPackageDto> Visible(DeployedAppDto app) => app.Packages.Where(p => Matches(app, p));

    private bool AppVisible(DeployedAppDto app, List<DeployedPackageDto> visible)
    {
        if (visible.Count > 0)
            return true;
        var searching = !string.IsNullOrWhiteSpace(_search);
        if (_problemsOnly)
            return app.Problems.Count > 0 && (!searching || Contains(app.Repo, _search!.Trim()));
        return !searching || Contains(app.Repo, _search!.Trim());
    }

    private static bool Contains(string? text, string q) => text?.Contains(q, StringComparison.OrdinalIgnoreCase) == true;

    private static string Short(string? sha) => sha is { Length: > 12 } ? sha[..12] : sha ?? "—";

    private static string Steps(long steps) => steps >= 1_000_000
        ? (steps / 1_000_000d).ToString("0.#", CultureInfo.InvariantCulture) + "M"
        : steps >= 1_000 ? (steps / 1_000d).ToString("0.#", CultureInfo.InvariantCulture) + "k" : steps.ToString(CultureInfo.InvariantCulture);

    private static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture) + " GB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.0", CultureInfo.InvariantCulture) + " MB",
        >= 1L << 10 => (bytes / (double)(1L << 10)).ToString("0", CultureInfo.InvariantCulture) + " KB",
        _ => bytes.ToString(CultureInfo.InvariantCulture) + " B",
    };
}
