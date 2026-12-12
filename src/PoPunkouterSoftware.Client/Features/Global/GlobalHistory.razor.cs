using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.JSInterop;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

public partial class GlobalHistory
{
    private static readonly CultureInfo Usd = CultureInfo.GetCultureInfo("en-US");
    private const int CardPage = 30;

    private static readonly (int Days, string Label)[] RangeChoices = [(7, "7 days"), (30, "30 days"), (90, "90 days"), (0, "All time")];

    private static readonly List<Choice> KindChoices =
        [new("", "All types"), .. HistoryKinds.All.Select(k => new Choice(k, HistoryKinds.Label(k)))];

    private static readonly List<Choice> OutcomeChoices =
        [new("", "Any outcome"), .. HistoryOutcomes.All.Select(o => new Choice(o, HistoryOutcomes.Label(o)))];

    private static readonly List<Choice> TargetChoices =
        [new("", "Anywhere"), new(TrainingTargets.Cloud, "Google Cloud"), new(TrainingTargets.Laptop, "Laptop")];

    /// <summary>One grid row: the entry plus the flat, sortable values its columns bind to.</summary>
    private sealed class Row(UniteHistoryEntryDto entry)
    {
        public UniteHistoryEntryDto Entry { get; } = entry;
        public DateTimeOffset At { get; } = entry.At;
        public string Type { get; } = HistoryKinds.Label(entry.Kind);
        public string Action { get; } = entry.Action;
        public string Behaviour { get; } = entry.BehaviourTitle ?? entry.BehaviourId ?? "—";
        public bool HasBehaviour => Entry.BehaviourTitle is not null || Entry.BehaviourId is not null;
        public string Model { get; } = entry.Creature ?? "";
        public string Where { get; } = entry.Target switch
        {
            TrainingTargets.Cloud => "Cloud",
            TrainingTargets.Laptop => "Laptop",
            _ => "",
        };
        public string Outcome { get; } = HistoryOutcomes.Label(entry.Outcome);
        public double? Hours { get; } = entry.Hours;
        public long? Steps { get; } = entry.EnvSteps;
        public double? Cost { get; } = entry.CostUsd;

        public string Haystack { get; } = string.Join(' ', new[] { entry.Action, entry.BehaviourTitle, entry.BehaviourId, entry.Creature,
            entry.Skill, entry.RunId, HistoryKinds.Label(entry.Kind) }.Concat(entry.Details)).ToLowerInvariant();
    }

    private UniteHistoryDto? _data;
    private bool _loading = true;
    private string? _error;
    private int _days = 30;
    private bool _live;

    private string _search = "";
    private string _kind = "";
    private string _outcome = "";
    private string _target = "";
    private string _model = "";
    private int _cardCount = CardPage;

    private List<Row> _rows = [];
    private List<Row> _visible = [];
    private List<Choice> _modelChoices = [new("", "Any model")];

    private AppDrawer? _drawer;
    private Row? _selected;

    private HubConnection? _hub;
    private CancellationTokenSource? _reloadDebounce;
    private bool _disposed;

    protected override async Task OnInitializedAsync()
    {
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(Nav.Uri).Query);
        if (int.TryParse(query["days"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var days)
            && RangeChoices.Any(r => r.Days == days))
            _days = days;
        await LoadAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender && OperatingSystem.IsBrowser())
            await StartSignalRAsync();
    }

    private async Task LoadAsync()
    {
        _loading = true;
        _error = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            _data = await Api.GetHistoryAsync(_days, cts.Token);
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

    private void Index()
    {
        _rows = _data is null ? [] : [.. _data.Entries.Select(e => new Row(e))];
        _modelChoices =
        [
            new("", "Any model"),
            .. _rows.Select(r => r.Model).Where(m => m.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .Select(m => new Choice(m, m)),
        ];
        if (_model.Length > 0 && _modelChoices.All(c => c.Value != _model))
            _model = "";
        Refilter();
    }

    private void Refilter()
    {
        var needle = _search.Trim().ToLowerInvariant();
        _visible = [.. _rows.Where(r =>
            (_kind.Length == 0 || r.Entry.Kind == _kind)
            && (_outcome.Length == 0 || r.Entry.Outcome == _outcome)
            && (_target.Length == 0 || r.Entry.Target == _target)
            && (_model.Length == 0 || r.Model == _model)
            && (needle.Length == 0 || r.Haystack.Contains(needle, StringComparison.Ordinal)))];
        _cardCount = CardPage;
    }

    private async Task SetRangeAsync(int days)
    {
        if (_days == days)
            return;
        _days = days;
        Nav.NavigateTo(Nav.GetUriWithQueryParameter("days", days == 30 ? null : days), replace: true);
        await LoadAsync();
    }

    private async Task OpenAsync(Row row)
    {
        _selected = row;
        StateHasChanged();
        if (_drawer is not null)
            await _drawer.OpenAsync();
    }

    private async Task DownloadCsvAsync()
    {
        var csv = UniteHistoryCsv.Build(_visible.Select(r => r.Entry));
        var name = $"unite-history-{DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.csv";
        try
        {
            await JS.InvokeVoidAsync("downloadTextFile", name, csv, "text/csv;charset=utf-8");
        }
        catch (JSException)
        {
            // The helper is in js/helpers.js, loaded by the host page.
        }
    }

    private async Task StartSignalRAsync()
    {
        try
        {
            _hub = new HubConnectionBuilder()
                .WithUrl(Nav.ToAbsoluteUri("/hubs/refresh"))
                .WithAutomaticReconnect()
                .Build();
            _hub.On<object>("HistoryUpdated", _ => ReloadSoon());
            _hub.On<object>("TrainingUpdated", _ => ReloadSoon());
            _hub.Reconnected += _ => InvokeAsync(() => { _live = true; StateHasChanged(); });
            _hub.Reconnecting += _ => InvokeAsync(() => { _live = false; StateHasChanged(); });
            await _hub.StartAsync();
            _live = true;
            StateHasChanged();
        }
        catch (Exception)
        {
            // Non-fatal: Refresh still works.
        }
    }

    private Task ReloadSoon()
    {
        _reloadDebounce?.Cancel();
        _reloadDebounce?.Dispose();
        var cts = _reloadDebounce = new CancellationTokenSource();
        _ = Task.Delay(TimeSpan.FromSeconds(2), cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled || _disposed)
                return Task.CompletedTask;
            return InvokeAsync(async () =>
            {
                await LoadAsync();
                StateHasChanged();
            });
        }, TaskScheduler.Default);
        return Task.CompletedTask;
    }

    private static string Plural(int n) => n == 1 ? "" : "s";

    private static string Hours(double h) => h switch
    {
        < 1 => $"{Math.Max(1, Math.Round(h * 60)):N0} min",
        < 48 => $"{h.ToString("0.#", CultureInfo.InvariantCulture)} h",
        _ => $"{(h / 24).ToString("0.#", CultureInfo.InvariantCulture)} days",
    };

    private static string Steps(long n) => n switch
    {
        >= 1_000_000_000 => (n / 1e9).ToString("0.#", CultureInfo.InvariantCulture) + "B",
        >= 1_000_000 => (n / 1e6).ToString("0.#", CultureInfo.InvariantCulture) + "M",
        >= 1_000 => (n / 1e3).ToString("0.#", CultureInfo.InvariantCulture) + "k",
        _ => n.ToString(CultureInfo.InvariantCulture),
    };

    private static string StepsAxis(object value) =>
        Convert.ToDouble(value, CultureInfo.InvariantCulture) is var v && v >= 1000 ? $"{v / 1000:0.#}k" : $"{value:N0}";

    private static string AxisFormat(string bucket) => bucket == "month" ? "{0:MMM yyyy}" : "{0:MMM d}";

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        if (sorted.Count == 0)
            return 0;
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

    private static StatusTone? SuccessTone(double? rate) => rate switch
    {
        null => null,
        >= 0.7 => StatusTone.Good,
        >= 0.4 => StatusTone.Warn,
        _ => StatusTone.Bad,
    };

    private static StatusTone OutcomeTone(string outcome) => outcome switch
    {
        HistoryOutcomes.Ok => StatusTone.Good,
        HistoryOutcomes.Running => StatusTone.Info,
        HistoryOutcomes.Stopped => StatusTone.Warn,
        HistoryOutcomes.Failed => StatusTone.Bad,
        _ => StatusTone.Info,
    };

    private static string? HomeLink(UniteHistoryEntryDto e)
    {
        if (e.BehaviourId is { Length: > 0 } bid)
        {
            var model = e.Creature is { Length: > 0 } c ? $"model={Uri.EscapeDataString(c)}&" : "";
            return $"/global/home?{model}behaviour={Uri.EscapeDataString(bid)}";
        }
        return e.Kind == HistoryKinds.Model && e.Creature is { Length: > 0 } m && e.Outcome == HistoryOutcomes.Ok
            ? $"/global/home?model={Uri.EscapeDataString(m)}"
            : null;
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _reloadDebounce?.Cancel();
        _reloadDebounce?.Dispose();
        if (_hub is not null)
        {
            try
            {
                await _hub.DisposeAsync();
            }
            catch (Exception)
            {
                // Already closed.
            }
        }
        GC.SuppressFinalize(this);
    }
}
