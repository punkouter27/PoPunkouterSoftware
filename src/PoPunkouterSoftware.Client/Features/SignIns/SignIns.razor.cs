using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>State and loading for the <c>/users</c> roster; markup in SignIns.razor.</summary>
public partial class SignIns
{
    /// <summary>90 is the Application Insights retention; <c>SignInQueryService.MaxWindowDays</c> clamps to it.</summary>
    private static readonly int[] WindowChoices = [7, 30, 90];

    private SignInReport? _report;
    private bool _loading = true;
    private string? _loadError;
    [Microsoft.AspNetCore.Components.SupplyParameterFromQuery(Name = "days")]
    public int? QueryDays { get; set; }

    private int _windowDays = 30;
    private string _personSearch = string.Empty;
    private string? _searchValidationError;
    private bool _showAnonymous;

    private void OnSearchInput(ChangeEventArgs e)
    {
        var next = e.Value?.ToString() ?? string.Empty;
        var result = SearchValidator.Validate(new SignInSearchFilter { Query = next });
        _searchValidationError = result.IsValid ? null : result.Errors[0].ErrorMessage;
        _personSearch = next;
    }

    private void ClearSearch()
    {
        _personSearch = string.Empty;
        _searchValidationError = null;
    }

    private void ToggleAnonymous() => _showAnonymous = !_showAnonymous;

    private static bool IsAnonymous(SignInPerson person) =>
        person.Providers.Count > 0
        && person.Providers.All(p => p.Equals("anonymous", StringComparison.OrdinalIgnoreCase));

    private int AnonymousCount => _report?.People.Count(IsAnonymous) ?? 0;

    // The roster and the feed grow a page at a time.
    private const int PeoplePage = 25;
    private const int EventsPage = 50;
    private int _peopleShown = PeoplePage;
    private int _eventsShown = EventsPage;

    private IReadOnlyList<SignInPerson> FilteredPeople
    {
        get
        {
            if (_report?.People is null)
                return [];

            IEnumerable<SignInPerson> query = _report.People;
            if (!_showAnonymous)
                query = query.Where(p => !IsAnonymous(p));

            if (!string.IsNullOrWhiteSpace(_personSearch))
            {
                query = query.Where(p =>
                    (!string.IsNullOrEmpty(p.DisplayName) && p.DisplayName.Contains(_personSearch, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(p.MaskedEmail) && p.MaskedEmail.Contains(_personSearch, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(p.ClientInfo) && p.ClientInfo.Contains(_personSearch, StringComparison.OrdinalIgnoreCase)) ||
                    p.Apps.Any(a => a.Contains(_personSearch, StringComparison.OrdinalIgnoreCase)));
            }

            return _showAnonymous && string.IsNullOrWhiteSpace(_personSearch)
                ? _report.People
                : query.ToList();
        }
    }

    private IReadOnlyList<SignInEvent> FilteredEvents =>
        _report?.Recent is null ? []
        : _showAnonymous ? _report.Recent
        : _report.Recent.Where(e => !e.Provider.Equals("anonymous", StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>Cost per person only when some app's own group billed something.</summary>
    private bool ShowCost => _report?.Apps.Any(a => a.CostPerPerson is > 0) == true;

    /// <summary>Bar width under each app name: its reach as a share of the widest app's.</summary>
    private int ReachPercent(SignInAppReach app)
    {
        var max = _report?.Apps.Max(a => (int?)a.People) ?? 0;
        return max == 0 ? 0 : (int)Math.Round(app.People * 100d / max);
    }

    /// <summary>The window a visitor last picked, remembered in this browser.</summary>
    private const string WindowKey = "popunkoutersoftware:signin-days";

    protected override async Task OnInitializedAsync()
    {
        if (QueryDays.HasValue && WindowChoices.Contains(QueryDays.Value))
        {
            _windowDays = QueryDays.Value;
        }
        else
        {
            if (int.TryParse(await Storage.GetStringAsync(WindowKey), out var saved)
                && WindowChoices.Contains(saved))
                _windowDays = saved;
        }

        await LoadAsync();
    }

    private async Task SetWindowAsync(int days)
    {
        if (days == _windowDays || _loading)
            return;

        _windowDays = days;
        NavManager.NavigateTo($"/users?days={days}", replace: true);
        await Storage.SetStringAsync(WindowKey, days.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (_loading && _report is not null)
            return;

        _loading = true;
        _loadError = null;
        StateHasChanged();

        try
        {
            // The server caps the query at 20 s, so anything past 30 s is the network.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            var loaded = await Api.GetSignInsAsync(_windowDays, cts.Token);

            // Replace, never mutate: the ShouldRender guards compare list identity.
            if (loaded is not null)
            {
                _report = loaded;
            }
        }
        catch (Exception ex)
        {
            // _report is left alone: the banner shows above the last result.
            _loadError = ex.Message;
        }
        finally
        {
            _loading = false;
            StateHasChanged();
        }
    }
}
