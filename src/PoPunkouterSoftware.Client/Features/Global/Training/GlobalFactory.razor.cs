using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.SignalR.Client;
using PoPunkouterSoftware.Shared;
using Radzen;

namespace PoPunkouterSoftware.Client;

public partial class GlobalFactory
{
    private enum DrawerMode { None, AddModel, AddBehaviour, Metrics }

    private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(10);
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    [SupplyParameterFromQuery(Name = "behaviour")] public string? HighlightBehaviour { get; set; }
    [SupplyParameterFromQuery(Name = "model")] public string? HighlightModel { get; set; }
    [SupplyParameterFromQuery(Name = "skill")] public string? HighlightSkill { get; set; }

    private bool HasHighlight =>
        !string.IsNullOrWhiteSpace(HighlightBehaviour)
        || !string.IsNullOrWhiteSpace(HighlightModel)
        || !string.IsNullOrWhiteSpace(HighlightSkill);

    private string HighlightLabel(IReadOnlyList<FactoryQueueDto> rows)
    {
        var match = rows.FirstOrDefault(r => TrainingQueueText.IsHighlighted(r, HighlightBehaviour, HighlightModel, HighlightSkill));
        if (match is not null)
        {
            var model = TrainingQueueText.Model(match);
            var item = TrainingQueueText.Behaviour(match);
            return model != "—" ? $"{model} · {item}" : item;
        }
        if (!string.IsNullOrWhiteSpace(HighlightModel))
        {
            var modelName = UniteStepper.ModelName(HighlightModel);
            return !string.IsNullOrWhiteSpace(HighlightSkill)
                ? $"{modelName} · {HighlightSkill.Replace('_', ' ')}"
                : modelName;
        }
        return HighlightBehaviour?.Replace('_', ' ') ?? HighlightSkill?.Replace('_', ' ') ?? "";
    }

    private void ClearHighlight() => Nav.NavigateTo("/global/factory", replace: true);

    private GlobalHostCapabilitiesDto? _host;
    private FactoryStatusDto? _data;
    private UniteInventoryDto? _inventory;
    private ModelImportStatusDto? _modelImports;
    private UniteBehaviourListDto? _behavioursList;
    private GlobalUniteDto? _unite;
    private Dictionary<string, BehaviourRunProgressDto> _progressByBehaviourId = new(StringComparer.OrdinalIgnoreCase);
    private FactoryQueueDto? _metricsRow;
    private TrainingNowRow? _metricsLiveRow;
    private BehaviourRunProgressDto? _metricsLiveRun;
    private BehaviourResultDto? _metricsResult;
    private UniteRunReportItemDto? _metricsReport;
    private List<BehaviourResultDto> _metricsAllResults = [];
    private bool _loading = true;
    private string? _error;
    private PeriodicTimer? _timer;
    private CancellationTokenSource? _cts;
    private HubConnection? _hub;
    private bool _disposed;

    private AppDrawer? _drawer;
    private DrawerMode _drawerMode;
    private string _drawerTitle = "";
    private int _drawerKey;
    private bool _addUpload;
    private string? _addText;
    private string? _addRequest;
    private (string JobId, string ModelId)? _pendingBuild;
    private UniteBehaviourEditRequest? _editForm;
    private string? _editBodyType;
    private AppModal? _watchModal;
    private UniteInventoryItemDto? _watchItem;
    private int _watchKey;
    private string WatchModalTitle => _watchItem is null ? "3D Inspector" : $"3D · {_watchItem.Name}";

    private UniteInventoryItemDto? FindWatchItemFor(FactoryQueueDto row)
    {
        if (_inventory?.Items is not { Count: > 0 } items)
            return null;
        return items.FirstOrDefault(i =>
            UniteHomeTree.CanWatchIn3D(i)
            && ((!string.IsNullOrWhiteSpace(row.Behaviour)
                    && (string.Equals(i.BehaviourId, row.Behaviour, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(i.Id, row.Behaviour, StringComparison.OrdinalIgnoreCase)))
                || (!string.IsNullOrWhiteSpace(row.Creature) && !string.IsNullOrWhiteSpace(row.Skill)
                    && string.Equals(i.ModelId, row.Creature, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(i.Skill, row.Skill, StringComparison.OrdinalIgnoreCase))));
    }

    private async Task OpenWatchModalFromFactoryAsync(UniteInventoryItemDto item)
    {
        CloseDrawer();
        _watchItem = item;
        _watchKey++;
        StateHasChanged();
        if (_watchModal is not null)
            await _watchModal.OpenAsync(WatchModalTitle);
    }

    private async Task OnFactoryWatchCompletedAsync(TrainActionResponse resp)
    {
        Notifications.Notify(NotificationSeverity.Success, "UNITE", GlobalFormat.FirstLine(resp.Output), 4500);
        Api.InvalidateGlobal();
        await LoadAsync();
    }

    private string DefaultModelId => AvailableModels.FirstOrDefault()?.Id ?? GlobalBrainStore.DefaultCreature;
    private bool IsLocalReadOnly => _host is { IsLocalPc: true };

    private void OnHostLoaded(GlobalHostCapabilitiesDto host) => _host = host;

    protected override async Task OnInitializedAsync()
    {
        await LoadAsync();
        if (!OperatingSystem.IsBrowser())
            return;
        _cts = new CancellationTokenSource();
        _timer = new PeriodicTimer(RefreshEvery);
        _ = RefreshLoopAsync(_timer, _cts.Token);
        await StartSignalRAsync();
    }

    private async Task OpenMetricsDrawerAsync(FactoryQueueDto row)
    {
        _metricsRow = row;
        _metricsLiveRow = InProgressRows.FirstOrDefault(r =>
            !string.IsNullOrWhiteSpace(row.Behaviour)
            && string.Equals(r.BehaviourId, row.Behaviour, StringComparison.OrdinalIgnoreCase));
        _metricsLiveRun = !string.IsNullOrWhiteSpace(row.Behaviour) && _progressByBehaviourId.TryGetValue(row.Behaviour, out var lp) ? lp : null;
        _metricsResult = null;
        _metricsReport = null;
        _drawerMode = DrawerMode.Metrics;
        _drawerTitle = $"Live metrics · {TrainingQueueText.Name(row)}";
        _drawerKey++;
        StateHasChanged();
        if (_drawer is not null)
            await _drawer.OpenAsync(_drawerTitle);

        try
        {
            var resultsTask = Api.GetResultsAsync();
            var reportsTask = Api.GetRunReportsAsync();
            var res = await resultsTask;
            var reps = await reportsTask;
            _metricsAllResults = res?.Results ?? [];
            _metricsResult = _metricsAllResults.FirstOrDefault(r =>
                !string.IsNullOrWhiteSpace(row.Behaviour)
                && string.Equals(r.BehaviourId, row.Behaviour, StringComparison.OrdinalIgnoreCase));
            _metricsReport = reps?.Reports.FirstOrDefault(r =>
                !string.IsNullOrWhiteSpace(row.Creature) && !string.IsNullOrWhiteSpace(row.Skill)
                && string.Equals(r.Creature, row.Creature, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.Skill, row.Skill, StringComparison.OrdinalIgnoreCase));
            StateHasChanged();
        }
        catch (Exception)
        {
            // Non-fatal: live metrics still display from train_log.csv progress.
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
            _hub.On<JsonElement>("TrainingUpdated", msg => InvokeAsync(async () =>
            {
                if (_disposed)
                    return;
                if (TryPatchLiveProgress(msg))
                    return;
                Api.InvalidateGlobal();
                await LoadAsync();
                StateHasChanged();
            }));
            await _hub.StartAsync();
        }
        catch (Exception)
        {
            // Non-fatal: the 10s PeriodicTimer remains active as fallback.
        }
    }

    private bool TryPatchLiveProgress(JsonElement msg)
    {
        if (msg.ValueKind != JsonValueKind.Object)
            return false;
        if (!msg.TryGetProperty("kind", out var kindEl) || !string.Equals(kindEl.GetString(), "progress", StringComparison.Ordinal))
            return false;
        if (!msg.TryGetProperty("progressPercent", out var pctEl) || pctEl.ValueKind != JsonValueKind.Number)
            return false;

        var runId = msg.TryGetProperty("runId", out var rEl) ? rEl.GetString() : null;
        var behId = msg.TryGetProperty("behaviourId", out var bEl) ? bEl.GetString() : null;
        var pct = pctEl.GetDouble();
        var iter = msg.TryGetProperty("iter", out var iEl) && iEl.ValueKind == JsonValueKind.Number ? iEl.GetInt64() : (long?)null;
        var total = msg.TryGetProperty("totalIters", out var tEl) && tEl.ValueKind == JsonValueKind.Number ? tEl.GetInt64() : (long?)null;
        var steps = msg.TryGetProperty("envSteps", out var sEl) && sEl.ValueKind == JsonValueKind.Number ? sEl.GetInt64() : (long?)null;
        var epSec = msg.TryGetProperty("episodeSeconds", out var epEl) && epEl.ValueKind == JsonValueKind.Number ? epEl.GetDouble() : (double?)null;
        var falls = msg.TryGetProperty("fallsPerMinute", out var fEl) && fEl.ValueKind == JsonValueKind.Number ? fEl.GetDouble() : (double?)null;

        var patched = false;
        if (_inventory is not null)
        {
            foreach (var item in _inventory.Items)
            {
                if ((!string.IsNullOrWhiteSpace(runId) && string.Equals(item.Id, runId, StringComparison.Ordinal))
                    || (!string.IsNullOrWhiteSpace(behId) && string.Equals(item.BehaviourId, behId, StringComparison.Ordinal)))
                {
                    item.ProgressPercent = pct;
                    if (steps is not null)
                        item.EnvSteps = steps;
                    if (epSec is not null)
                        item.EpisodeSeconds = epSec;
                    if (falls is not null)
                        item.FallsPerMinute = falls;
                    patched = true;
                }
            }
        }
        if (_data is { Training.Count: > 0 })
        {
            foreach (var run in _data.Training)
            {
                if ((!string.IsNullOrWhiteSpace(runId) && string.Equals(run.RunId, runId, StringComparison.Ordinal))
                    || (!string.IsNullOrWhiteSpace(behId) && string.Equals(run.Behaviour, behId, StringComparison.Ordinal)))
                {
                    if (iter is not null)
                        run.Iter = iter;
                    if (total is not null)
                        run.Iters = total;
                    if (epSec is not null && falls is not null)
                        run.LastLine = $"iter {iter}/{total} steps={steps} ep={epSec:0.0}s falls/min={falls:0.0}";
                    patched = true;
                }
            }
        }
        if (!patched)
            return false;
        StateHasChanged();
        return true;
    }

    private async Task RefreshLoopAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                await InvokeAsync(async () =>
                {
                    await LoadAsync();
                    StateHasChanged();
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Page left.
        }
        catch (ObjectDisposedException)
        {
            // Page left.
        }
    }

    private async Task LoadAsync()
    {
        _loading = true;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var factoryTask = LoadFactoryAsync(cts.Token);
            var invTask = LoadInventoryQuietlyAsync(cts.Token);
            var importsTask = LoadModelImportsQuietlyAsync(cts.Token);
            var progressTask = LoadProgressQuietlyAsync(cts.Token);
            var (factory, factoryErr) = await factoryTask;
            _inventory = await invTask;
            _modelImports = await importsTask;
            _progressByBehaviourId = await progressTask;
            if (factory is not null)
            {
                _data = factory;
                _error = null;
                if (!_dirty)
                    _order = [.. _data.Queue];
            }
            else
            {
                _error = factoryErr;
            }
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task<(FactoryStatusDto? Data, string? Error)> LoadFactoryAsync(CancellationToken ct)
    {
        try
        {
            return (await Api.GetFactoryAsync(ct), null);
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

    private async Task<ModelImportStatusDto?> LoadModelImportsQuietlyAsync(CancellationToken ct)
    {
        try
        {
            return await Api.GetModelImportsAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return _modelImports;
        }
    }

    private async Task<Dictionary<string, BehaviourRunProgressDto>> LoadProgressQuietlyAsync(CancellationToken ct)
    {
        try
        {
            var progress = await Api.GetTrainingProgressAsync(ct);
            if (progress?.Runs is not { Count: > 0 })
                return _progressByBehaviourId;
            return progress.Runs
                .Where(r => !string.IsNullOrWhiteSpace(r.BehaviourId))
                .GroupBy(r => r.BehaviourId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return _progressByBehaviourId;
        }
    }

    private async Task EnsureBehaviourDrawerDataAsync()
    {
        if (_behavioursList is not null && _unite is not null)
            return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var behTask = _behavioursList is null ? Api.GetGlobalBehavioursAsync(cts.Token) : Task.FromResult<UniteBehaviourListDto?>(_behavioursList);
            var uniteTask = _unite is null ? Api.GetGlobalUniteAsync(cts.Token) : Task.FromResult<GlobalUniteDto?>(_unite);
            _behavioursList = await behTask;
            _unite = await uniteTask;
        }
        catch (Exception)
        {
            // Drawer still opens with fallback defaults.
        }
    }

    private List<BehaviourModelOption> AvailableModels
    {
        get
        {
            var bodyTypes = (_unite?.Creatures ?? [])
                .GroupBy(c => c.Id, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Kind, StringComparer.Ordinal);
            var list = new List<BehaviourModelOption>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in _inventory?.Items.Where(i => i.Category is UniteInventoryCategories.Model or UniteInventoryCategories.GeneratedObject) ?? [])
            {
                if (seen.Add(item.Id))
                    list.Add(new BehaviourModelOption(item.Id, item.Name, bodyTypes.GetValueOrDefault(item.Id)));
            }
            foreach (var c in _unite?.Creatures ?? [])
            {
                if (seen.Add(c.Id))
                    list.Add(new BehaviourModelOption(c.Id, UniteStepper.ModelName(c.Id), c.Kind));
            }
            if (list.Count == 0)
            {
                var def = GlobalBrainStore.DefaultCreature;
                list.Add(new BehaviourModelOption(def, UniteStepper.ModelName(def), bodyTypes.GetValueOrDefault(def)));
            }
            return list;
        }
    }

    private async Task OpenAddModelDrawerAsync(bool upload, string? text, string? request)
    {
        if (IsLocalReadOnly)
            return;
        (_addUpload, _addText, _addRequest) = (upload, text, request);
        _drawerMode = DrawerMode.AddModel;
        _drawerTitle = "Add a model";
        _drawerKey++;
        StateHasChanged();
        if (_drawer is not null)
            await _drawer.OpenAsync(_drawerTitle);
    }

    private Task OpenAddModelForQueueAsync(FactoryQueueDto q)
    {
        var reqId = TrainingQueueText.RequestId(q);
        var upload = reqId is not null;
        var text = reqId is null ? TrainingQueueText.Behaviour(q) : null;
        return OpenAddModelDrawerAsync(upload, text, reqId);
    }

    private Task OpenAddModelFromSuggestionAsync(string? promptText) =>
        OpenAddModelDrawerAsync(upload: false, text: promptText, request: null);

    private Task OpenAddBehaviourFromSuggestionAsync((string Title, string? Learn) suggestion) =>
        OpenAddBehaviourDrawerAsync(DefaultModelId, suggestion.Title, suggestion.Learn);

    private Task OpenAddBehaviourDrawerAsync(string modelId) =>
        OpenAddBehaviourDrawerAsync(modelId, title: null, learn: null);

    private async Task OpenAddBehaviourDrawerAsync(string modelId, string? title, string? learn)
    {
        if (IsLocalReadOnly)
            return;
        await EnsureBehaviourDrawerDataAsync();
        _editForm = new UniteBehaviourEditRequest
        {
            Creature = modelId,
            Title = GlobalFormat.Shorten(title, UniteBehaviourEditRequestValidator.MaxTitle),
            Requirements = GlobalFormat.Shorten(learn, UniteBehaviourEditRequestValidator.MaxRequirements),
            Skill = "",
            Importance = 5,
        };
        _editBodyType = _unite?.Creatures.FirstOrDefault(c => c.Id == modelId)?.Kind;
        _drawerMode = DrawerMode.AddBehaviour;
        _drawerTitle = $"Add behavior · {UniteStepper.ModelName(modelId)}";
        _drawerKey++;
        StateHasChanged();
        if (_drawer is not null)
            await _drawer.OpenAsync(_drawerTitle);
    }

    private void OnEditCreatureSelected(string modelId)
    {
        _editBodyType = _unite?.Creatures.FirstOrDefault(c => c.Id == modelId)?.Kind;
        _drawerTitle = $"Add behavior · {UniteStepper.ModelName(modelId)}";
    }

    private void CloseDrawer()
    {
        _drawer?.Close();
        _drawerMode = DrawerMode.None;
    }

    private void OnDrawerClosed()
    {
        _drawerMode = DrawerMode.None;
        if (_pendingBuild is { } build)
        {
            _pendingBuild = null;
            Notifications.Notify(NotificationSeverity.Info, "Building model",
                $"{UniteStepper.ModelName(build.ModelId)} is building in progress.", 5000);
            _ = LoadAsync();
        }
    }

    private async Task OnModelBuildStartedAsync((string JobId, string ModelId) build)
    {
        _pendingBuild = build;
        await LoadAsync();
    }

    private async Task OnModelImportedAsync(string modelId)
    {
        _pendingBuild = null;
        Notifications.Notify(NotificationSeverity.Success, "Model ready",
            $"{UniteStepper.ModelName(modelId)} was added and is ready for behaviors.", 6000);
        Api.InvalidateGlobal();
        await LoadAsync();
    }

    private async Task OnBehaviourSavedAsync((UniteBehaviourDto Behaviour, string? Note) saved)
    {
        CloseDrawer();
        var defaultMsg = saved.Behaviour.Queued
            ? $"Saved & queued {saved.Behaviour.Title} for training."
            : $"Saved {saved.Behaviour.Title}. Click Start on UNITE Home when you're ready to queue it.";
        Notifications.Notify(NotificationSeverity.Success, "Saved",
            string.IsNullOrWhiteSpace(saved.Note)
                ? defaultMsg
                : saved.Behaviour.Queued
                    ? $"{saved.Behaviour.Title}: {saved.Note} Queued for training."
                    : $"{saved.Behaviour.Title}: {saved.Note} Click Start on UNITE Home when you're ready to queue it.", 6000);
        if (saved.Behaviour.Queued)
            _ = await Api.RestartFactoryBehaviourAsync(saved.Behaviour.Id);
        Api.InvalidateGlobal();
        await LoadAsync();
    }

    private async Task OnBehaviourRemovedAsync(string message)
    {
        CloseDrawer();
        Notifications.Notify(NotificationSeverity.Success, "Removed", message, 6000);
        Api.InvalidateGlobal();
        await LoadAsync();
    }

    private static string Usd(double? value) => value is { } v ? v.ToString("C2", Us) : "—";

    private static StatusTone? BudgetTone(double? used, double? cap) =>
        used is { } u && cap is > 0 and var c ? (u / c >= 1 ? StatusTone.Bad : u / c >= 0.8 ? StatusTone.Warn : StatusTone.Good) : null;

    private static bool NearCap(FactoryBudgetDto b) =>
        BudgetTone(b.DayUsd, b.DayCapUsd) is StatusTone.Warn or StatusTone.Bad || BudgetTone(b.MonthUsd, b.MonthCapUsd) is StatusTone.Warn or StatusTone.Bad;

    private static string BudgetText(FactoryBudgetDto b) =>
        $"{Usd(b.DayUsd)}/{Usd(b.DayCapUsd)} day · {Usd(b.MonthUsd)}/{Usd(b.MonthCapUsd)} month";

    private static string NextText(DateTimeOffset? next)
    {
        if (next is not { } when)
            return "not scheduled";
        var left = when - DateTimeOffset.UtcNow;
        return left <= TimeSpan.Zero ? "due now"
            : left.TotalMinutes < 1 ? "in under a minute"
            : $"in {GlobalFormat.Elapsed(left)}";
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _cts?.Cancel();
        _timer?.Dispose();
        _cts?.Dispose();
        if (_hub is not null)
        {
            try
            {
                await _hub.DisposeAsync();
            }
            catch (Exception)
            {
                // Ignore disconnect errors on dispose.
            }
        }
        GC.SuppressFinalize(this);
    }
}
