using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.JSInterop;
using PoPunkouterSoftware.Shared;
using Radzen;

namespace PoPunkouterSoftware.Client;

public partial class GlobalUniteHome
{
    private enum DrawerMode { None, AddModel, EditBehaviour }

    internal sealed record NextStep(string Label, string Icon, ButtonStyle Style, string Tab);

    private sealed record ModelGroup(UniteInventoryItemDto Model, List<UniteInventoryItemDto> Children,
        int BehaviourCount, int RunCount, int BrainCount);

    private sealed record TargetChoice(string Value, string Text);

    private sealed record CountFilter(string Key, string Label, int Count, string? Note = null);

    private static readonly TargetChoice[] QuickTargets =
    [
        new(TrainingTargets.Laptop, TrainingTargets.Label(TrainingTargets.Laptop)),
        new(TrainingTargets.Cloud, TrainingTargets.Label(TrainingTargets.Cloud)),
    ];

    private static readonly double QuickHours = new BehaviourTrainRequest().Hours;
    private const int AppsShown = 3;
    private const int SearchFromModels = 4;
    private const int StatusSeconds = 8;

    [SupplyParameterFromQuery(Name = "model")] public string? ModelQuery { get; set; }
    [SupplyParameterFromQuery(Name = "behaviour")] public string? BehaviourQuery { get; set; }
    [SupplyParameterFromQuery(Name = "tab")] public string? TabQuery { get; set; }
    [SupplyParameterFromQuery(Name = "corner")] public string? CornerQuery { get; set; }

    /// <summary>An item that has no behaviour (a brain without a local model, an orphan run): see <see cref="ItemHref"/>.</summary>
    [SupplyParameterFromQuery(Name = "item")] public string? ItemQuery { get; set; }

    // "Add" links from Training (UniteStepper.AddMeshHref and the others): open the form, filled in, once.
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
    private List<string> _exportRepos = [.. BrainExportTargets.All.Select(t => t.Repo)];

    private List<ModelGroup> _groups = [];
    private List<UniteInventoryItemDto> _unlinked = [];
    private readonly HashSet<string> _expandedModels = new(StringComparer.Ordinal);
    private readonly HashSet<string> _brokenImages = new(StringComparer.Ordinal);
    private bool _initialExpandDone;

    private string _filter = "all";
    private string _search = "";
    private bool _loading = true;
    private const int LoadTotalSteps = 5;
    private int _loadCompleted;
    private string _loadDetail = "Fetching models, behaviours and runs…";
    private string? _error;

    // Selection + Inspector state
    private UniteInventoryItemDto? _selectedItem;
    private string _inspectorTab = UniteStages.Describe;
    private string? _selectedCorner;

    // Centered Live training modal state (from "Open live" in TrainingNowStrip)
    private AppModal? _liveModal;
    private TrainingNowRow? _liveRow;
    private int _liveKey;
    private string LiveModalTitle => _liveRow is null ? "Live training" : $"Live · {_liveRow.Title}";

    // Centered Watch 3D modal state
    private AppModal? _watchModal;
    private UniteInventoryItemDto? _watchItem;
    private string? _watchCorner;
    private int _watchKey;
    private string WatchModalTitle => _watchItem is null ? "Watch 3D" : $"Watch 3D · {_watchItem.Name}";

    // Quick-train, delete & drawer state
    private (string ModelId, string Text)? _modelProblem;
    private (string JobId, string ModelId)? _pendingBuild;
    private readonly Dictionary<string, string> _quickPrompts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _quickTargets = new(StringComparer.Ordinal);
    private string? _quickBusyModel;
    private string? _rowTrainBusy;

    private readonly HashSet<string> _allAppsModels = new(StringComparer.Ordinal);
    private string? _confirmDeleteModel;

    /// <summary>The behaviour whose row Delete icon was clicked (owner, 2026-12-11): asked once more under its model.</summary>
    private (string ModelId, string BehaviourId, string Name)? _confirmDeleteBehaviour;

    /// <summary>The model whose Copy pack panel is open (owner, 2026-12-11): the model and every behaviour's brain, to Unreal GitHub repos.</summary>
    private string? _packModel;
    private List<string> _packSelectedRepos = [];
    private bool _packAccept;
    private bool _packBusy;
    private string? _packProgress;
    private (string ModelId, bool Ok, string Summary, string Details)? _packResult;
    private bool _deleting;
    private string? _statusMessage;
    private CancellationTokenSource? _statusTimer;
    private string? _deleteProblem;

    private AppDrawer? _drawer;
    private DrawerMode _drawerMode;
    private string _drawerTitle = "";
    private int _drawerKey;
    private UniteBehaviourDto? _editingBehaviour;
    private UniteBehaviourEditRequest? _editForm;
    private string? _editBodyType;

    private HubConnection? _hub;
    private bool _disposed;
    private string? _syncedUrl;

    private bool CanImport => _host is { CanImportModels: true };
    private bool CanDeleteModels => _host is { CanDeleteModels: true };
    private bool CanPublish => _host is { CanPublish: true };
    private bool CanExport => _host is { CanExportToRepos: true };
    private bool CanTrainLaptop => _host is { CanTrainLaptop: true };
    private string DefaultQuickTarget => UniteTrainingDefaults.Target(CanTrainLaptop, _host is { IsArm64: true });
    private TargetChoice[] AvailableQuickTargets => CanTrainLaptop ? QuickTargets : [QuickTargets[1]];
    private List<string> UnrealExportRepos => [.. _exportRepos.Where(r => r.EndsWith("Unreal", StringComparison.Ordinal))];

    private List<UniteInventoryItemDto> RunningRuns =>
        _data?.Items.Where(i => i.Category == UniteInventoryCategories.Training && i.Status.StartsWith("Running", StringComparison.OrdinalIgnoreCase)).ToList() ?? [];

    private List<FactoryQueueDto> QueuedItems =>
        _factory?.Queue.Where(q => q.CanMove).ToList() ?? [];

    private int? QueueRankOf(UniteInventoryItemDto item)
    {
        if (item.Category != UniteInventoryCategories.Behaviour || string.IsNullOrWhiteSpace(item.BehaviourId))
            return null;
        if (item.Status.StartsWith("Training", StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.Status, "Complete", StringComparison.OrdinalIgnoreCase))
            return null;
        var q = QueuedItems;
        var id = $"behaviour:{item.BehaviourId}";
        for (var i = 0; i < q.Count; i++)
        {
            if (string.Equals(q[i].Id, id, StringComparison.Ordinal)
                || string.Equals(q[i].Behaviour, item.BehaviourId, StringComparison.Ordinal))
                return i + 1;
        }
        return null;
    }

    private UniteBehaviourDto? SelectedBehaviour =>
        _selectedItem is { BehaviourId.Length: > 0 } sel ? _behavioursList?.Behaviours.FirstOrDefault(b => b.Id == sel.BehaviourId) : null;

    private bool ShowAutopilotStrip => Autopilot.HasState
        && !(_selectedItem is { BehaviourId.Length: > 0 } sel && Autopilot.IsFor(sel.BehaviourId) && _inspectorTab == UniteStages.Train);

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
            var cts = _statusTimer = new CancellationTokenSource();
            _ = HideStatusLaterAsync(cts.Token);
        }
    }

    private string? CombinedNotice(UniteInventoryDto inv)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(_error))
            parts.Add($"{_error} Showing the last snapshot.");
        if (_host?.LaptopTrainingNote is { Length: > 0 } platformNote)
            parts.Add(platformNote);
        if (!string.IsNullOrWhiteSpace(inv.Note))
            parts.Add(inv.Note);
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    private IEnumerable<CountFilter> CountFilters(UniteInventoryDto inv)
    {
        var runNote = inv.RunningTrainingCount > 0 ? $"{inv.RunningTrainingCount} running"
            : inv.OrphanRunCount > 0 ? $"{inv.OrphanRunCount} orphan" : null;
        var brainNote = inv.PublishedBrainCount == 0 ? null
            : inv.DeployedBrainCount == inv.PublishedBrainCount ? "all deployed" : $"{inv.DeployedBrainCount} deployed";
        CountFilter[] all =
        [
            new("all", "All", inv.Items.Count),
            new(UniteInventoryCategories.Model, Noun(inv.ModelCount, "Model"), inv.ModelCount),
            new(UniteInventoryCategories.GeneratedObject, Noun(inv.GeneratedObjectCount, "Generated object"), inv.GeneratedObjectCount),
            new(UniteInventoryCategories.Behaviour, Noun(inv.BehaviourCount, "Behaviour"), inv.BehaviourCount),
            new(UniteInventoryCategories.Training, Noun(inv.TrainingRunCount, "Training run"), inv.TrainingRunCount, runNote),
            new(UniteInventoryCategories.Brain, Noun(inv.PublishedBrainCount, "Brain"), inv.PublishedBrainCount, brainNote),
            new(UniteInventoryCategories.Skill, Noun(inv.SkillCount, "AI skill"), inv.SkillCount),
        ];
        return all.Where(f => f.Key == "all" || f.Count > 0 || f.Key == _filter);
    }

    private bool ShowSearch(UniteInventoryDto inv) =>
        inv.ModelCount + inv.GeneratedObjectCount > SearchFromModels
        || !string.IsNullOrWhiteSpace(_search)
        || _filter is "deployed" or "unused";

    private bool CanDeleteModel(UniteInventoryItemDto m) =>
        m.Id != GlobalBrainStore.DefaultCreature
        && (CanDeleteModels || (_host is { CanDeleteCloudModels: true } h && h.CloudModels.Contains(m.Id)));

    private void OnHostLoaded(GlobalHostCapabilitiesDto host) => _host = host;

    protected override async Task OnInitializedAsync()
    {
        Autopilot.Changed += OnAutopilotChanged;
        Autopilot.InventoryChanged += OnAutopilotInventoryChanged;
        await LoadAsync();
        await StartSignalRAsync();
    }

    protected override void OnParametersSet() => ApplyQuery();

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // Waits for the inventory and, for a model, for what this host can do.
        if (_addOpened || string.IsNullOrWhiteSpace(AddQuery) || _data is null || _drawer is null)
            return;
        if (AddQuery == UniteStepper.AddBehaviour)
        {
            _addOpened = true;
            await OpenAddBehaviourDrawerAsync(GlobalBrainStore.DefaultCreature, TitleQuery, TextQuery);
        }
        else if (_host is { } host)
        {
            _addOpened = true;
            if (host.CanImportModels)
                await OpenAddModelDrawerAsync(AddQuery == UniteStepper.AddMesh, TextQuery, RequestQuery);
            else
                _deleteProblem = host.ImportUnavailableReason ?? "Models cannot be added on this host.";
        }
        if (!_addOpened)
            return;
        SyncUrl();
        StateHasChanged();
    }

    private void OnAutopilotChanged() => _ = InvokeAsync(StateHasChanged);

    private void OnAutopilotInventoryChanged() => _ = InvokeAsync(async () =>
    {
        if (_disposed)
            return;
        Api.InvalidateGlobal();
        await LoadAsync();
        StateHasChanged();
    });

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
        if (string.IsNullOrWhiteSpace(BehaviourQuery))
        {
            ApplyItemQuery(_data);
            return;
        }
        if ((_selectedItem is { } open && string.Equals(open.BehaviourId, BehaviourQuery, StringComparison.Ordinal))
            || (_watchItem is { } watching && string.Equals(watching.BehaviourId, BehaviourQuery, StringComparison.Ordinal)))
            return;
        var row = _data.Items.FirstOrDefault(i => i.Category == UniteInventoryCategories.Behaviour
            && string.Equals(i.Id, BehaviourQuery, StringComparison.Ordinal));
        if (row is null)
            return;
        _expandedModels.Add(row.ModelId);
        var tab = UniteStages.IsKnown(TabQuery) ? TabQuery! : UniteStages.Next(row);
        var corner = string.IsNullOrWhiteSpace(CornerQuery) ? null : CornerQuery;
        if (tab == UniteStages.Test)
        {
            _ = OpenWatchModalAsync(row, corner);
            return;
        }
        _selectedItem = row;
        _inspectorTab = tab;
        _selectedCorner = corner;
    }

    private void ApplyItemQuery(UniteInventoryDto data)
    {
        if (string.IsNullOrWhiteSpace(ItemQuery) || ((_watchItem ?? _selectedItem) is { } open && ItemKey(open) == ItemQuery))
            return;
        if (data.Items.FirstOrDefault(i => ItemKey(i) == ItemQuery) is { } row)
            SelectItem(row, UniteStages.IsKnown(TabQuery) ? TabQuery! : NextStepFor(row).Tab);
    }

    private static string ItemKey(UniteInventoryItemDto item) => $"{item.Category}:{item.Id}";

    /// <summary>The address that opens an item here at a stage; Brains uses it for items without a local model.</summary>
    internal static string ItemHref(UniteInventoryItemDto item, string tab) => UniteStepper.ItemHref(item.Category, item.Id, tab);

    private void SyncUrl()
    {
        var sel = _watchItem ?? _selectedItem;
        var tab = _watchItem is not null ? UniteStages.Test : _inspectorTab;
        var corner = _watchItem is not null ? _watchCorner : _selectedCorner;
        var url = Nav.GetUriWithQueryParameters(new Dictionary<string, object?>
        {
            ["model"] = sel is { ModelId.Length: > 0 } ? sel.ModelId : null,
            ["behaviour"] = sel is { BehaviourId.Length: > 0 } ? sel.BehaviourId : null,
            ["item"] = sel is { BehaviourId.Length: 0, Category: not (UniteInventoryCategories.Model or UniteInventoryCategories.GeneratedObject) } ? ItemKey(sel) : null,
            ["tab"] = sel is null ? null : tab,
            ["corner"] = sel is null || string.IsNullOrWhiteSpace(corner) ? null : corner,
            // An "add" link is used up once its form is open: a reload must not open it again.
            ["add"] = null,
            ["request"] = null,
            ["title"] = null,
            ["text"] = null,
        });
        if (string.Equals(url, _syncedUrl ?? Nav.Uri, StringComparison.Ordinal))
            return;
        _syncedUrl = url;
        _ = JS.InvokeVoidAsync("history.replaceState", null, "", url).AsTask();
    }

    private async Task StartSignalRAsync()
    {
        try
        {
            _hub = new HubConnectionBuilder()
                .WithUrl(Nav.ToAbsoluteUri("/hubs/refresh"))
                .WithAutomaticReconnect()
                .Build();
            _hub.On<object>("TrainingUpdated", _ => InvokeAsync(async () =>
            {
                if (!_disposed)
                    await LoadAsync();
            }));
            // The header shows Refresh only while this connection is down, so re-render when it changes.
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

    private async Task LoadAsync()
    {
        _loading = true;
        _loadCompleted = 0;
        _loadDetail = "Fetching models, behaviours and runs…";
        _error = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var pending = new HashSet<string>(StringComparer.Ordinal) { "models & runs", "previews", "behaviours", "catalog", "deployments" };
            async Task<T> TrackAsync<T>(Task<T> task, string label)
            {
                var result = await task;
                _loadCompleted++;
                pending.Remove(label);
                _loadDetail = pending.Count > 0
                    ? $"{_loadCompleted}/{LoadTotalSteps} · finishing {string.Join(", ", pending)}…"
                    : "Building workspace…";
                if (_data is null)
                    await InvokeAsync(StateHasChanged);
                return result;
            }

            var invTask = TrackAsync(Api.GetGlobalInventoryAsync(cts.Token), "models & runs");
            var galTask = TrackAsync(Api.GetGlobalUniteGalleryAsync(cts.Token), "previews");
            var behTask = TrackAsync(Api.GetGlobalBehavioursAsync(cts.Token), "behaviours");
            var uniteTask = TrackAsync(Api.GetGlobalUniteAsync(cts.Token), "catalog");
            var resultsTask = TrackAsync(Api.GetResultsAsync(cts.Token), "deployments");
            var factoryTask = LoadFactoryQuietlyAsync(cts.Token);

            _data = await invTask;
            _gallery = await galTask;
            _behavioursList = await behTask;
            _unite = await uniteTask;
            _resultsData = await resultsTask;
            _factory = await factoryTask;
            if (_resultsData is { Targets.Count: > 0 } res)
                _exportRepos = [.. res.Targets.Select(t => t.Repo)];

            RebuildTree();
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

    private void SetFilter(string key)
    {
        _filter = key;
        RebuildTree();
    }

    private void ToggleExpand(string modelId)
    {
        if (!_expandedModels.Add(modelId))
            _expandedModels.Remove(modelId);
    }

    private void RebuildTree()
    {
        if (_data is null)
        {
            _groups = [];
            _unlinked = [];
            return;
        }

        var term = (_search ?? "").Trim();
        bool MatchesSearch(UniteInventoryItemDto i) =>
            term.Length == 0
            || i.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
            || i.Id.Contains(term, StringComparison.OrdinalIgnoreCase)
            || i.ModelId.Contains(term, StringComparison.OrdinalIgnoreCase)
            || i.CategoryLabel.Contains(term, StringComparison.OrdinalIgnoreCase)
            || i.Status.Contains(term, StringComparison.OrdinalIgnoreCase)
            || i.Where.Contains(term, StringComparison.OrdinalIgnoreCase)
            || i.Details.Contains(term, StringComparison.OrdinalIgnoreCase)
            || i.DeployedTo.Any(a => a.Contains(term, StringComparison.OrdinalIgnoreCase));

        bool MatchesFilter(UniteInventoryItemDto i) => _filter switch
        {
            "all" => true,
            "deployed" => i.DeployedTo.Count > 0,
            "unused" => (i.Category is UniteInventoryCategories.Model or UniteInventoryCategories.GeneratedObject or UniteInventoryCategories.Brain) && i.DeployedTo.Count == 0,
            _ => string.Equals(i.Category, _filter, StringComparison.Ordinal),
        };

        var modelItems = _data.Items
            .Where(i => i.Category is UniteInventoryCategories.Model or UniteInventoryCategories.GeneratedObject)
            .ToList();
        var childItems = _data.Items
            .Where(i => i.Category is not (UniteInventoryCategories.Model or UniteInventoryCategories.GeneratedObject))
            .ToList();

        var groups = new List<ModelGroup>();
        foreach (var model in modelItems)
        {
            var allOwn = childItems.Where(c => string.Equals(c.ModelId, model.Id, StringComparison.Ordinal)).ToList();
            var matchedOwn = allOwn
                .Where(c => MatchesSearch(c) && (_filter is "all" or UniteInventoryCategories.Model or UniteInventoryCategories.GeneratedObject || MatchesFilter(c)))
                .ToList();

            var modelDirectMatch = MatchesSearch(model) && MatchesFilter(model);
            var includeGroup = _filter switch
            {
                "all" => term.Length == 0 || modelDirectMatch || matchedOwn.Count > 0,
                UniteInventoryCategories.Model or UniteInventoryCategories.GeneratedObject => modelDirectMatch,
                _ => modelDirectMatch || matchedOwn.Count > 0,
            };
            if (!includeGroup)
                continue;

            var sourceChildren = _filter is UniteInventoryCategories.Model or UniteInventoryCategories.GeneratedObject
                ? allOwn
                : matchedOwn;
            var pinnedRunId = _selectedItem is { Category: UniteInventoryCategories.Training } selRun ? selRun.Id
                : _watchItem is { Category: UniteInventoryCategories.Training } watchRun ? watchRun.Id
                : null;
            var shownChildren = UniteHomeTree.OrderChildren(sourceChildren, _filter, _search, new HashSet<string>(), pinnedRunId);

            groups.Add(new ModelGroup(
                model,
                shownChildren,
                allOwn.Count(c => c.Category == UniteInventoryCategories.Behaviour),
                allOwn.Count(c => c.Category == UniteInventoryCategories.Training),
                allOwn.Count(c => c.Category == UniteInventoryCategories.Brain)));
        }

        _groups = groups;
        _unlinked = UniteHomeTree.Unlinked(_data.Items)
            .Where(c => MatchesSearch(c) && MatchesFilter(c))
            .ToList();

        if (!_initialExpandDone && _groups.Count > 0)
        {
            _initialExpandDone = true;
            // Model rows start closed (owner, 2026-12-12); only a ?model= deep link opens its row.
            var preferred = !string.IsNullOrWhiteSpace(ModelQuery)
                ? _groups.FirstOrDefault(g => string.Equals(g.Model.Id, ModelQuery, StringComparison.Ordinal))?.Model
                : null;
            if (preferred is not null)
                _expandedModels.Add(preferred.Id);
            ApplyQuery();
        }
        else if (_selectedItem is not null)
        {
            _selectedItem = _data.Items.FirstOrDefault(i => i.Category == _selectedItem.Category && i.Id == _selectedItem.Id);
        }
        if (_watchItem is not null)
        {
            _watchItem = _data.Items.FirstOrDefault(i => i.Category == _watchItem.Category && i.Id == _watchItem.Id);
            if (_watchItem is null)
                _watchModal?.Close();
        }
    }

    private void CloseInspector()
    {
        _selectedItem = null;
        _selectedCorner = null;
        SyncUrl();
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

    private void OpenStageFromWatchModal(string stage)
    {
        var item = _watchItem;
        _watchModal?.Close();
        if (item is null)
            return;
        _selectedItem = item;
        _inspectorTab = stage;
        _selectedCorner = null;
        SyncUrl();
    }

    private void SelectItem(UniteInventoryItemDto item, string tab)
    {
        if (tab == UniteStages.Test)
        {
            _ = OpenWatchModalAsync(item);
            return;
        }
        _selectedItem = item;
        _inspectorTab = tab;
        _selectedCorner = null;
        SyncUrl();
    }

    private void SelectCornerIn3D(UniteInventoryItemDto item, string corner) =>
        _ = OpenWatchModalAsync(item, corner);

    private void SetInspectorTab(string tab)
    {
        if (tab == UniteStages.Test && _selectedItem is not null)
        {
            _ = OpenWatchModalAsync(_selectedItem, _selectedCorner);
            return;
        }
        _inspectorTab = tab;
        SyncUrl();
    }

    private void SetCorner(string? corner)
    {
        _selectedCorner = corner;
        SyncUrl();
    }

    private bool OpenBehaviour(string behaviourId, string tab, string? corner = null)
    {
        var row = _data?.Items.FirstOrDefault(i => i.Category == UniteInventoryCategories.Behaviour
            && string.Equals(i.Id, behaviourId, StringComparison.Ordinal));
        if (row is null)
            return false;
        _expandedModels.Add(row.ModelId);
        if (tab == UniteStages.Test)
        {
            _ = OpenWatchModalAsync(row, corner);
            return true;
        }
        _selectedItem = row;
        _inspectorTab = tab;
        _selectedCorner = corner;
        SyncUrl();
        return true;
    }

    private async Task OnNextStepClickAsync(UniteInventoryItemDto item, NextStep next)
    {
        if (next.Label == "Live" && !string.IsNullOrWhiteSpace(item.BehaviourId))
        {
            var title = $"{UniteStepper.ModelName(item.ModelId)} · {item.Name}";
            await OpenRunLive(new TrainingNowRow(item.Id, title, item.ProgressPercent, [], item.BehaviourId));
            return;
        }
        SelectItem(item, next.Tab);
    }

    private async Task OpenRunLive(TrainingNowRow row)
    {
        _liveRow = row;
        _liveKey++;
        StateHasChanged();
        if (_liveModal is not null)
            await _liveModal.OpenAsync(LiveModalTitle);
    }

    private void OnLiveModalClosed() => _liveRow = null;

    private void WatchBrainFromLiveModal(string policySha256)
    {
        _liveModal?.Close();
        _liveRow = null;
        WatchBrain(policySha256);
    }

    private async Task OpenTestFromLiveModalAsync(string? corner)
    {
        var behaviourId = _liveRow?.BehaviourId;
        _liveModal?.Close();
        _liveRow = null;
        if (string.IsNullOrWhiteSpace(behaviourId))
            return;
        OpenBehaviour(behaviourId, UniteStages.Test, corner);
        await Task.CompletedTask;
    }

    private void OpenAutopilotBehaviour(string behaviourId) => OpenBehaviour(behaviourId, UniteStages.Train);

    private void WatchAutopilotFailure(string? condition) => OpenBehaviour(Autopilot.BehaviourId, UniteStages.Test, condition);

    private void WatchBrain(string policySha256)
    {
        var rows = _data?.Items
            .Where(i => string.Equals(i.PolicySha256, policySha256, StringComparison.OrdinalIgnoreCase)).ToList() ?? [];
        var row = rows.FirstOrDefault(i => i.Category == UniteInventoryCategories.Brain)
            ?? rows.FirstOrDefault(i => i.Category == UniteInventoryCategories.Training)
            ?? rows.FirstOrDefault();
        if (row is null)
        {
            StatusMessage = "That brain is not in the list any more. Refresh and try again.";
            return;
        }
        _expandedModels.Add(row.ModelId);
        _ = OpenWatchModalAsync(row);
    }

    private void OnChildRowClick(UniteInventoryItemDto? item)
    {
        if (item is null)
            return;
        SelectItem(item, NextStepFor(item).Tab);
    }

    private void OnChildRowRender(RowRenderEventArgs<UniteInventoryItemDto> args)
    {
        if (_selectedItem is not null && args.Data is { } row && _selectedItem.Category == row.Category && _selectedItem.Id == row.Id)
            args.Attributes["class"] = "is-selected-row";
    }

    private string? StillUrl(string modelId)
    {
        var stills = _gallery?.Creatures.FirstOrDefault(c => c.Id == modelId);
        return (stills?.MeshGif ?? stills?.Gif) is { } spin ? GlobalBrainStore.GalleryUrl(spin) : null;
    }

    private static string Noun(int n, string singular) => n == 1 ? singular : singular + "s";

    internal static string Plural(int n, string singular) => $"{n} {Noun(n, singular)}";

    private static string ChildSummary(IEnumerable<UniteInventoryItemDto> children, string empty)
    {
        var list = children as IReadOnlyCollection<UniteInventoryItemDto> ?? [.. children];
        var parts = new List<string>(4);
        void Add(string cat, string noun)
        {
            var n = list.Count(c => c.Category == cat);
            if (n > 0)
                parts.Add(Plural(n, noun));
        }
        Add(UniteInventoryCategories.Behaviour, "behaviour");
        Add(UniteInventoryCategories.Training, "run");
        Add(UniteInventoryCategories.Brain, "brain");
        var other = list.Count(c => c.Category is not (UniteInventoryCategories.Behaviour or UniteInventoryCategories.Training or UniteInventoryCategories.Brain));
        if (other > 0)
            parts.Add(Plural(other, "other item"));
        return parts.Count == 0 ? empty : string.Join(" · ", parts);
    }

    private static string CountsLine(ModelGroup g)
    {
        var parts = new List<string>(3);
        if (g.BehaviourCount > 0) parts.Add(Plural(g.BehaviourCount, "behaviour"));
        if (g.RunCount > 0) parts.Add(Plural(g.RunCount, "run"));
        if (g.BrainCount > 0) parts.Add(Plural(g.BrainCount, "brain"));
        return string.Join(" · ", parts);
    }

    internal static NextStep NextStepFor(UniteInventoryItemDto item)
    {
        if (item.Category == UniteInventoryCategories.Behaviour)
        {
            if (item.Status.StartsWith("Training", StringComparison.OrdinalIgnoreCase))
                return new("Live", "speed", ButtonStyle.Info, UniteStages.Train);
            if (!string.IsNullOrWhiteSpace(item.PolicySha256))
                return new("Watch 3D", "visibility", ButtonStyle.Secondary, UniteStages.Test);
            return new("Train", "speed", ButtonStyle.Primary, UniteStages.Train);
        }
        if (item.Category == UniteInventoryCategories.Training)
        {
            if (item.Status.StartsWith("Running", StringComparison.OrdinalIgnoreCase))
                return new("Live", "speed", ButtonStyle.Info, UniteStages.Train);
            if (!string.IsNullOrWhiteSpace(item.PolicySha256))
                return new("Watch 3D", "visibility", ButtonStyle.Secondary, UniteStages.Test);
            return new("Train", "speed", ButtonStyle.Light, UniteStages.Train);
        }
        if (item.Category == UniteInventoryCategories.Brain)
            return new("Watch 3D", "visibility", ButtonStyle.Secondary, UniteStages.Test);
        return new("Inspect", "visibility", ButtonStyle.Light, UniteStages.Describe);
    }

    private static bool IsNestedRun(UniteInventoryItemDto item, ModelGroup group) =>
        item.Category == UniteInventoryCategories.Training
        && !string.IsNullOrWhiteSpace(item.BehaviourId)
        && group.Children.Any(c => c.Category == UniteInventoryCategories.Behaviour && c.BehaviourId == item.BehaviourId);

    internal static string ShortCat(string cat) => cat switch
    {
        UniteInventoryCategories.Behaviour => "Behaviour",
        UniteInventoryCategories.Training => "Run",
        UniteInventoryCategories.Brain => "Brain",
        _ => UniteInventoryCategories.Label(cat),
    };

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
        Autopilot.Changed -= OnAutopilotChanged;
        Autopilot.InventoryChanged -= OnAutopilotInventoryChanged;
        _statusTimer?.Cancel();
        if (_hub is not null)
        {
            try { await _hub.DisposeAsync(); } catch { }
        }
        GC.SuppressFinalize(this);
    }
}
