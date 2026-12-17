using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.JSInterop;
using PoPunkouterSoftware.Shared;
using Radzen;
using Radzen.Blazor;

namespace PoPunkouterSoftware.Client;

public partial class GlobalUniteHome
{
    private enum DrawerMode { None, AddModel, AddBehaviour }

    private const int AppsShown = 3;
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
    private List<string> _exportRepos = [.. BrainExportTargets.All.Select(t => t.Repo)];

    private List<HomeModelRow> _models = [];
    private readonly HashSet<string> _brokenImages = new(StringComparer.Ordinal);
    private bool _initialQueryApplied;

    private bool _loading = true;
    private int _loadCompleted;
    private string _loadDetail = "Fetching models and behaviors…";
    private string? _error;
    private string? _problem;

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
    private bool _packAccept;
    private bool _packBusy;
    private string? _packProgress;
    private (string ModelId, bool Ok, string Summary, string Details)? _packResult;
    private string ExportModalTitle => _exportModel is null ? "Export model" : $"Export · {_exportModel.Name}";

    // Add model / behaviour drawer state
    private AppDrawer? _drawer;
    private DrawerMode _drawerMode;
    private string _drawerTitle = "";
    private int _drawerKey;
    private (string JobId, string ModelId)? _pendingBuild;
    private UniteBehaviourEditRequest? _editForm;
    private string? _editBodyType;

    private string? _statusMessage;
    private CancellationTokenSource? _statusTimer;
    private HubConnection? _hub;
    private bool _disposed;
    private string? _syncedUrl;

    private bool CanImport => _host is { CanImportModels: true };
    private bool CanExport => _host is { CanExportToRepos: true };
    private List<string> UnrealExportRepos => [.. _exportRepos.Where(r => r.EndsWith("Unreal", StringComparison.Ordinal))];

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
            await OpenAddBehaviourDrawerAsync(GlobalBrainStore.DefaultCreature, TitleQuery, TextQuery);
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
        if (_data is null || _models.Count == 0)
            return;
        if (!string.IsNullOrWhiteSpace(BehaviourQuery))
        {
            if (_watchItem is { } watching && string.Equals(watching.BehaviourId, BehaviourQuery, StringComparison.Ordinal))
                return;
            var match = _models.SelectMany(m => m.CompleteBehaviours)
                .FirstOrDefault(i => string.Equals(i.Id, BehaviourQuery, StringComparison.Ordinal)
                    || string.Equals(i.BehaviourId, BehaviourQuery, StringComparison.Ordinal));
            if (match is not null)
                _ = OpenWatchModalAsync(match, string.IsNullOrWhiteSpace(CornerQuery) ? null : CornerQuery);
            return;
        }
        if (!string.IsNullOrWhiteSpace(ItemQuery))
        {
            var match = _models.SelectMany(m => m.CompleteBehaviours)
                .FirstOrDefault(i => ItemKey(i) == ItemQuery);
            if (match is not null)
                _ = OpenWatchModalAsync(match, string.IsNullOrWhiteSpace(CornerQuery) ? null : CornerQuery);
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
        _loadDetail = "Fetching models and behaviors…";
        _error = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var pending = new HashSet<string>(StringComparer.Ordinal) { "models", "previews", "behaviors", "catalog", "export targets" };
            async Task<T> TrackAsync<T>(Task<T> task, string label)
            {
                var result = await task;
                _loadCompleted++;
                pending.Remove(label);
                _loadDetail = pending.Count > 0
                    ? $"{_loadCompleted}/{LoadTotalSteps} · finishing {string.Join(", ", pending)}…"
                    : "Building grid…";
                if (_data is null)
                    await InvokeAsync(StateHasChanged);
                return result;
            }

            var invTask = TrackAsync(Api.GetGlobalInventoryAsync(cts.Token), "models");
            var galTask = TrackAsync(Api.GetGlobalUniteGalleryAsync(cts.Token), "previews");
            var behTask = TrackAsync(Api.GetGlobalBehavioursAsync(cts.Token), "behaviors");
            var uniteTask = TrackAsync(Api.GetGlobalUniteAsync(cts.Token), "catalog");
            var resultsTask = TrackAsync(Api.GetResultsAsync(cts.Token), "export targets");
            var factoryTask = LoadFactoryQuietlyAsync(cts.Token);

            _data = await invTask;
            _gallery = await galTask;
            _behavioursList = await behTask;
            _unite = await uniteTask;
            _resultsData = await resultsTask;
            _factory = await factoryTask;
            if (_resultsData is { Targets.Count: > 0 } res)
                _exportRepos = [.. res.Targets.Select(t => t.Repo)];

            RebuildModels();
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

    private void RebuildModels()
    {
        if (_data is null)
        {
            _models = [];
            return;
        }

        _models = UniteHomeTree.BuildHomeModels(_data.Items, _factory?.Training);

        if (!_initialQueryApplied && _models.Count > 0)
        {
            _initialQueryApplied = true;
            ApplyQuery();
        }

        if (_watchItem is not null)
        {
            _watchItem = _models.SelectMany(m => m.CompleteBehaviours)
                .FirstOrDefault(i => i.Category == _watchItem.Category && i.Id == _watchItem.Id);
            if (_watchItem is null)
                _watchModal?.Close();
        }

        if (_exportModel is not null)
        {
            _exportModel = _models.FirstOrDefault(m => string.Equals(m.Id, _exportModel.Id, StringComparison.Ordinal));
            if (_exportModel is null || !CanOpenExport(_exportModel))
                _exportModal?.Close();
        }
    }

    private bool CanOpenExport(HomeModelRow model) =>
        model.HasComplete && PackBrains(model.Id).Count > 0;

    private async Task OnModelRowClickAsync(DataGridRowMouseEventArgs<HomeModelRow> args)
    {
        if (args.Data is { } model && CanOpenExport(model))
            await OpenExportModalAsync(model);
    }

    private void OnModelRowRender(RowRenderEventArgs<HomeModelRow> args)
    {
        if (args.Data is not { } model)
            return;
        args.Expandable = true;
        if (CanOpenExport(model))
            args.Attributes["class"] = "is-exportable-row";
    }

    private async Task OnBehaviorRowClickAsync(UniteInventoryItemDto? item)
    {
        if (item is null)
            return;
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
        _packProgress = null;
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
