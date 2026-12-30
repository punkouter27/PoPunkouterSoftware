using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.JSInterop;
using PoPunkouterSoftware.Client;
using PoPunkouterSoftware.Shared;
using Radzen;
using System.Text.Json;

namespace PoPunkouterSoftware.Client;

public partial class AzureDashboard
{
    private AzureReport? report;
    private OpsSummary? _summary;
    private List<SafeToRemoveItem> safeToRemove = new();
    private bool _loading = true;
    private string? _loadError;
    private bool _advancedLoading;
    private string? _advancedError;

    // ── Drawers (AppDrawer.razor) ───────────────────────────────────────────────
    private AppDrawer? _diagnosticsDrawer;
    private AppDrawer? _appDrawer;
    private UptimeRow? _selectedRow;

    // The app drawer's reach and own-group cost. /api/signins is a live Log Analytics query
    // (rate-limited, see Host/RateLimits.cs), so it is fetched once per visit, on the first
    // drawer open — most visits never open one — and never on first paint.
    private SignInReport? _signIns;
    private bool _signInsRequested;

    // The full report's summary once Advanced diagnostics has loaded it, else first paint's; both are AzureReport.AiSummary.
    private AiSummaryResult? CurrentAiSummary => report?.AiSummary ?? _summary?.AiSummary;

    // Built once per report load and per filter change, never per render (SignalR ticks render often).
    private List<PriorityQueueItem> _priorityQueue = new();
    private List<ResourceExplorerItem> _resourceExplorerItems = new();
    private List<ResourceExplorerItem> _filteredResourceExplorerItems = new();

    // Opens on the flagged rows only; "All" is mostly healthy storage, plans and sites.
    private const string FlaggedView = "Needs a look";
    private static readonly string[] ResourceViews = [FlaggedView, "All"];
    private string _resourceView = FlaggedView;

    private void RebuildDerivedState()
    {
        var services = DashboardDerivations.BuildConsolidatedServices(report);
        _priorityQueue = DashboardDerivations.BuildPriorityQueue(report, services, safeToRemove);
        _resourceExplorerItems = DashboardDerivations.BuildResourceExplorerItems(report, services, safeToRemove);
        ApplyResourceFilter();
    }

    private void SetResourceView(string view)
    {
        _resourceView = view;
        ApplyResourceFilter();
    }

    private void ApplyResourceFilter() =>
        _filteredResourceExplorerItems = _resourceExplorerItems
            .Where(item => _resourceView != FlaggedView || item.Risk != "None")
            .ToList();

    private bool _refreshing;

    // The progress strip, updated directly so a hub tick does not re-render the page.
    private AzureRefreshProgress? _progressUi;

    private int _progressPercent;
    private string _progressStep = "";
    private bool _refreshFailed;
    private string? _refreshFailureMessage;
    private bool _userCancelled;
    private CancellationTokenSource? _refreshCts;
    private const int RefreshTimeoutSeconds = 120;

    // Production rejects management actions (403) unless enabled; the Rescan button hides rather than fail.
    private bool _managementActionsEnabled = true;

    private Task CopyText(string text) =>
        Clipboard.CopyAndNotifyAsync(text, "Azure CLI command copied to the clipboard.",
            "The clipboard is unavailable — copy the command manually.");

    private Task RestartSiteAsync(PriorityQueueItem item) => RestartSiteByNameAsync(item.Item);

    private async Task RestartSiteByNameAsync(string siteName)
    {
        try
        {
            using var resp = await Api.RestartSiteAsync(siteName);
            if (resp.IsSuccessStatusCode)
                Notifications.Notify(NotificationSeverity.Success, "Restart sent",
                    $"{siteName} is restarting. Rescan in a minute to see whether it came back.");
            else
                Notifications.Notify(NotificationSeverity.Error, "Restart failed",
                    await ProblemDetailsParser.TryReadDetailAsync(resp) ?? $"The server rejected the restart ({(int)resp.StatusCode}).");
        }
        catch (Exception ex)
        {
            Notifications.Notify(NotificationSeverity.Error, "Restart failed", ex.Message);
        }
    }

    private static UptimeRow? MatchAttentionRow(OpsSummary summary, string attentionItem) =>
        summary.Uptime.Rows
            .OrderByDescending(r => r.Name.Length)
            .FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.Name)
                && attentionItem.Contains(r.Name, StringComparison.OrdinalIgnoreCase));

    // /azure?focus=<service>, the outage notification's link: highlight and scroll to that uptime row once.
    [SupplyParameterFromQuery] public string? Focus { get; set; }
    private bool _focusRevealed;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_focusRevealed || _summary is null || string.IsNullOrWhiteSpace(Focus))
            return;

        _focusRevealed = true;
        await SafeJsInterop.TryInvokeVoidAsync(JS, "appRevealFocus", ".azure-uptime__label.is-focused");
    }

    // ── SignalR hub connection ─────────────────────────────────────────────────
    private HubConnection? _hub;

    protected override async Task OnInitializedAsync()
    {
        await LoadConfigAsync();
        await LoadSummaryAsync();

        // A scan started before this visit (or before the visitor navigated away and back):
        // show its progress and its Cancel button rather than a Rescan that can only 409.
        if (_summary?.RefreshInProgress == true && _managementActionsEnabled)
            await RunRefreshAsync(start: false);
    }

    private async Task LoadConfigAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var cfg = await Api.GetConfigAsync(cts.Token);
            _managementActionsEnabled = cfg?.ManagementActionsEnabled ?? false;
        }
        catch
        {
            // Non-fatal: keep the button visible; a rejected POST is still handled gracefully.
        }
    }

    private async Task LoadSummaryAsync()
    {
        _loading = true;
        _loadError = null;
        try
        {
            // Assign through a local so a failed parse cannot half-replace the live summary.
            var loaded = await Api.GetOpsSummaryAsync()
                ?? throw new InvalidOperationException("The Azure status endpoint returned no data.");
            _summary = loaded;
        }
        catch (Exception ex)
        {
            // _summary is left alone: a failed reload is a stale dashboard, not an empty one.
            _loadError = FriendlyError.Describe(ex);
            Console.Error.WriteLine($"Azure summary load error: {ex}");
        }
        finally
        {
            _loading = false;
            StateHasChanged();
        }
    }

    /// <summary>Opens the drawer first, then loads into it: the visitor sees the progress bar
    /// where the explorer will appear, not a button that does nothing for a second.</summary>
    private async Task OpenDiagnosticsAsync()
    {
        if (_diagnosticsDrawer is not null)
            await _diagnosticsDrawer.OpenAsync();
        if (report is null && !_advancedLoading)
            await LoadReportAsync();
    }

    private async Task OpenAppAsync(UptimeRow row)
    {
        _selectedRow = row;
        StateHasChanged();
        await Task.Yield(); // let the drawer's content render before it slides in
        if (_appDrawer is not null)
            await _appDrawer.OpenAsync();

        if (_signInsRequested)
            return;
        _signInsRequested = true;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            _signIns = await Api.GetSignInsAsync(30, cts.Token);
        }
        catch (Exception ex)
        {
            // Decorative to this page: a 429 or a timeout says "Unavailable" in one row of
            // the drawer, never a banner over the dashboard.
            Console.Error.WriteLine($"Sign-in reach load error: {ex.Message}");
        }
        _signIns ??= new SignInReport { Available = false };
        StateHasChanged();
    }

    private async Task LoadReportAsync()
    {
        _advancedLoading = true;
        _advancedError = null;
        StateHasChanged();

        try
        {
            var loaded = await Api.GetAzureReportAsync()
                ?? throw new InvalidOperationException("The Azure report endpoint returned no data.");
            report = loaded;

            safeToRemove = DashboardDerivations.BuildSafeToRemove(loaded);
            RebuildDerivedState();
        }
        catch (Exception ex)
        {
            // The previous report and its derived lists stay, as in LoadSummaryAsync.
            _advancedError = FriendlyError.Describe(ex);
            Console.Error.WriteLine($"Azure dashboard load error: {ex}");
        }
        finally
        {
            _advancedLoading = false;
            StateHasChanged();
        }
    }

    private Task RefreshAsync() => RunRefreshAsync(start: true);

    /// <param name="start">False joins a scan the server is already running.</param>
    private async Task RunRefreshAsync(bool start)
    {
        _refreshing = true;
        _refreshFailed = false;
        _refreshFailureMessage = null;
        _userCancelled = false;
        _progressPercent = 0;
        _progressStep = start ? "Starting…" : "Scan already running…";
        _refreshCts = new CancellationTokenSource(TimeSpan.FromSeconds(RefreshTimeoutSeconds));
        StateHasChanged();

        await EnsureHubConnectedAsync();

        try
        {
            // 409 means a scan is already running (another tab, the nightly workflow, a
            // visit-triggered auto-scan): follow that one rather than turn the visitor away.
            using var resp = start ? await Api.StartRefreshAsync() : null;
            if (resp is { IsSuccessStatusCode: false } && resp.StatusCode != System.Net.HttpStatusCode.Conflict)
            {
                // 403/401/5xx: report the rejection now rather than poll into a timeout.
                var detail = await ProblemDetailsParser.TryReadDetailAsync(resp);
                Notifications.Notify(NotificationSeverity.Error, "Refresh rejected",
                    detail ?? $"The server rejected the refresh request ({(int)resp.StatusCode}).");
                _refreshing = false;
                StateHasChanged();
                return;
            }

            if (_hub?.State == HubConnectionState.Connected)
            {
                await WaitForRefreshCompletionAsync(_refreshCts!.Token);
            }
            else
            {
                await WaitForRefreshCompletionAsync(_refreshCts!.Token, delayMs: 1500);
            }

            // Cancel can land after the wait's last poll, so the wait exits cleanly; honour it here too.
            if (!_userCancelled)
            {
                await LoadSummaryAsync();
                if (report is not null)
                    await LoadReportAsync();
                if (_refreshFailed)
                {
                    Notifications.Notify(NotificationSeverity.Error, "Refresh failed", _refreshFailureMessage ?? "Refresh failed. Check logs for details.");
                }
                else if (!_refreshCts.Token.IsCancellationRequested)
                {
                    Notifications.Notify(NotificationSeverity.Success, "Done", "Azure report refreshed successfully.");
                }
            }
        }
        catch (OperationCanceledException) when (_userCancelled)
        {
            // Cancelled by the user: that toast was already shown.
        }
        catch (OperationCanceledException)
        {
            // Client-side timeout: stop the server scan too, or it holds the refresh lock for minutes.
            try
            { (await Api.CancelRefreshAsync()).Dispose(); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
            {
                Console.Error.WriteLine($"Failed to cancel Azure refresh after client timeout: {ex.Message}");
            }
            Notifications.Notify(NotificationSeverity.Warning, "Timeout",
                "Refresh took too long (120s limit); the server scan was cancelled.");
        }
        catch (Exception ex)
        {
            Notifications.Notify(NotificationSeverity.Error, "Error", ex.Message);
        }
        finally
        {
            _refreshing = false;
            _refreshCts?.Dispose();
            _refreshCts = null;
            StateHasChanged();
        }
    }

    private async Task CancelRefreshAsync()
    {
        if (_refreshCts is not null)
        {
            _userCancelled = true;
            _refreshCts.Cancel();
            Notifications.Notify(NotificationSeverity.Warning, "Cancelled", "Refresh operation cancelled.");
        }
        // Signal the server to stop the in-progress scan (best-effort — log failures).
        try
        { (await Api.CancelRefreshAsync()).Dispose(); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            Console.Error.WriteLine($"Failed to send cancel-refresh request: {ex.Message}");
        }
        _refreshing = false;
        StateHasChanged();
    }

    private async Task WaitForRefreshCompletionAsync(CancellationToken ct, int delayMs = 2000)
    {
        var initialGeneratedAt = _summary?.GeneratedAt ?? report?.GeneratedAt;
        while (_refreshing && !ct.IsCancellationRequested)
        {
            await Task.Delay(delayMs, ct);
            if (!_refreshing)
                break;

            // Polled even with the hub up: a page that JOINED a running scan may have connected
            // after its final "done" message went out, and would otherwise wait for the timeout.
            try
            {
                var latest = await Api.GetOpsSummaryAsync(ct);
                if (latest is not null && (latest.GeneratedAt != initialGeneratedAt || !latest.RefreshInProgress))
                {
                    _refreshing = false;
                    break;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                Console.Error.WriteLine($"Transient error polling Azure refresh status: {ex.Message}");
            }
        }
        ct.ThrowIfCancellationRequested();
    }

    private async Task EnsureHubConnectedAsync()
    {
        if (_disposed || (_hub is not null && _hub.State == HubConnectionState.Connected))
            return;
        if (_hub is not null)
        { await _hub.DisposeAsync(); }
        // The page may have been disposed while awaiting; a connection built now would leak.
        if (_disposed)
            return;

        _hub = new HubConnectionBuilder()
            .WithUrl(NavManager.ToAbsoluteUri("/hubs/refresh"))
            .WithAutomaticReconnect()
            .Build();

        // JsonElement payload: no reflection round-trip, so it stays trim-safe.
        _hub.On<JsonElement>("RefreshProgress", root =>
        {
            var wasRefreshing = _refreshing;
            try
            {
                if (root.TryGetProperty("percent", out var pct))
                    _progressPercent = pct.GetInt32();
                if (root.TryGetProperty("step", out var step))
                    _progressStep = step.GetString() ?? "";
                if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
                {
                    _refreshFailed = true;
                    _refreshFailureMessage = err.GetString();
                }
                bool done = root.TryGetProperty("done", out var d) && d.GetBoolean();
                if (done)
                    _refreshing = false;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                Console.Error.WriteLine($"Malformed RefreshProgress payload from SignalR hub: {ex.Message}");
            }

            // Ticks update the progress strip alone; the page renders only when the scan ends
            // (the strip leaves the tree) or before the strip has rendered once.
            var terminal = wasRefreshing && !_refreshing;
            InvokeAsync(() =>
            {
                if (terminal || _progressUi is null)
                    StateHasChanged();
                else
                    _progressUi.Update(_progressPercent, _progressStep,
                        _hub?.State == HubConnectionState.Connected);
            });
        });

        try
        {
            await _hub.StartAsync();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"SignalR hub start connection error (refresh status updates will fall back to HTTP polling): {ex}");
        }
    }

    private bool _disposed;

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        _refreshCts = null;

        if (_hub is not null)
            await _hub.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}
