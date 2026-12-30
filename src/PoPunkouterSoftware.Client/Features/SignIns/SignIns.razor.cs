using Microsoft.AspNetCore.Components;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>State and loading for <c>/users</c>: Past 10 most recent users and Top 10 users by sign-ins.</summary>
public partial class SignIns
{
    private const int GridLimit = 10;

    /// <summary>90 is the Application Insights retention; <c>SignInQueryService.MaxWindowDays</c> clamps to it.</summary>
    private static readonly int[] WindowChoices = [7, 30, 90];

    private SignInReport? _report;
    private bool _loading = true;
    private string? _loadError;
    [SupplyParameterFromQuery(Name = "days")]
    public int? QueryDays { get; set; }

    private int _windowDays = 30;
    private string _personSearch = string.Empty;
    private string? _searchValidationError;
    private bool _showAnonymous;
    private bool _showAllPeople;

    private void ToggleShowAll() => _showAllPeople = !_showAllPeople;

    private void FilterByApp(string? appName)
    {
        if (string.IsNullOrWhiteSpace(appName))
            return;
        _personSearch = string.Equals(_personSearch, appName, StringComparison.OrdinalIgnoreCase) ? string.Empty : appName;
        _searchValidationError = null;
    }

    private int TotalMatchingPeople => FilteredPeople.Count();

    private List<OpsMetricPoint> DailyTrendPoints =>
        _report?.Recent is { Count: > 0 } recent
            ? recent
                .GroupBy(e => e.Timestamp.Date)
                .OrderBy(g => g.Key)
                .Select(g => new OpsMetricPoint(g.Key.ToString("MMM d", System.Globalization.CultureInfo.InvariantCulture), g.Count()))
                .ToList()
            : [];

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

    private IEnumerable<SignInPerson> FilteredPeople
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

            return query;
        }
    }

    private List<SignInPerson> RecentPeople =>
        (_showAllPeople
            ? FilteredPeople.OrderByDescending(p => p.LastSeen)
            : FilteredPeople.OrderByDescending(p => p.LastSeen).Take(GridLimit))
        .ToList();

    private List<SignInPerson> TopPeople =>
        (_showAllPeople
            ? FilteredPeople.OrderByDescending(p => p.SignIns).ThenByDescending(p => p.LastSeen)
            : FilteredPeople.OrderByDescending(p => p.SignIns).ThenByDescending(p => p.LastSeen).Take(GridLimit))
        .ToList();

    private static string SubtitleOf(SignInPerson person) =>
        person.MaskedEmail == "(unknown)" && !string.IsNullOrWhiteSpace(person.ClientInfo)
            ? person.ClientInfo
            : person.MaskedEmail;

    private static RenderFragment BreakAtSign(string text) => builder =>
    {
        var at = text.IndexOf('@');
        if (at <= 0)
        {
            builder.AddContent(0, text);
            return;
        }
        builder.AddContent(1, text[..at]);
        builder.AddMarkupContent(2, "<wbr>");
        builder.AddContent(3, text[at..]);
    };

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
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var loaded = await Api.GetSignInsAsync(_windowDays, cts.Token);
            if (loaded is not null)
                _report = loaded;
        }
        catch (Exception ex)
        {
            _loadError = FriendlyError.Describe(ex);
        }
        finally
        {
            _loading = false;
            StateHasChanged();
        }
    }
}
