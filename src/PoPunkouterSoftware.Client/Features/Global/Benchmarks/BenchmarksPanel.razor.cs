using System.Globalization;
using PoPunkouterSoftware.Shared;
using Radzen;
using Radzen.Blazor;

namespace PoPunkouterSoftware.Client;

public partial class BenchmarksPanel
{
    private sealed record ModelOption(string Id, string Label);
    private sealed record BehaviourOption(string Key, string BehaviourId, string Title, string Skill, string Label);
    private sealed record DurationOption(int Seconds, string Label);
    private sealed record CompareGroupOption(string Key, string Label, int MethodCount);
    private sealed record BackendBenchmarkRow(
        ComputeBackendStatusDto Backend,
        BenchmarkResultDto? Latest,
        bool IsFastestMeasured,
        string? SpeedupText,
        double BarPercent,
        List<BenchmarkResultDto> History);
    private sealed record ConsolidatedBoard(
        string ActiveKey,
        string ScopeLabel,
        List<BackendBenchmarkRow> Rows,
        List<CompareGroupOption> Groups);

    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");
    private static readonly DurationOption[] DurationOptions =
    [
        new(30, "30 sec (fast)"),
        new(60, "60 sec (default)"),
        new(120, "120 sec (steady)"),
    ];
    private static readonly (string Skill, string Title)[] DefaultSkills =
    [
        ("stand", "Stand"),
        ("walk", "Walk"),
        ("walk_slow", "Walk slowly"),
        ("hold_centre", "Stay balanced when pushed"),
        ("arm_wave", "Arm wave"),
        ("footwork", "Footwork"),
        ("crawl_patrol", "Crawl patrol"),
    ];

    private BenchmarkSuiteDto? _suite;
    private UniteInventoryDto? _inventory;
    private RadzenDataGrid<BackendBenchmarkRow>? _grid;
    private ConsolidatedBoard _board = new("", "", [], []);
    private bool _loading = true;
    private bool _submitting;
    private bool _confirmClear;
    private string? _error;

    private List<ModelOption> _modelOptions = [];
    private List<BehaviourOption> _behaviourOptions = [];
    private string _selectedModelId = "unitree_r1_a5";
    private string _selectedBehaviourKey = "";
    private string? _selectedCompareKey;
    private int _durationSeconds = 60;
    private readonly HashSet<string> _selectedMethods = new(StringComparer.OrdinalIgnoreCase);
    private bool _methodsInitialized;

    private PeriodicTimer? _timer;
    private CancellationTokenSource? _cts;

    protected override async Task OnInitializedAsync()
    {
        await LoadAsync(forceProbe: false);
        if (!OperatingSystem.IsBrowser())
            return;
        _cts = new CancellationTokenSource();
        _timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        _ = PollWhileRunningAsync(_timer, _cts.Token);
    }

    private async Task PollWhileRunningAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (_suite?.Running != true && _suite?.QueuedForPc != true)
                    continue;
                await InvokeAsync(async () =>
                {
                    await RefreshSuiteOnlyAsync(ct);
                    StateHasChanged();
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task RefreshSuiteOnlyAsync(CancellationToken ct)
    {
        try
        {
            var fresh = await Api.GetBenchmarksAsync(refresh: false, ct);
            if (fresh is not null)
            {
                _suite = fresh;
                RefreshBoard();
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested) { }
    }

    private async Task LoadAsync(bool forceProbe)
    {
        _loading = true;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var (suite, err) = await LoadBenchmarksQuietlyAsync(forceProbe, cts.Token);
            if (suite is not null)
            {
                _suite = suite;
                _error = null;
                if (!_methodsInitialized)
                {
                    _methodsInitialized = true;
                    foreach (var b in suite.Backends.Where(x => x.Available))
                        _selectedMethods.Add(b.Id);
                    if (_selectedMethods.Count == 0 && suite.Backends.Count > 0)
                        _selectedMethods.Add(suite.Backends[0].Id);
                }
            }
            else
            {
                _error = err;
            }
            RebuildOptions();
            RefreshBoard();
        }
        finally
        {
            _loading = false;
        }

        StateHasChanged();
        _ = LoadInventoryBackgroundAsync();
    }

    private async Task LoadInventoryBackgroundAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var inv = await LoadInventoryQuietlyAsync(cts.Token);
            if (inv is not null)
            {
                _inventory = inv;
                RebuildOptions();
                await InvokeAsync(StateHasChanged);
            }
        }
        catch (OperationCanceledException)
        {
            // Background inventory refresh timed out; page remains usable with existing inventory.
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Background inventory load failed: {ex.Message}");
        }
    }

    private async Task<(BenchmarkSuiteDto? Suite, string? Error)> LoadBenchmarksQuietlyAsync(bool forceProbe, CancellationToken ct)
    {
        try
        {
            return (await Api.GetBenchmarksAsync(forceProbe, ct), null);
        }
        catch (Exception ex)
        {
            return (null, FriendlyError.Describe(ex));
        }
    }

    private async Task<UniteInventoryDto?> LoadInventoryQuietlyAsync(CancellationToken ct)
    {
        try
        {
            return await Api.GetGlobalInventoryAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return _inventory;
        }
    }

    private void RebuildOptions()
    {
        var models = new List<ModelOption>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (_inventory is not null)
        {
            foreach (var item in _inventory.Items.Where(i => i.Category == UniteInventoryCategories.Model))
            {
                var id = item.ModelId ?? item.Id;
                if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
                    continue;
                models.Add(new ModelOption(id, $"{item.Name} ({id})"));
            }
        }

        if (models.Count == 0)
            models.Add(new ModelOption("unitree_r1_a5", "Unitree R1 (unitree_r1_a5)"));

        _modelOptions = models;
        if (!_modelOptions.Any(m => string.Equals(m.Id, _selectedModelId, StringComparison.OrdinalIgnoreCase)))
            _selectedModelId = _modelOptions[0].Id;

        RebuildBehavioursForSelectedModel();
    }

    private void OnModelChanged(object? value)
    {
        if (value is string id && !string.IsNullOrWhiteSpace(id))
            _selectedModelId = id;
        RebuildBehavioursForSelectedModel();
        RefreshBoard();
    }

    private void RebuildBehavioursForSelectedModel()
    {
        var list = new List<BehaviourOption>();
        var seenSkills = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (_inventory is not null)
        {
            foreach (var beh in _inventory.Items.Where(i =>
                i.Category == UniteInventoryCategories.Behaviour
                && string.Equals(i.ModelId, _selectedModelId, StringComparison.OrdinalIgnoreCase)))
            {
                var skill = !string.IsNullOrWhiteSpace(beh.Skill)
                    ? beh.Skill
                    : ExtractSkill(beh.Details) ?? beh.Name.ToLowerInvariant().Replace(' ', '_');
                var bid = beh.BehaviourId ?? beh.Id;
                var key = $"beh:{bid}";
                list.Add(new BehaviourOption(key, bid, beh.Name, skill, $"{beh.Name} ({skill})"));
                seenSkills.Add(skill);
            }
        }

        foreach (var (skill, title) in DefaultSkills)
        {
            if (seenSkills.Contains(skill))
                continue;
            list.Add(new BehaviourOption($"skill:{skill}", $"{_selectedModelId}_{skill}", title, skill, $"{title} ({skill})"));
        }

        _behaviourOptions = list;
        if (!_behaviourOptions.Any(b => string.Equals(b.Key, _selectedBehaviourKey, StringComparison.Ordinal)))
            _selectedBehaviourKey = _behaviourOptions.FirstOrDefault()?.Key ?? "";
    }

    private static string? ExtractSkill(string? details)
    {
        if (string.IsNullOrWhiteSpace(details))
            return null;
        var token = details.Split(['·', ' ', ','], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return string.IsNullOrWhiteSpace(token) ? null : token.Trim();
    }

    private void ToggleMethod(string id, bool selected)
    {
        if (selected)
            _selectedMethods.Add(id);
        else
            _selectedMethods.Remove(id);
    }

    private async Task RunBenchmarkAsync()
    {
        var chosen = _behaviourOptions.FirstOrDefault(b => string.Equals(b.Key, _selectedBehaviourKey, StringComparison.Ordinal));
        if (chosen is null || _selectedMethods.Count == 0)
            return;

        _submitting = true;
        try
        {
            var req = new BenchmarkRunRequest
            {
                ModelId = _selectedModelId,
                BehaviourId = chosen.BehaviourId,
                BehaviourTitle = chosen.Title,
                Skill = chosen.Skill,
                Methods = [.. _selectedMethods],
                DurationSeconds = _durationSeconds,
            };
            var (suite, problem) = await Api.RunBenchmarksAsync(req, _cts?.Token ?? default);
            if (suite is null)
            {
                Notifications.Notify(NotificationSeverity.Error, "Benchmark could not start", problem ?? "Try again.", 8000);
                return;
            }
            _suite = suite;
            RefreshBoard();
            if (suite.QueuedForPc)
            {
                Notifications.Notify(NotificationSeverity.Info, "Benchmark queued for PC",
                    $"Queued {req.Methods.Count} method(s) on {req.ModelId} · {req.BehaviourTitle} ({req.DurationSeconds}s each). Your PC's Software Factory will run the probes and sync results here.", 7000);
            }
            else
            {
                Notifications.Notify(NotificationSeverity.Info, "Benchmark started",
                    $"Probing {req.Methods.Count} method(s) on {req.ModelId} · {req.BehaviourTitle} ({req.DurationSeconds}s each).", 6000);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            Notifications.Notify(NotificationSeverity.Error, "Benchmark could not start", ex.Message, 8000);
        }
        finally
        {
            _submitting = false;
        }
    }

    private async Task DeleteResultAsync(string id)
    {
        _submitting = true;
        try
        {
            var (suite, problem) = await Api.DeleteBenchmarkAsync(id, _cts?.Token ?? default);
            if (suite is not null)
            {
                _suite = suite;
                RefreshBoard();
            }
            else
                Notifications.Notify(NotificationSeverity.Error, "Could not delete result", problem ?? "Try again.", 6000);
        }
        finally
        {
            _submitting = false;
        }
    }

    private async Task ClearHistoryAsync()
    {
        _confirmClear = false;
        _submitting = true;
        try
        {
            var (suite, problem) = await Api.ClearBenchmarksAsync(_cts?.Token ?? default);
            if (suite is not null)
            {
                _suite = suite;
                RefreshBoard();
                Notifications.Notify(NotificationSeverity.Success, "Benchmark history cleared", "All saved probe results were removed.", 5000);
            }
            else
            {
                Notifications.Notify(NotificationSeverity.Error, "Could not clear history", problem ?? "Try again.", 6000);
            }
        }
        finally
        {
            _submitting = false;
        }
    }

    private void SelectCompareGroup(string key)
    {
        _selectedCompareKey = key;
        RefreshBoard();
    }

    private void RefreshBoard() => _board = _suite is { } suite
        ? BuildConsolidatedBoard(suite)
        : new ConsolidatedBoard("", "", [], []);

    private static void OnBackendRowRender(RowRenderEventArgs<BackendBenchmarkRow> args)
    {
        if (args.Data is null)
            return;
        args.Expandable = args.Data.History.Count > 0;
        var classes = new List<string>(2);
        if (args.Data.IsFastestMeasured)
            classes.Add("is-fastest-row");
        if (!args.Data.Backend.Available)
            classes.Add("is-unavailable-row");
        if (classes.Count > 0)
            args.Attributes["class"] = string.Join(' ', classes);
    }

    private async Task OnBackendRowClickAsync(DataGridRowMouseEventArgs<BackendBenchmarkRow> args)
    {
        if (args.Data is { History.Count: > 0 } row && _grid is not null)
            await _grid.ExpandRow(row);
    }

    private ConsolidatedBoard BuildConsolidatedBoard(BenchmarkSuiteDto suite)
    {
        var allHistory = suite.History ?? [];
        var ok = allHistory.Where(r => string.Equals(r.Status, "ok", StringComparison.OrdinalIgnoreCase) && r.StepsPerSecond > 0).ToList();

        var grouped = ok
            .GroupBy(r => $"{r.ModelId}|{r.Skill}", StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var latest = g.OrderByDescending(r => r.RecordedAt).First();
                var methods = g.Select(r => r.MethodId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                var label = $"{latest.ModelName} · {latest.BehaviourTitle}";
                return (Key: g.Key, Label: label, MethodCount: methods, LatestAt: latest.RecordedAt, Items: g.ToList());
            })
            .OrderByDescending(g => g.MethodCount)
            .ThenByDescending(g => g.LatestAt)
            .ToList();

        var groupOptions = grouped.Select(g => new CompareGroupOption(g.Key, g.Label, g.MethodCount)).ToList();

        var chosen = _behaviourOptions.FirstOrDefault(b => string.Equals(b.Key, _selectedBehaviourKey, StringComparison.Ordinal));
        var runnerKey = chosen is null ? null : $"{_selectedModelId}|{chosen.Skill}";

        var active = grouped.FirstOrDefault(g => string.Equals(g.Key, _selectedCompareKey, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(active.Key) && runnerKey is not null)
            active = grouped.FirstOrDefault(g => string.Equals(g.Key, runnerKey, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(active.Key) && grouped.Count > 0)
            active = grouped[0];

        var latestByMethod = (active.Items ?? [])
            .GroupBy(r => r.MethodId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(r => r.StepsPerSecond).ThenByDescending(r => r.RecordedAt).First(),
                StringComparer.OrdinalIgnoreCase);

        var maxSps = latestByMethod.Count > 0 ? latestByMethod.Values.Max(r => r.StepsPerSecond) : 0;
        var minSps = latestByMethod.Count > 0 ? latestByMethod.Values.Min(r => r.StepsPerSecond) : 0;
        var availableIds = suite.Backends.Where(b => b.Available).Select(b => b.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fastestId = latestByMethod
            .Where(kv => availableIds.Contains(kv.Key))
            .OrderByDescending(kv => kv.Value.StepsPerSecond)
            .FirstOrDefault().Key
            ?? latestByMethod.OrderByDescending(kv => kv.Value.StepsPerSecond).FirstOrDefault().Key;

        var historyByMethod = allHistory
            .GroupBy(r => r.MethodId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.RecordedAt).ToList(), StringComparer.OrdinalIgnoreCase);

        var rows = suite.Backends
            .Select(b =>
            {
                latestByMethod.TryGetValue(b.Id, out var latest);
                historyByMethod.TryGetValue(b.Id, out var hist);
                var isFastest = latest is not null && string.Equals(b.Id, fastestId, StringComparison.OrdinalIgnoreCase);
                string? mult = latest is not null && latestByMethod.Count > 1 && minSps > 0 && latest.StepsPerSecond > minSps * 1.05
                    ? $"{latest.StepsPerSecond / minSps:0.0}x faster"
                    : null;
                var pct = latest is not null && maxSps > 0
                    ? Math.Max(8, Math.Round(latest.StepsPerSecond / maxSps * 100.0, 1))
                    : 0;
                return new BackendBenchmarkRow(b, latest, isFastest, mult, pct, hist ?? []);
            })
            .OrderByDescending(r => r.Backend.Available)
            .ThenByDescending(r => r.Latest is not null)
            .ThenByDescending(r => r.Latest?.StepsPerSecond ?? 0)
            .ThenBy(r => r.Backend.SpeedRank)
            .ToList();

        return new ConsolidatedBoard(active.Key ?? "", active.Label ?? "", rows, groupOptions);
    }

    private static string Usd(double value) => value.ToString("C2", Us);
    private static string FormatCost(double? usd) => usd is { } v ? v.ToString("C2", Us) : "—";

    private static string FormatCostWithCu(BenchmarkResultDto r)
    {
        var baseCost = FormatCost(r.ProjectedFullCostUsd);
        if (!string.Equals(r.MethodId, ComputeBackendIds.ColabGpu, StringComparison.OrdinalIgnoreCase)
            || r.ProjectedFullMinutes is not > 0)
            return baseCost;
        var hw = r.Hardware ?? "";
        var cuPerHour = hw.Contains("H100", StringComparison.OrdinalIgnoreCase) ? 13.5
            : hw.Contains("L4", StringComparison.OrdinalIgnoreCase) ? 1.7
            : hw.Contains("T4", StringComparison.OrdinalIgnoreCase) ? 1.2
            : 9.7;
        // Include ~2.5 min one-time JIT/setup overhead when estimating a single-run Colab CU burn.
        var estCu = Math.Max(0.1, ((r.ProjectedFullMinutes.Value + 2.5) / 60.0) * cuPerHour);
        return $"{baseCost} (~{estCu:0.0} CU)";
    }
    private static string FormatSps(double sps) => sps >= 10_000 ? $"{sps / 1000.0:0.0}k steps/s" : $"{sps:N0} steps/s";

    private static string FormatDuration(double? minutes) => minutes switch
    {
        null or <= 0 => "—",
        < 1 => $"{minutes.Value * 60:0} sec",
        < 90 => $"{minutes.Value:0.0} min",
        _ => $"{minutes.Value / 60.0:0.0} h",
    };

    private static string StatusLabel(string status) => status switch
    {
        "ok" => "Measured",
        "unavailable" => "Unavailable",
        "failed" => "Failed",
        _ => status,
    };

    private static StatusTone StatusToneFor(string status) => status switch
    {
        "ok" => StatusTone.Good,
        "unavailable" => StatusTone.Warn,
        "failed" => StatusTone.Bad,
        _ => StatusTone.Muted,
    };

    public void Dispose()
    {
        _cts?.Cancel();
        _timer?.Dispose();
        _cts?.Dispose();
        GC.SuppressFinalize(this);
    }
}
