using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.SignalR.Client;
using PoPunkouterSoftware.Shared;
using Radzen;

namespace PoPunkouterSoftware.Client;

public partial class GlobalFactory
{
    private enum DrawerMode { None, AddModel, AddBehaviour, Benchmarks, Insights, Metrics }

    private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(10);
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    [SupplyParameterFromQuery(Name = "behaviour")] public string? HighlightBehaviour { get; set; }
    [SupplyParameterFromQuery(Name = "model")] public string? HighlightModel { get; set; }
    [SupplyParameterFromQuery(Name = "skill")] public string? HighlightSkill { get; set; }
    [SupplyParameterFromQuery(Name = "benchmarks")] public string? OpenBenchmarksQuery { get; set; }

    private bool _benchmarksAutoOpened;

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

    private bool CanImport => _host is { CanImportModels: true };
    private string DefaultModelId => AvailableModels.FirstOrDefault()?.Id ?? GlobalBrainStore.DefaultCreature;

    private void OnHostLoaded(GlobalHostCapabilitiesDto host) => _host = host;

    private List<TrainingNowRow> InProgressRows
    {
        get
        {
            var rows = new List<TrainingNowRow>();
            var seenBehaviours = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (_modelImports is { Jobs.Count: > 0 })
            {
                foreach (var job in _modelImports.Jobs.Where(j => j.State == ModelImportStates.Running))
                {
                    var row = TrainingNowRow.From(job);
                    if (seenKeys.Add(row.Key))
                        rows.Add(row);
                }
            }

            if (_data is { HasRun: true })
            {
                foreach (var t in _data.Training)
                {
                    var row = TrainingNowRow.From(t);
                    rows.Add(row);
                    seenKeys.Add(row.Key);
                    if (!string.IsNullOrWhiteSpace(row.BehaviourId))
                        seenBehaviours.Add(row.BehaviourId);
                }
            }

            // Only runs going right now (owner, 2026-12-16): a behaviour that is merely unfinished is not training.
            if (_inventory is not null)
            {
                foreach (var run in _inventory.Items.Where(UniteHomeTree.IsActiveRun))
                {
                    var row = TrainingNowRow.From(run);
                    if (seenKeys.Contains(row.Key))
                        continue;
                    if (!string.IsNullOrWhiteSpace(row.BehaviourId) && seenBehaviours.Contains(row.BehaviourId))
                        continue;
                    rows.Add(row);
                    seenKeys.Add(row.Key);
                    if (!string.IsNullOrWhiteSpace(row.BehaviourId))
                        seenBehaviours.Add(row.BehaviourId);
                }
            }

            if (HasHighlight)
            {
                rows = rows
                    .OrderByDescending(r =>
                        (!string.IsNullOrWhiteSpace(HighlightBehaviour) && string.Equals(r.BehaviourId, HighlightBehaviour, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrWhiteSpace(HighlightModel) && string.Equals(r.ModelId, HighlightModel, StringComparison.OrdinalIgnoreCase)))
                    .ThenByDescending(r => r.IsModel)
                    .ThenByDescending(r => r.IsRunning)
                    .ToList();
            }

            return rows;
        }
    }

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

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_benchmarksAutoOpened && !string.IsNullOrWhiteSpace(OpenBenchmarksQuery) && _drawer is not null)
        {
            _benchmarksAutoOpened = true;
            await OpenBenchmarksDrawerAsync();
        }
    }

    private async Task OpenBenchmarksDrawerAsync()
    {
        _drawerMode = DrawerMode.Benchmarks;
        _drawerTitle = "Compute benchmarks";
        _drawerKey++;
        if (_drawer is not null)
            await _drawer.OpenAsync();
    }

    private List<HomeModelRow> FactoryHomeModels =>
        _inventory is null ? [] : UniteHomeTree.BuildHomeModels(_inventory.Items, _data?.Training);

    private async Task OpenInsightsDrawerAsync()
    {
        _drawerMode = DrawerMode.Insights;
        _drawerTitle = "UNITE Insights & History";
        _drawerKey++;
        if (_drawer is not null)
            await _drawer.OpenAsync();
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
        if (_drawer is not null)
            await _drawer.OpenAsync();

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

    private Task OpenAddModelDrawerAsync() => OpenAddModelDrawerAsync(upload: false, text: null, request: null);

    private async Task OpenAddModelDrawerAsync(bool upload, string? text, string? request)
    {
        (_addUpload, _addText, _addRequest) = (upload, text, request);
        _drawerMode = DrawerMode.AddModel;
        _drawerTitle = "Add a model";
        _drawerKey++;
        if (_drawer is not null)
            await _drawer.OpenAsync();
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
        if (_drawer is not null)
            await _drawer.OpenAsync();
    }

    private void OnEditCreatureSelected(string modelId)
    {
        _editBodyType = _unite?.Creatures.FirstOrDefault(c => c.Id == modelId)?.Kind;
        _drawerTitle = $"Add behavior · {UniteStepper.ModelName(modelId)}";
    }

    private void CloseDrawer()
    {
        Dialogs.CloseSide();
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

    private static string ModeLabel(string? mode) => mode switch
    {
        "training" => "Training",
        "idle" => "Idle",
        "paused" => "Stop",
        "over_budget" => "Over budget",
        "off" => "Off",
        null or "" => "Unknown",
        _ => mode,
    };

    private static StatusTone ModeTone(string? mode) => mode switch
    {
        "training" => StatusTone.Info,
        "idle" => StatusTone.Good,
        "paused" => StatusTone.Bad,
        "over_budget" => StatusTone.Bad,
        _ => StatusTone.Muted,
    };

    private List<FactoryQueueDto> _order = [];
    private bool _dirty;
    private bool _saving;

    /// <summary>The proposals nobody has added yet and the factory cannot start by itself, by their queue id.</summary>
    private static Dictionary<string, FactoryProposalDto> Suggested(FactoryStatusDto data)
    {
        var blocked = data.Queue.Where(q => q.Status == "blocked" && q.Id is not null).Select(q => q.Id!).ToHashSet(StringComparer.Ordinal);
        return data.Proposals
            .Where(p => p.Status != "added" && p.Title is { Length: > 0 } && p.Skill is { Length: > 0 })
            .Select(p => (Id: p.Skill!.Contains(':') ? p.Skill! : $"proposal:{p.Skill}", Proposal: p))
            .Where(p => blocked.Contains(p.Id))
            .DistinctBy(p => p.Id)
            .ToDictionary(p => p.Id, p => p.Proposal, StringComparer.Ordinal);
    }

    private Dictionary<string, FactoryQueueDto> QueueById =>
        _order.Where(q => q.Id is not null).DistinctBy(q => q.Id).ToDictionary(q => q.Id!, StringComparer.Ordinal);

    /// <summary>
    /// Consolidates live in-progress models/trainings and movable priority queue items into one unified list,
    /// matching live telemetry onto existing queue rows so active work is never duplicated.
    /// </summary>
    private (List<FactoryQueueDto> Rows, Dictionary<string, TrainingNowRow> LiveById) BuildConsolidatedQueue()
    {
        var movable = _order.Where(q => q.CanMove).ToList();
        var liveRows = InProgressRows;
        var liveById = new Dictionary<string, TrainingNowRow>(StringComparer.Ordinal);
        var matchedLiveKeys = new HashSet<string>(StringComparer.Ordinal);
        var matchedBehaviours = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var q in movable)
        {
            if (q.Id is not { Length: > 0 } qid)
                continue;
            var match = liveRows
                .Where(r =>
                    !r.IsModel
                    && ((!string.IsNullOrWhiteSpace(q.Behaviour) && string.Equals(r.BehaviourId, q.Behaviour, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrWhiteSpace(q.Creature) && string.Equals(r.ModelId, q.Creature, StringComparison.OrdinalIgnoreCase) && q.Status == "training")))
                .OrderByDescending(r => r.Percent.HasValue)
                .ThenByDescending(r => r.EstimatedEnd.HasValue)
                .FirstOrDefault();
            if (match is not null)
            {
                liveById[qid] = match;
                matchedLiveKeys.Add(match.Key);
                if (!string.IsNullOrWhiteSpace(match.BehaviourId))
                    matchedBehaviours.Add(match.BehaviourId);
            }
        }

        var pinnedLive = new List<FactoryQueueDto>();
        foreach (var r in liveRows)
        {
            if (matchedLiveKeys.Contains(r.Key)
                || (!r.IsModel && !string.IsNullOrWhiteSpace(r.BehaviourId) && matchedBehaviours.Contains(r.BehaviourId)))
            {
                continue;
            }
            var syntheticId = $"live:{r.Key}";
            var dto = new FactoryQueueDto
            {
                Id = syntheticId,
                Kind = r.IsModel ? "model" : "behaviour",
                Creature = r.ModelId,
                Behaviour = r.BehaviourId,
                Title = r.Title,
                Status = r.IsModel ? "building" : "training",
                Reason = r.Tooltip,
            };
            pinnedLive.Add(dto);
            liveById[syntheticId] = r;
        }

        var completedBehaviours = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var completedCreatureSkills = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_inventory?.Items is { Count: > 0 } invItems)
        {
            foreach (var item in invItems)
            {
                if (!UniteHomeTree.IsCompleteBehaviour(item) && !UniteHomeTree.IsReadyToComplete(item))
                    continue;
                if (!string.IsNullOrWhiteSpace(item.BehaviourId))
                    completedBehaviours.Add(item.BehaviourId);
                if (!string.IsNullOrWhiteSpace(item.Id))
                    completedBehaviours.Add(item.Id);
                if (!string.IsNullOrWhiteSpace(item.ModelId) && !string.IsNullOrWhiteSpace(item.Skill))
                    completedCreatureSkills.Add($"{item.ModelId}__{item.Skill}");
            }
        }

        bool IsCompleted(FactoryQueueDto q)
        {
            if (!string.IsNullOrWhiteSpace(q.Behaviour) && completedBehaviours.Contains(q.Behaviour))
                return true;
            if (q.Id is { Length: > 0 } qid && qid.StartsWith("behaviour:", StringComparison.OrdinalIgnoreCase)
                && completedBehaviours.Contains(qid["behaviour:".Length..]))
                return true;
            return !string.IsNullOrWhiteSpace(q.Creature) && !string.IsNullOrWhiteSpace(q.Skill)
                && completedCreatureSkills.Contains($"{q.Creature}__{q.Skill}");
        }

        var merged = new List<FactoryQueueDto>(pinnedLive.Count + movable.Count);
        var seenBehaviours = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenCreatureSkills = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in pinnedLive.Concat(movable))
        {
            if (row.Id?.StartsWith("live:", StringComparison.Ordinal) != true && IsCompleted(row))
                continue;
            var behKey = !string.IsNullOrWhiteSpace(row.Behaviour) ? row.Behaviour : null;
            var csKey = !string.IsNullOrWhiteSpace(row.Creature) && !string.IsNullOrWhiteSpace(row.Skill)
                ? $"{row.Creature}__{row.Skill}"
                : null;
            if ((behKey is not null && seenBehaviours.Contains(behKey))
                || (csKey is not null && seenCreatureSkills.Contains(csKey)))
            {
                continue;
            }
            if (behKey is not null)
                seenBehaviours.Add(behKey);
            if (csKey is not null)
                seenCreatureSkills.Add(csKey);
            merged.Add(row);
        }

        return (merged, liveById);
    }

    private (Dictionary<string, int> PercentById, Dictionary<string, string> BestScoreById, Dictionary<string, Dictionary<string, bool>> CornersById) BuildEvalProgressByRowId(IReadOnlyList<FactoryQueueDto> rows)
    {
        var pctMap = new Dictionary<string, int>(StringComparer.Ordinal);
        var scoreMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var cornersMap = new Dictionary<string, Dictionary<string, bool>>(StringComparer.Ordinal);
        if (rows.Count == 0)
            return (pctMap, scoreMap, cornersMap);

        var behaviours = _inventory?.Items
            .Where(i => i.Category == UniteInventoryCategories.Behaviour && i.Corners.Count > 0)
            .ToList() ?? [];
        var results = _data?.Results ?? [];

        foreach (var q in rows)
        {
            if (TrainingQueueText.IsModel(q) || q.Id is not { Length: > 0 } qid)
                continue;

            Dictionary<string, bool>? corners = q.Corners.Count > 0 ? q.Corners : null;
            if (corners is null && behaviours.Count > 0)
            {
                var match = behaviours.FirstOrDefault(b =>
                    (!string.IsNullOrWhiteSpace(q.Behaviour) && string.Equals(b.BehaviourId, q.Behaviour, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrWhiteSpace(b.BehaviourId) && string.Equals(qid, $"behaviour:{b.BehaviourId}", StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrWhiteSpace(q.Creature) && !string.IsNullOrWhiteSpace(q.Skill)
                        && string.Equals(b.ModelId, q.Creature, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(b.Skill, q.Skill, StringComparison.OrdinalIgnoreCase)));
                if (match is { Corners.Count: > 0 })
                    corners = match.Corners;
            }

            if (corners is { Count: > 0 })
            {
                cornersMap[qid] = corners;
                var passed = corners.Count(kv => kv.Value);
                scoreMap[qid] = $"{passed}/{corners.Count}";
                pctMap[qid] = (int)Math.Round(100.0 * passed / corners.Count);
                continue;
            }

            var latestResult = results.FirstOrDefault(r =>
                r.CornersTotal is > 0
                && ((!string.IsNullOrWhiteSpace(q.Behaviour) && string.Equals(r.Behaviour, q.Behaviour, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrWhiteSpace(q.Skill) && string.Equals(r.Skill, q.Skill, StringComparison.OrdinalIgnoreCase))));
            if (latestResult is { CornersTotal: > 0 and var total, CornersPassed: { } resPassed })
            {
                scoreMap[qid] = $"{resPassed}/{total}";
                pctMap[qid] = (int)Math.Round(100.0 * resPassed / total);
            }
        }
        return (pctMap, scoreMap, cornersMap);
    }

    /// <summary>A drag or an arrow: the grid's rows in their new order, saved at once (owner, 2026-12-16: no Save button).</summary>
    private async Task ReorderAsync(List<FactoryQueueDto> rows)
    {
        // The rows the grid does not show (blocked, given up) keep their places after it.
        _order = [.. rows, .. _order.Where(q => !rows.Contains(q))];
        _dirty = true; // the refresh loop must not put the old order back while this saves
        await PostOrderAsync([.. rows.Where(q => q.Id is not null).Select(q => q.Id!)], null, null);
    }

    private async Task DeleteAllBehavioursAsync()
    {
        if (_deletingAllBehaviours || _acting)
            return;
        _deletingAllBehaviours = true;
        _acting = true;
        try
        {
            var (result, problem) = await Api.RemoveAllBehavioursAsync(_cts?.Token ?? default);
            _confirmDeleteAllBehaviours = false;
            if (problem is not null)
            {
                Notifications.Notify(NotificationSeverity.Error, "Could not delete all behaviors", problem, 9000);
                return;
            }
            _order = [];
            Notifications.Notify(NotificationSeverity.Success, "Deleted all behaviors",
                TrainingDeleteText.Describe(result, "Deleted all behaviors"), 7000);
            Api.InvalidateGlobal();
            await LoadAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            _confirmDeleteAllBehaviours = false;
            Notifications.Notify(NotificationSeverity.Error, "Could not delete all behaviors", ex.Message, 9000);
        }
        finally
        {
            _deletingAllBehaviours = false;
            _acting = false;
        }
    }

    private async Task RemoveAsync(FactoryQueueDto row)
    {
        if (row.Behaviour is not { Length: > 0 } id)
            return;
        _acting = true;
        try
        {
            var (result, problem) = await Api.RemoveBehaviourAsync(id, _cts?.Token ?? default);
            if (problem is not null)
            {
                Notifications.Notify(NotificationSeverity.Error, $"Could not delete {TrainingQueueText.Name(row)}", problem, 8000);
                return;
            }
            Notifications.Notify(NotificationSeverity.Success, "Deleted", TrainingDeleteText.Describe(result, $"Deleted {TrainingQueueText.Name(row)}"), 6000);
            Api.InvalidateGlobal();
            await LoadAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            Notifications.Notify(NotificationSeverity.Error, $"Could not delete {TrainingQueueText.Name(row)}", ex.Message, 8000);
        }
        finally
        {
            _acting = false;
        }
    }

    /// <summary>Saves the order; a null title saves quietly (each drag), and a failure puts the saved order back.</summary>
    private async Task PostOrderAsync(List<string> ids, string? title, string? detail)
    {
        _saving = true;
        try
        {
            if (await Api.SaveFactoryPrioritiesAsync(ids, _cts?.Token ?? default) is { } problem)
            {
                Notifications.Notify(NotificationSeverity.Error, "Could not save the order", problem, 8000);
                _dirty = false;
                await LoadAsync();
                return;
            }
            _dirty = false;
            if (title is not null)
                Notifications.Notify(NotificationSeverity.Success, title, detail ?? "", 6000);
            await LoadAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            Notifications.Notify(NotificationSeverity.Error, "Could not save the order", ex.Message, 8000);
            _dirty = false;
        }
        finally
        {
            _saving = false;
        }
    }

    private bool _acting;
    private bool _preparingBatch;
    private bool _startingGo;
    private bool _stoppingAutoCreate;
    private bool _confirmDeleteAllBehaviours;
    private bool _showMoreActions;

    private int LiveFocusCompleteCount(string focusModel, int reportedCount)
    {
        if (_inventory?.Items is not { Count: > 0 } items)
            return reportedCount;
        var invCount = items.Count(i =>
            string.Equals(i.ModelId, focusModel, StringComparison.OrdinalIgnoreCase)
            && (UniteHomeTree.IsCompleteBehaviour(i) || UniteHomeTree.IsReadyToComplete(i)));
        return Math.Max(reportedCount, invCount);
    }
    private bool _deletingAllBehaviours;

    private double EstimateQueuedHours(IReadOnlyList<FactoryQueueDto> rows)
    {
        var hasGpu = _host?.HasLaptopGpu == true;
        var hours = 0.0;
        foreach (var q in rows)
        {
            if (TrainingQueueText.IsModel(q) || q.Status is "building" or "training" or "blocked" or "gave_up")
                continue;
            var usesGpu = hasGpu && TrainingSchedule.GpuSupports(q.Skill);
            hours += TrainingSchedule.EstimateRunHours(usesGpu, quick: false, q.Skill) + 0.15;
        }
        return hours;
    }

    private async Task PrepareBatchAsync(int hours)
    {
        if (_preparingBatch || _acting)
            return;
        _preparingBatch = true;
        try
        {
            var (status, problem) = await Api.PrepareFactoryBatchAsync(hours, _cts?.Token ?? default);
            if (status is null)
            {
                Notifications.Notify(NotificationSeverity.Error, "Could not prepare batch", problem ?? "Try again.", 8000);
                return;
            }
            _data = status;
            if (!_dirty)
                _order = [.. status.Queue];
            Api.InvalidateGlobal();
            await LoadAsync();
            Notifications.Notify(NotificationSeverity.Success, $"Prepared ~{hours}h batch",
                "Factory is stopped — click GO when ready to start training.", 7000);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            Notifications.Notify(NotificationSeverity.Error, "Could not prepare batch", ex.Message, 8000);
        }
        finally
        {
            _preparingBatch = false;
        }
    }

    private async Task GoFactoryAsync()
    {
        if (_acting)
            return;
        var isCloudMode = _host is { IsLocalPc: false };
        _startingGo = true;
        try
        {
            await ActAsync(
                ct => Api.StartFactoryGoAsync(ct),
                "Factory GO",
                isCloudMode
                    ? "Saved to cloud; your PC's factory will run automated model/behavior creation and queue training on its next cycle."
                    : "Automated model creation, behavior creation, and queue training are running.");
        }
        finally
        {
            _startingGo = false;
        }
    }

    private async Task StopAutoCreateAsync()
    {
        if (_acting)
            return;
        var isCloudMode = _host is { IsLocalPc: false };
        _stoppingAutoCreate = true;
        try
        {
            await ActAsync(
                ct => Api.StopFactoryAutoCreateAsync(ct),
                "Auto-create stopped",
                isCloudMode
                    ? "Saved to cloud; no new models or behaviors will be created. Active and queued training continues."
                    : "No new models or behaviors will be created. Active and queued training continues.");
        }
        finally
        {
            _stoppingAutoCreate = false;
        }
    }

    private static string? StoppableTarget(TrainingNowRow row) =>
        !string.IsNullOrWhiteSpace(row.BehaviourId) ? row.BehaviourId
        : row.Key.StartsWith("factory_colab_", StringComparison.OrdinalIgnoreCase) ? row.Key
        : null;

    private Task ToggleBackendAsync(string backendId, bool enabled)
    {
        if (_data?.ComputeBackends is null)
            return Task.CompletedTask;
        var next = _data.ComputeBackends
            .Where(b => string.Equals(b.Id, backendId, StringComparison.OrdinalIgnoreCase) ? enabled : b.Enabled)
            .Select(b => b.Id)
            .ToList();
        var label = ComputeBackendIds.Label(backendId);
        return ActAsync(
            ct => Api.SetFactoryDevicesAsync(next, ct),
            enabled ? $"{label} enabled" : $"{label} disabled",
            "The Dark Software Factory will automatically pick the fastest available enabled backend.");
    }

    private async Task<bool> ActAsync(Func<CancellationToken, Task<(FactoryStatusDto? Status, string? Problem)>> call, string title, string detail)
    {
        _acting = true;
        try
        {
            var (status, problem) = await call(_cts?.Token ?? default);
            if (status is null)
            {
                Notifications.Notify(NotificationSeverity.Error, "That did not work", problem ?? "Try again.", 8000);
                return false;
            }
            _data = status;
            if (!_dirty)
                _order = [.. status.Queue];
            Notifications.Notify(NotificationSeverity.Success, title, detail, 6000);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            Notifications.Notify(NotificationSeverity.Error, "That did not work", ex.Message, 8000);
            return false;
        }
        finally
        {
            _acting = false;
        }
    }

    private async Task StopRunAsync(TrainingNowRow row)
    {
        var target = StoppableTarget(row);
        if (target is null)
            return;
        _acting = true;
        try
        {
            var resp = await Api.StopBehaviourAsync(target, _cts?.Token ?? default);
            Notifications.Notify(resp.Ok ? NotificationSeverity.Success : NotificationSeverity.Error,
                resp.Ok ? "Stopping" : "Could not stop the run", resp.Output, 8000);
            await LoadAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            Notifications.Notify(NotificationSeverity.Error, "Could not stop the run", ex.Message, 8000);
        }
        finally
        {
            _acting = false;
        }
    }

    private async Task TrainNowAsync(FactoryQueueDto row)
    {
        if (string.IsNullOrWhiteSpace(row.Behaviour) || _acting)
            return;

        string? target;
        if (_data?.ComputeBackends is { Count: > 0 } backends)
        {
            var selected = backends.FirstOrDefault(b => b.Selected);
            if (selected is null)
            {
                Notifications.Notify(NotificationSeverity.Error, "Training unavailable",
                    "No enabled compute backend is available.", 8000);
                return;
            }

            if (string.Equals(selected.Id, ComputeBackendIds.ColabGpu, StringComparison.OrdinalIgnoreCase))
            {
                _acting = true;
                try
                {
                    var (status, problem) = await Api.RestartFactoryBehaviourAsync(row.Behaviour, launchNow: true, ct: _cts?.Token ?? default);
                    if (status is null)
                    {
                        Notifications.Notify(NotificationSeverity.Error, "Could not start training", problem ?? "Try again.", 8000);
                        return;
                    }

                    _data = status;
                    if (!_dirty)
                        _order = [.. status.Queue];
                    Api.InvalidateGlobal();
                    Notifications.Notify(NotificationSeverity.Success, "Launching on Google Colab (GPU)",
                        $"{TrainingQueueText.Name(row)} queued at #1 — starting on {selected.Label}.", 6000);
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
                {
                    Notifications.Notify(NotificationSeverity.Error, "Could not start training", ex.Message, 8000);
                }
                finally
                {
                    _acting = false;
                }
                return;
            }

            target = selected.Id is ComputeBackendIds.LaptopGpu or ComputeBackendIds.LaptopCpu
                ? TrainingTargets.Laptop
                : TrainingTargets.Cloud;
        }
        else
        {
            target = _host?.CanTrainLaptop == true
                ? TrainingTargets.Laptop
                : _host?.CanTrainCloud == true
                    ? TrainingTargets.Cloud
                    : null;
        }

        if (target is null)
        {
            Notifications.Notify(NotificationSeverity.Error, "Training unavailable",
                "Starting training requires running on your local PC or having cloud training configured.", 8000);
            return;
        }

        _acting = true;
        try
        {
            var resp = await Api.TrainBehaviourAsync(
                row.Behaviour,
                new BehaviourTrainRequest { Target = target },
                _cts?.Token ?? default);
            var summary = GlobalFormat.FirstLine(resp.Output);
            Notifications.Notify(
                resp.Ok ? NotificationSeverity.Success : NotificationSeverity.Error,
                resp.Ok ? "Training started" : "Could not start training",
                string.IsNullOrWhiteSpace(summary) ? TrainingQueueText.Name(row) : summary,
                resp.Ok ? 6000 : 8000);
            if (resp.Ok)
            {
                Api.InvalidateGlobal();
                await LoadAsync();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            Notifications.Notify(NotificationSeverity.Error, "Could not start training", ex.Message, 8000);
        }
        finally
        {
            _acting = false;
        }
    }

    private async Task RetryAsync(FactoryQueueDto row)
    {
        if (string.IsNullOrWhiteSpace(row.Behaviour) || _acting)
            return;

        _acting = true;
        try
        {
            var (status, problem) = await Api.RestartFactoryBehaviourAsync(row.Behaviour, ct: _cts?.Token ?? default);
            if (status is null)
            {
                Notifications.Notify(NotificationSeverity.Error, "Could not retry behavior", problem ?? "Try again.", 8000);
                return;
            }

            _data = status;
            if (!_dirty)
                _order = [.. status.Queue];
            Notifications.Notify(NotificationSeverity.Success, "Behavior queued to retry",
                $"{TrainingQueueText.Name(row)} is back at the top of the priority queue.", 6000);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            Notifications.Notify(NotificationSeverity.Error, "Could not retry behavior", ex.Message, 8000);
        }
        finally
        {
            _acting = false;
        }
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
