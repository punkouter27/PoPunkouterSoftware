using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.JSInterop;
using PoPunkouterSoftware.Shared;
using Radzen;
using Radzen.Blazor;

namespace PoPunkouterSoftware.Client;

public partial class GlobalUniteHome
{
    private enum DrawerMode { None, AddModel, AddBehaviour, Insights }

    private const int StatusSeconds = 8;
    private const int LoadTotalSteps = 5;

    [SupplyParameterFromQuery(Name = "model")] public string? ModelQuery { get; set; }
    [SupplyParameterFromQuery(Name = "behaviour")] public string? BehaviourQuery { get; set; }
    [SupplyParameterFromQuery(Name = "corner")] public string? CornerQuery { get; set; }
    [SupplyParameterFromQuery(Name = "item")] public string? ItemQuery { get; set; }

    // "Add" links from Training suggestions (UniteStepper.AddModelHref / AddBehaviourHref): open the drawer once.
    [SupplyParameterFromQuery(Name = "add")] public string? AddQuery { get; set; }
    [SupplyParameterFromQuery(Name = "request")] public string? RequestQuery { get; set; }
    [SupplyParameterFromQuery(Name = "title")] public string? TitleQuery { get; set; }
    [SupplyParameterFromQuery(Name = "text")] public string? TextQuery { get; set; }
    private bool _addOpened;
    private bool _addUpload;
    private string? _addText;
    private string? _addRequest;

    private GlobalHostCapabilitiesDto? _host;
    private UniteInventoryDto? _data;
    private GlobalUniteGalleryDto? _gallery;
    private GlobalUniteDto? _unite;
    private UniteBehaviourListDto? _behavioursList;
    private BehaviourResultsDto? _resultsData;
    private FactoryStatusDto? _factory;
    private List<BrainExportTargetDto> _exportTargets =
    [
        .. BrainExportTargets.All.Select(t => new BrainExportTargetDto
        {
            Repo = t.Repo,
            Folder = t.Folder,
            HasAcceptScript = !string.IsNullOrEmpty(t.AcceptScript),
            EngineTestCreatures = string.IsNullOrEmpty(t.AcceptScript) ? [] : t.AcceptCreatures?.ToList(),
            AllowedCreatures = t.AllowedCreatures?.ToList(),
        }),
    ];

    private List<HomeModelRow> _models = [];
    private RadzenDataGrid<HomeModelRow>? _modelsGrid;
    private readonly HashSet<string> _brokenImages = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedModelIds = new(StringComparer.Ordinal);
    private const bool _treeView = true;
    private const bool _showTechnicalDetails = false;
    private string? _openModelMenuId;
    private string _searchText = "";
    private string _homeFilter = "all";
    private bool _batchExportBusy;
    private string? _batchExportProgress;

    private void ToggleModelMenu(string modelId) =>
        _openModelMenuId = string.Equals(_openModelMenuId, modelId, StringComparison.Ordinal) ? null : modelId;

    private List<(HomeModelRow Model, string Repo)> OutdatedRepoExports
    {
        get
        {
            var list = new List<(HomeModelRow, string)>();
            foreach (var model in _models)
            {
                if (!CanOpenExport(model))
                    continue;
                var allowed = ExportTargetReposFor(model.Id).ToHashSet(StringComparer.Ordinal);
                foreach (var repo in DeployedReposForModel(model))
                {
                    if (allowed.Contains(repo) && IsModelBehindInRepo(model, repo))
                        list.Add((model, repo));
                }
            }
            return list;
        }
    }

    private static string BatchUpdateButtonLabel(List<(HomeModelRow Model, string Repo)> behind)
    {
        var repos = behind.Select(x => x.Repo).Distinct(StringComparer.Ordinal).ToList();
        return repos.Count == 1
            ? $"Update {repos[0]} ({behind.Count})"
            : $"Update repos ({behind.Count})";
    }

    private static List<BehaviourTreeNode> DisplayBehaviourNodes(HomeModelRow model) =>
        UniteHomeTree.BuildBehaviourTree(model.AllBehaviours);

    private List<FactoryTrainingDto> ActiveProgressingRuns =>
        _factory?.Training is { Count: > 0 } runs
            ? [.. runs.Where(r => !UniteHomeTree.IsStalledRun(r))
                      .GroupBy(r => $"{r.Creature}__{r.Skill}", StringComparer.OrdinalIgnoreCase)
                      .Select(g => g.OrderByDescending(x => x.Iter ?? -1).First())]
            : [];

    private List<UniteAttentionItem> AttentionItems =>
        UniteHomeTree.BuildAttentionItems(_models, _factory, _host?.IsLocalPc == true);

    private static readonly (string Key, string Label)[] HomeFilters =
    [
        ("all", "All"),
        ("export", "Ready to export"),
        ("training", "Training now"),
        ("untrained", "Untrained"),
    ];

    private List<HomeModelRow> FilteredModels
    {
        get
        {
            IEnumerable<HomeModelRow> query = _models;
            if (!string.IsNullOrWhiteSpace(_searchText))
            {
                var term = _searchText.Trim();
                query = query.Where(m =>
                    m.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || m.Id.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || m.AllBehaviours.Any(b =>
                        b.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                        || (b.Skill?.Contains(term, StringComparison.OrdinalIgnoreCase) == true)));
            }
            query = _homeFilter switch
            {
                "export" => query.Where(CanOpenExport),
                "training" => query.Where(m => m.InProgressItems.Any(i => UniteHomeTree.IsTraining(i) || UniteHomeTree.LiveTrainingFor(i, _factory) is not null)),
                "untrained" => query.Where(m => !m.HasComplete && m.InProgressCount == 0),
                _ => query,
            };
            return [.. query];
        }
    }

    private bool AllModelsShareContract =>
        _models.Count > 0 && _models.All(m => m.Model.Details.Contains("UNITE v4", StringComparison.OrdinalIgnoreCase));

    private bool AllVisibleExpanded
    {
        get
        {
            var visible = FilteredModels;
            return visible.Count > 0 && visible.All(m => _expandedModelIds.Contains(m.Id));
        }
    }

    private async Task ToggleExpandAllModelsAsync()
    {
        if (_modelsGrid is null)
            return;
        var visible = FilteredModels;
        if (AllVisibleExpanded)
        {
            foreach (var row in visible)
            {
                _expandedModelIds.Remove(row.Id);
                if (_modelsGrid.IsRowExpanded(row))
                    await _modelsGrid.ExpandRow(row);
            }
            return;
        }
        foreach (var row in visible)
        {
            _expandedModelIds.Add(row.Id);
            if (!_modelsGrid.IsRowExpanded(row))
                await _modelsGrid.ExpandRow(row);
        }
    }

    private string CompactModelDetails(string? details) =>
        UnitePlainText.CompactModelSummary(details, AllModelsShareContract, false);
    private bool _initialQueryApplied;
    private string? _resolvingBehaviourQuery;

    private bool _loading = true;
    private int _loadCompleted;
    private string _loadDetail = "Fetching models and behaviors…";
    private string? _error;
    private string? _problem;
    private CancellationTokenSource? _loadCts;
    private long _loadVersion;

    // Centered animated preview modal state (5x enlarged thumbnail)
    private AppModal? _previewModal;
    private HomeModelRow? _previewModel;
    private string PreviewModalTitle => _previewModel is null ? "Model preview" : _previewModel.Name;

    // Centered Watch 3D modal state
    private AppModal? _watchModal;
    private UniteInventoryItemDto? _watchItem;
    private string? _watchCorner;
    private int _watchKey;
    private string WatchModalTitle => _watchItem is null ? "Watch 3D" : $"3D · {_watchItem.Name}";

    // Centered Export model modal state
    private AppModal? _exportModal;
    private HomeModelRow? _exportModel;
    private List<string> _packSelectedRepos = [];
    private HashSet<string> _packSelectedBrains = new(StringComparer.Ordinal);
    private HashSet<string> _packSelectedUnpublished = new(StringComparer.Ordinal);
    private bool _packBusy;
    private bool _packDryRun;
    private bool _packRunAccept;
    private BrainAcceptanceDto? _packAcceptance;
    private string? _packProgress;
    private (string ModelId, bool Ok, string Summary, string Details)? _packResult;
    private string ExportModalTitle => _exportModel is null ? "Export model" : $"Export · {_exportModel.Name}";

    // Centered Delete model(s) modal state
    private AppModal? _deleteModelModal;
    private List<HomeModelRow> _deleteTargets = [];
    private bool _deleteBusy;
    private bool _deletingAll;
    private int _playgroundItemCount;
    private string? _deleteProgress;
    private string? _deleteError;
    private string DeleteModalTitle => _deleteTargets.Count <= 1 ? "Delete model" : $"Delete {_deleteTargets.Count} models";

    // Add model / behaviour drawer state
    private AppDrawer? _drawer;
    private DrawerMode _drawerMode;
    private string _drawerTitle = "";
    private int _drawerKey;
    private (string JobId, string ModelId)? _pendingBuild;
    private UniteBehaviourEditRequest? _editForm;
    private string? _editBodyType;
    private bool _editIsNew = true;
    private bool _editRequirementsLocked;

    private string? _statusMessage;
    private string? _busyBehaviourId;
    private CancellationTokenSource? _statusTimer;
    private HubConnection? _hub;
    private bool _disposed;
    private string? _syncedUrl;

    private bool CanImport => _host is { CanImportModels: true };
    private bool CanExport => _host is { CanExportToRepos: true };
    private bool CanComplete => _host is { CanPublish: true } || _resultsData is { CanComplete: true };
    private bool CanQueueTraining => _data?.IsLocalPc == true || _host?.CanTrainCloud == true || _factory is not null;
    private List<string> ExportTargetReposFor(string modelId) =>
    [
        .. _exportTargets
            .Where(t => (t.Repo != "PoRobotTrain" || string.Equals(modelId, UniteCreatures.R1, StringComparison.Ordinal))
                && (t.AllowedCreatures is not { Count: > 0 } allowed
                    || allowed.Any(c => string.Equals(c, "*", StringComparison.Ordinal) || string.Equals(c, modelId, StringComparison.Ordinal))))
            .Select(t => t.Repo),
    ];

    private string? StatusMessage
    {
        get => _statusMessage;
        set
        {
            _statusTimer?.Cancel();
            _statusTimer = null;
            _statusMessage = value;
            if (value is null)
                return;
            Notifications.Notify(new NotificationMessage
            {
                Severity = NotificationSeverity.Success,
                Summary = "UNITE",
                Detail = value,
                Duration = 4500,
            });
            var cts = _statusTimer = new CancellationTokenSource();
            _ = HideStatusLaterAsync(cts.Token);
        }
    }

    private string? CombinedNotice(UniteInventoryDto inv)
    {
        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(_error))
            parts.Add($"{_error} Showing the last snapshot.");
        if (!string.IsNullOrWhiteSpace(inv.Note))
            parts.Add(inv.Note);
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    private void OnHostLoaded(GlobalHostCapabilitiesDto host) => _host = host;

    protected override async Task OnInitializedAsync()
    {
        await LoadAsync();
        await StartSignalRAsync();
    }

    protected override void OnParametersSet() => ApplyQuery();

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_addOpened || string.IsNullOrWhiteSpace(AddQuery) || _data is null || _drawer is null)
            return;
        if (AddQuery == UniteStepper.AddBehaviour)
        {
            _addOpened = true;
            var initialModel = !string.IsNullOrWhiteSpace(ModelQuery)
                ? ModelQuery
                : _models.FirstOrDefault()?.Id ?? GlobalBrainStore.DefaultCreature;
            await OpenAddBehaviourDrawerAsync(initialModel, TitleQuery, TextQuery);
        }
        else if (_host is { } host)
        {
            _addOpened = true;
            if (host.CanImportModels)
                await OpenAddModelDrawerAsync(AddQuery == UniteStepper.AddMesh, TextQuery, RequestQuery);
            else
                _problem = host.ImportUnavailableReason ?? "Models cannot be added on this host.";
        }
        if (!_addOpened)
            return;
        SyncUrl();
        StateHasChanged();
    }

    private async Task HideStatusLaterAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(StatusSeconds), ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (_disposed)
            return;
        await InvokeAsync(() =>
        {
            _statusMessage = null;
            StateHasChanged();
        });
    }

    private void ApplyQuery()
    {
        if (_data is null)
            return;
        if (!string.IsNullOrWhiteSpace(BehaviourQuery))
        {
            if (_watchItem is { } watching && string.Equals(watching.BehaviourId, BehaviourQuery, StringComparison.Ordinal))
                return;
            var corner = string.IsNullOrWhiteSpace(CornerQuery) ? null : CornerQuery;
            var match = _models.SelectMany(m => m.CompleteBehaviours)
                .FirstOrDefault(i => string.Equals(i.Id, BehaviourQuery, StringComparison.Ordinal)
                    || string.Equals(i.BehaviourId, BehaviourQuery, StringComparison.Ordinal));
            if (match is not null)
            {
                _ = OpenWatchModalAsync(match, corner);
                return;
            }
            if (!string.Equals(_resolvingBehaviourQuery, BehaviourQuery, StringComparison.Ordinal))
                _ = ResolveAndOpenBehaviourAsync(BehaviourQuery, corner);
            return;
        }
        if (!string.IsNullOrWhiteSpace(ItemQuery))
        {
            var match = _models.SelectMany(m => m.CompleteBehaviours)
                .FirstOrDefault(i => ItemKey(i) == ItemQuery)
                ?? _data.Items.FirstOrDefault(i => ItemKey(i) == ItemQuery);
            if (match is not null)
                _ = OpenWatchModalAsync(match, string.IsNullOrWhiteSpace(CornerQuery) ? null : CornerQuery);
        }
    }

    private async Task ResolveAndOpenBehaviourAsync(string behaviourId, string? corner)
    {
        _resolvingBehaviourQuery = behaviourId;
        try
        {
            var detail = await Api.GetBehaviourAsync(behaviourId);
            if (_disposed)
                return;
            if (detail is not null)
            {
                var candidate = detail.Candidates.FirstOrDefault();
                var latestVersion = detail.Versions.FirstOrDefault();
                var policySha = candidate?.PolicySha256 ?? latestVersion?.PolicySha256 ?? "";
                var isComplete = detail.Behaviour.Status == BehaviourStatuses.Complete;
                var item = new UniteInventoryItemDto
                {
                    Category = UniteInventoryCategories.Behaviour,
                    CategoryLabel = "Behaviour",
                    Id = detail.Behaviour.Id,
                    BehaviourId = detail.Behaviour.Id,
                    Name = detail.Behaviour.Title,
                    ModelId = UniteCreatures.OrDefault(detail.Behaviour.Creature),
                    Skill = detail.Behaviour.Skill,
                    PolicySha256 = policySha,
                    PublishedSha256 = isComplete ? (latestVersion?.PolicySha256 ?? "") : "",
                    PublishedBrain = isComplete ? (latestVersion?.BrainName ?? "") : "",
                    Status = BehaviourStatuses.Label(detail.Behaviour.Status),
                    Tone = isComplete ? "good" : "info",
                    Details = candidate is not null
                        ? $"{detail.Behaviour.Skill} · candidate {TextFormat.ShortSha(candidate.PolicySha256)}"
                        : detail.Behaviour.Skill,
                    Corners = candidate?.Corners is { Count: > 0 } corners
                        ? new Dictionary<string, bool>(corners, StringComparer.Ordinal)
                        : [],
                };
                await OpenWatchModalAsync(item, corner);
                return;
            }

            var fallback = _data?.Items.FirstOrDefault(i =>
                (string.Equals(i.Id, behaviourId, StringComparison.Ordinal)
                    || string.Equals(i.BehaviourId, behaviourId, StringComparison.Ordinal))
                && !string.IsNullOrWhiteSpace(UniteHomeTree.PlayablePolicySha256(i)));
            if (fallback is not null && !_disposed)
                await OpenWatchModalAsync(fallback, corner);
        }
        catch (Exception) when (_disposed)
        {
            // Page left while resolving.
        }
        catch (Exception ex)
        {
            _problem = FriendlyError.Describe(ex);
            await InvokeAsync(StateHasChanged);
        }
        finally
        {
            if (string.Equals(_resolvingBehaviourQuery, behaviourId, StringComparison.Ordinal))
                _resolvingBehaviourQuery = null;
        }
    }

    private static string ItemKey(UniteInventoryItemDto item) => $"{item.Category}:{item.Id}";

    private void SyncUrl()
    {
        var url = Nav.GetUriWithQueryParameters(new Dictionary<string, object?>
        {
            ["model"] = _watchItem is { ModelId.Length: > 0 } ? _watchItem.ModelId : null,
            ["behaviour"] = _watchItem is { BehaviourId.Length: > 0 } ? _watchItem.BehaviourId : null,
            ["item"] = _watchItem is { BehaviourId.Length: 0 } ? ItemKey(_watchItem) : null,
            ["corner"] = _watchItem is null || string.IsNullOrWhiteSpace(_watchCorner) ? null : _watchCorner,
            ["add"] = null,
            ["request"] = null,
            ["title"] = null,
            ["text"] = null,
        });
        if (string.Equals(url, _syncedUrl ?? Nav.Uri, StringComparison.Ordinal))
            return;
        _syncedUrl = url;
        _ = SafeJsInterop.TryInvokeVoidAsync(JS, "history.replaceState", null, "", url);
    }

    private async Task StartSignalRAsync()
    {
        try
        {
            _hub = new HubConnectionBuilder()
                .WithUrl(Nav.ToAbsoluteUri("/hubs/refresh"))
                .WithAutomaticReconnect()
                .Build();
            _hub.On<System.Text.Json.JsonElement>("TrainingUpdated", msg => InvokeAsync(async () =>
            {
                if (_disposed)
                    return;
                if (TryPatchLiveProgress(msg))
                    return;
                Api.InvalidateGlobal();
                await LoadAsync();
            }));
            _hub.Reconnecting += _ => InvokeAsync(StateHasChanged);
            _hub.Reconnected += _ => InvokeAsync(StateHasChanged);
            _hub.Closed += _ => InvokeAsync(StateHasChanged);
            await _hub.StartAsync();
            await InvokeAsync(StateHasChanged);
        }
        catch (Exception)
        {
            // Non-fatal: the header's Refresh shows while the connection is down.
        }
    }

    private bool TryPatchLiveProgress(System.Text.Json.JsonElement msg)
    {
        if (msg.ValueKind != System.Text.Json.JsonValueKind.Object)
            return false;
        if (!msg.TryGetProperty("kind", out var kindEl) || !string.Equals(kindEl.GetString(), "progress", StringComparison.Ordinal))
            return false;
        // Pre-iter-1 progress ticks (compiling/starting) have no percentage yet: skip without triggering full reloads.
        if (_data is null || !msg.TryGetProperty("progressPercent", out var pctEl) || pctEl.ValueKind != System.Text.Json.JsonValueKind.Number)
            return true;

        var runId = msg.TryGetProperty("runId", out var rEl) ? rEl.GetString() : null;
        var behId = msg.TryGetProperty("behaviourId", out var bEl) ? bEl.GetString() : null;
        var pct = pctEl.GetDouble();
        var iter = msg.TryGetProperty("iter", out var iEl) && iEl.ValueKind == System.Text.Json.JsonValueKind.Number ? iEl.GetInt64() : (long?)null;
        var total = msg.TryGetProperty("totalIters", out var tEl) && tEl.ValueKind == System.Text.Json.JsonValueKind.Number ? tEl.GetInt64() : (long?)null;
        var steps = msg.TryGetProperty("envSteps", out var sEl) && sEl.ValueKind == System.Text.Json.JsonValueKind.Number ? sEl.GetInt64() : (long?)null;
        var epSec = msg.TryGetProperty("episodeSeconds", out var epEl) && epEl.ValueKind == System.Text.Json.JsonValueKind.Number ? epEl.GetDouble() : (double?)null;
        var falls = msg.TryGetProperty("fallsPerMinute", out var fEl) && fEl.ValueKind == System.Text.Json.JsonValueKind.Number ? fEl.GetDouble() : (double?)null;

        static void PatchItem(UniteInventoryItemDto item, double pct, long? steps, double? epSec, double? falls)
        {
            item.ProgressPercent = pct;
            if (steps is not null)
                item.EnvSteps = steps;
            if (epSec is not null)
                item.EpisodeSeconds = epSec;
            if (falls is not null)
                item.FallsPerMinute = falls;
            if (item.Status.StartsWith("Running", StringComparison.OrdinalIgnoreCase))
                item.Status = $"Running · {Math.Round(pct):0}%";
        }

        var patched = false;
        foreach (var item in _data.Items)
        {
            if ((!string.IsNullOrWhiteSpace(runId) && string.Equals(item.Id, runId, StringComparison.Ordinal))
                || (!string.IsNullOrWhiteSpace(behId) && string.Equals(item.BehaviourId, behId, StringComparison.Ordinal)))
            {
                PatchItem(item, pct, steps, epSec, falls);
                patched = true;
            }
        }
        foreach (var item in _models.SelectMany(m => m.AllBehaviours))
        {
            if ((!string.IsNullOrWhiteSpace(runId) && string.Equals(item.Id, runId, StringComparison.Ordinal))
                || (!string.IsNullOrWhiteSpace(behId) && string.Equals(item.BehaviourId, behId, StringComparison.Ordinal)))
            {
                PatchItem(item, pct, steps, epSec, falls);
                patched = true;
            }
        }
        if (_factory is { Training.Count: > 0 })
        {
            foreach (var run in _factory.Training)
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
        // Patch in-place without RebuildModels() so RadzenDataGrid preserves row identity and keeps expanded rows open.
        StateHasChanged();
        return true;
    }

    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        _loadCts = cts;
        var ct = cts.Token;

        _loading = true;
        _loadCompleted = 0;
        _loadDetail = "Fetching models and behaviors…";
        _error = null;
        try
        {
            var pending = new HashSet<string>(StringComparer.Ordinal) { "models", "previews", "behaviors", "catalog", "export targets" };
            async Task<T> TrackAsync<T>(Task<T> task, string label)
            {
                var result = await task;
                if (version != _loadVersion || _disposed)
                    return result;
                _loadCompleted++;
                pending.Remove(label);
                _loadDetail = pending.Count > 0
                    ? $"{_loadCompleted}/{LoadTotalSteps} · finishing {string.Join(", ", pending)}…"
                    : "Building grid…";
                if (_data is null)
                    await InvokeAsync(StateHasChanged);
                return result;
            }

            var invTask = TrackAsync(Api.GetGlobalInventoryAsync(ct), "models");
            var galTask = TrackAsync(Api.GetGlobalUniteGalleryAsync(ct), "previews");
            var behTask = TrackAsync(Api.GetGlobalBehavioursAsync(ct), "behaviors");
            var uniteTask = TrackAsync(Api.GetGlobalUniteAsync(ct), "catalog");
            var resultsTask = TrackAsync(LoadResultsQuietlyAsync(ct), "export targets");
            var factoryTask = LoadFactoryQuietlyAsync(ct);
            var playgroundTask = LoadPlaygroundCountQuietlyAsync(ct);

            var inv = await invTask;
            var gal = await galTask;
            var beh = await behTask;
            var unite = await uniteTask;
            var results = await resultsTask;
            var factory = await factoryTask;
            var pgCount = await playgroundTask;

            if (version != _loadVersion || ct.IsCancellationRequested || _disposed)
                return;

            _data = inv;
            _gallery = gal;
            _behavioursList = beh;
            _unite = unite;
            _resultsData = results;
            _factory = factory;
            _playgroundItemCount = pgCount;
            if (_resultsData is { Targets.Count: > 0 } res)
                _exportTargets = [.. res.Targets];

            RebuildModels();
            await RestoreExpandedRowsAsync();
        }
        catch (OperationCanceledException) when (version != _loadVersion || _disposed)
        {
            // Superseded by a newer load or page disposal.
        }
        catch (Exception ex)
        {
            if (version == _loadVersion && !_disposed)
                _error = FriendlyError.Describe(ex);
        }
        finally
        {
            if (version == _loadVersion)
                _loading = false;
        }
    }

    private async Task<BehaviourResultsDto?> LoadResultsQuietlyAsync(CancellationToken ct)
    {
        try
        {
            return await Api.GetResultsAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return _resultsData;
        }
    }

    private async Task<int> LoadPlaygroundCountQuietlyAsync(CancellationToken ct)
    {
        try
        {
            var pg = await Api.GetPlaygroundAsync(ct);
            return pg is null ? 0 : pg.Brains.Count + pg.Models.Count;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return _playgroundItemCount;
        }
    }

    private async Task<FactoryStatusDto?> LoadFactoryQuietlyAsync(CancellationToken ct)
    {
        try
        {
            return await Api.GetFactoryAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return _factory;
        }
    }

    private void RebuildModels()
    {
        if (_data is null)
        {
            _models = [];
            return;
        }

        _models = UniteHomeTree.BuildHomeModels(_data.Items, _factory?.Training);
        _expandedModelIds.IntersectWith(_models.Select(m => m.Id));

        if (!_initialQueryApplied)
        {
            _initialQueryApplied = true;
            ApplyQuery();
        }

        if (_watchItem is not null)
        {
            var refreshed = _models.SelectMany(m => m.AllBehaviours)
                .FirstOrDefault(i => i.Category == _watchItem.Category && i.Id == _watchItem.Id);
            if (refreshed is not null)
            {
                _watchItem = refreshed;
            }
            else if (_watchItem.Category == UniteInventoryCategories.Behaviour
                     && _data.Items.Any(i => i.Category == UniteInventoryCategories.Behaviour
                         && (string.Equals(i.Id, _watchItem.Id, StringComparison.Ordinal)
                             || (!string.IsNullOrWhiteSpace(_watchItem.BehaviourId)
                                 && string.Equals(i.BehaviourId, _watchItem.BehaviourId, StringComparison.Ordinal)))))
            {
                // Keep watching an unfinished candidate behavior across background refreshes.
            }
            else
            {
                _watchItem = null;
                _watchModal?.Close();
            }
        }

        if (_exportModel is not null)
        {
            _exportModel = _models.FirstOrDefault(m => string.Equals(m.Id, _exportModel.Id, StringComparison.Ordinal));
            if (_exportModel is null || !CanOpenExport(_exportModel))
                _exportModal?.Close();
        }

        if (_deleteTargets.Count > 0 && !_deleteBusy)
        {
            var byId = _models.ToDictionary(m => m.Id, StringComparer.Ordinal);
            _deleteTargets = [.. _deleteTargets.Where(t => byId.ContainsKey(t.Id)).Select(t => byId[t.Id])];
            if (_deleteTargets.Count == 0)
                _deleteModelModal?.Close();
        }
    }

    private bool CanOpenExport(HomeModelRow model) =>
        model.HasComplete && (AvailablePackBrains(model.Id).Count > 0 || UnpublishedReadyBehaviours(model.Id).Count > 0);

    private void OnModelRowExpand(HomeModelRow model) => _expandedModelIds.Add(model.Id);

    private void OnModelRowCollapse(HomeModelRow model) => _expandedModelIds.Remove(model.Id);

    private async Task RestoreExpandedRowsAsync()
    {
        if (_modelsGrid is null || _expandedModelIds.Count == 0)
            return;
        StateHasChanged();
        await Task.Yield();
        foreach (var row in _models)
        {
            if (_expandedModelIds.Contains(row.Id) && !_modelsGrid.IsRowExpanded(row))
                await _modelsGrid.ExpandRow(row);
        }
    }

    private async Task OnModelRowClickAsync(DataGridRowMouseEventArgs<HomeModelRow> args)
    {
        if (args.Data is { } model && _modelsGrid is not null)
            await _modelsGrid.ExpandRow(model);
    }

    private static void OnModelRowRender(RowRenderEventArgs<HomeModelRow> args)
    {
        if (args.Data is null)
            return;
        args.Expandable = true;
        args.Attributes["class"] = "is-expandable-row";
    }

    private static bool CanWatchIn3D(UniteInventoryItemDto item) =>
        UniteHomeTree.CanWatchIn3D(item);

    private UniteInventoryItemDto? FindBaseBehaviourItem(UniteInventoryItemDto item, string baseName)
    {
        if (string.IsNullOrWhiteSpace(item.ModelId) || string.IsNullOrWhiteSpace(baseName))
            return null;
        var model = _models.FirstOrDefault(m => string.Equals(m.Id, item.ModelId, StringComparison.OrdinalIgnoreCase));
        if (model is null)
            return null;
        var target = baseName.Trim();
        var slug = target.ToLowerInvariant().Replace(' ', '_');
        return model.AllBehaviours
            .Where(b => !string.Equals(b.Id, item.Id, StringComparison.OrdinalIgnoreCase))
            .Where(b => string.Equals(b.Name, target, StringComparison.OrdinalIgnoreCase)
                || string.Equals(b.Skill, slug, StringComparison.OrdinalIgnoreCase)
                || string.Equals(b.Skill?.Replace('_', ' '), target, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(CanWatchIn3D)
            .ThenByDescending(UniteHomeTree.IsCompleteBehaviour)
            .FirstOrDefault();
    }

    private string BaseBehaviourHref(UniteInventoryItemDto item, string baseName, UniteInventoryItemDto? baseItem)
    {
        if (baseItem is not null)
        {
            var pos = UniteHomeTree.QueuePosition(baseItem, _factory);
            if (UniteHomeTree.FactoryLink(baseItem, pos) is { Length: > 0 } link)
                return link;
            if (!string.IsNullOrWhiteSpace(baseItem.BehaviourId))
                return $"/global/factory?model={Uri.EscapeDataString(item.ModelId)}&behaviour={Uri.EscapeDataString(baseItem.BehaviourId)}";
        }
        var slug = baseName.Trim().ToLowerInvariant().Replace(' ', '_');
        return $"/global/factory?model={Uri.EscapeDataString(item.ModelId)}&skill={Uri.EscapeDataString(slug)}";
    }

    private bool IsBehaviourActionBusy(UniteInventoryItemDto item) =>
        !string.IsNullOrWhiteSpace(_busyBehaviourId)
        && string.Equals(_busyBehaviourId, item.BehaviourId, StringComparison.Ordinal);

    private UniteInventoryItemDto? _missingRewardBehaviour;

    private string SuggestedBuiltInReward(UniteInventoryItemDto item)
    {
        var bodyType = _unite?.Creatures.FirstOrDefault(c => string.Equals(c.Id, item.ModelId, StringComparison.OrdinalIgnoreCase))?.Kind;
        return BehaviourSkills.MatchBuiltIn(item.Name, bodyType)?.Id
            ?? BehaviourSkills.DefaultBuiltInForBodyType(bodyType);
    }

    private async Task UseBuiltInRewardAndStartAsync(UniteInventoryItemDto item)
    {
        if (_busyBehaviourId is not null || string.IsNullOrWhiteSpace(item.BehaviourId))
            return;
        var beh = _behavioursList?.Behaviours.FirstOrDefault(b => string.Equals(b.Id, item.BehaviourId, StringComparison.Ordinal));
        if (beh is null)
            return;

        _busyBehaviourId = item.BehaviourId;
        _problem = null;
        _missingRewardBehaviour = null;
        StateHasChanged();
        try
        {
            var fallbackSkill = SuggestedBuiltInReward(item);
            var update = new UniteBehaviourEditRequest
            {
                Id = beh.Id,
                Creature = UniteCreatures.OrDefault(beh.Creature),
                Skill = fallbackSkill,
                Title = beh.Title,
                Requirements = beh.Requirements,
                Importance = beh.Importance,
                Queued = true,
                MinTrainingHours = beh.MinTrainingHours,
                ParentSkill = beh.ParentSkill,
                HardenExtraTime = beh.HardenExtraTime,
                UseSuperMimic = beh.UseSuperMimic,
                UseLoRaPeft = beh.UseLoRaPeft,
                UseAmpStyle = beh.UseAmpStyle,
            };
            var (saved, saveProblem) = await Api.SaveBehaviourAsync(update, isNew: false);
            if (saved is null)
            {
                _problem = saveProblem ?? $"Could not switch {item.Name} to built-in '{fallbackSkill}'.";
                return;
            }
            _busyBehaviourId = null;
            await RestartBehaviourRowAsync(item);
        }
        catch (Exception ex)
        {
            _problem = $"Could not switch {item.Name} to built-in reward: {ex.Message}";
        }
        finally
        {
            _busyBehaviourId = null;
            StateHasChanged();
        }
    }

    private async Task RestartBehaviourRowAsync(UniteInventoryItemDto item)
    {
        if (_busyBehaviourId is not null || string.IsNullOrWhiteSpace(item.BehaviourId))
            return;
        _busyBehaviourId = item.BehaviourId;
        _problem = null;
        _missingRewardBehaviour = null;
        StateHasChanged();
        try
        {
            // Host-aware Start: on localhost, launch local training directly instead of calling the Azure-only Software Factory endpoint.
            if (_host?.IsLocalPc == true && _host.CanTrainLaptop)
            {
                var resp = await Api.TrainBehaviourAsync(item.BehaviourId, new BehaviourTrainRequest
                {
                    Target = TrainingTargets.Laptop,
                    Quick = true,
                });
                if (!resp.Ok)
                {
                    var msg = string.IsNullOrWhiteSpace(resp.Output) ? $"Could not start local training for {item.Name}." : GlobalFormat.FirstLine(resp.Output);
                    _problem = msg;
                    if (msg.Contains("needs code", StringComparison.OrdinalIgnoreCase) || msg.Contains("no trainer reward", StringComparison.OrdinalIgnoreCase))
                        _missingRewardBehaviour = item;
                    return;
                }
                if (!string.IsNullOrWhiteSpace(item.ModelId))
                    _expandedModelIds.Add(item.ModelId);
                StatusMessage = $"Started local training for {item.Name}.";
                Api.InvalidateGlobal();
                await LoadAsync();
                return;
            }

            var (status, problem) = await Api.RestartFactoryBehaviourAsync(item.BehaviourId);
            if (problem is not null)
            {
                _problem = problem;
                return;
            }
            if (status is not null)
                _factory = status;
            if (!string.IsNullOrWhiteSpace(item.ModelId))
                _expandedModelIds.Add(item.ModelId);
            StatusMessage = $"Queued {item.Name} at #1 in Software Factory — checking training lanes now.";
            await LoadAsync();
        }
        catch (Exception ex)
        {
            _problem = $"Could not start {item.Name}: {ex.Message}";
        }
        finally
        {
            _busyBehaviourId = null;
            StateHasChanged();
        }
    }

    private async Task CompleteBehaviourRowAsync(UniteInventoryItemDto item)
    {
        if (_busyBehaviourId is not null || string.IsNullOrWhiteSpace(item.BehaviourId) || string.IsNullOrWhiteSpace(item.PolicySha256))
            return;
        _busyBehaviourId = item.BehaviourId;
        _problem = null;
        StateHasChanged();
        try
        {
            var res = await Api.CompleteBehaviourAsync(item.BehaviourId, item.PolicySha256);
            if (!res.Ok)
            {
                _problem = string.IsNullOrWhiteSpace(res.Output) ? $"Could not mark {item.Name} Complete." : res.Output;
                return;
            }
            StatusMessage = $"{item.Name} is now Complete ({res.BrainName ?? "published"}) and ready to view in 3D.";
            await LoadAsync();
        }
        catch (Exception ex)
        {
            _problem = $"Could not complete {item.Name}: {ex.Message}";
        }
        finally
        {
            _busyBehaviourId = null;
            StateHasChanged();
        }
    }

    private async Task OnBehaviorRowClickAsync(UniteInventoryItemDto? item)
    {
        if (item is not null && CanWatchIn3D(item))
            await OpenWatchModalAsync(item);
    }

    private async Task OpenWatchModalAsync(UniteInventoryItemDto item, string? corner = null)
    {
        _watchItem = item;
        _watchCorner = corner;
        _watchKey++;
        SyncUrl();
        StateHasChanged();
        if (_watchModal is not null)
            await _watchModal.OpenAsync(WatchModalTitle);
    }

    private void OnWatchModalClosed()
    {
        _watchItem = null;
        _watchCorner = null;
        SyncUrl();
    }

    private async Task OpenExportModalAsync(HomeModelRow model)
    {
        if (!CanOpenExport(model))
            return;
        _exportModel = model;
        var allowed = ExportTargetReposFor(model.Id).ToHashSet(StringComparer.Ordinal);
        _packSelectedRepos = [.. _packSelectedRepos.Where(r => allowed.Contains(r))];
        _packSelectedBrains = [.. PackBrains(model.Id)];
        _packSelectedUnpublished = [.. UnpublishedReadyBehaviours(model.Id).Select(b => b.BehaviourId ?? b.Id).Where(id => !string.IsNullOrWhiteSpace(id))];
        _packProgress = null;
        _packAcceptance = null;
        _packDryRun = false;
        if (_packResult?.ModelId != model.Id)
            _packResult = null;
        StateHasChanged();
        if (_exportModal is not null)
            await _exportModal.OpenAsync(ExportModalTitle);
    }

    private void OnExportModalClosed()
    {
        _exportModel = null;
        _packProgress = null;
    }

    private async Task OpenPreviewModalAsync(HomeModelRow model)
    {
        if (StillUrl(model.Id) is null || _brokenImages.Contains(model.Id))
            return;
        _previewModel = model;
        StateHasChanged();
        if (_previewModal is not null)
            await _previewModal.OpenAsync(PreviewModalTitle);
    }

    private void OnPreviewModalClosed()
    {
        _previewModel = null;
    }

    private string? StillUrl(string modelId)
    {
        var stills = _gallery?.Creatures.FirstOrDefault(c => c.Id == modelId);
        return (stills?.MeshGif ?? stills?.Gif) is { } spin ? GlobalBrainStore.GalleryUrl(spin) : null;
    }

    private static string Noun(int n, string singular) => n == 1 ? singular : singular + "s";

    internal static string Plural(int n, string singular) => $"{n} {Noun(n, singular)}";

    internal static StatusTone ParseTone(string tone) => tone switch
    {
        "good" => StatusTone.Good,
        "info" => StatusTone.Info,
        "warn" => StatusTone.Warn,
        "bad" => StatusTone.Bad,
        _ => StatusTone.Muted,
    };

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _statusTimer?.Cancel();
        _statusTimer?.Dispose();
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
