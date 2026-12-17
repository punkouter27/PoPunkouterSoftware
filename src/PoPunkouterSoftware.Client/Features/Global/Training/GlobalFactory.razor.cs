using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using PoPunkouterSoftware.Shared;
using Radzen;

namespace PoPunkouterSoftware.Client;

public partial class GlobalFactory
{
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(15);
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    [SupplyParameterFromQuery(Name = "model")] public string? HighlightModel { get; set; }

    private void ClearHighlight() => Nav.NavigateTo("/global/factory", replace: true);

    private FactoryStatusDto? _data;
    private UniteInventoryDto? _inventory;
    private bool _loading = true;
    private string? _error;
    private PeriodicTimer? _timer;
    private CancellationTokenSource? _cts;

    private List<TrainingNowRow> ActiveTrainingRows
    {
        get
        {
            var rows = new List<TrainingNowRow>();
            var seenBehaviours = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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

            if (!string.IsNullOrWhiteSpace(HighlightModel))
            {
                rows = rows
                    .OrderByDescending(r => string.Equals(r.ModelId, HighlightModel, StringComparison.OrdinalIgnoreCase))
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
            var (factory, factoryErr) = await factoryTask;
            _inventory = await invTask;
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
        "paused" => "Paused",
        "over_budget" => "Over budget",
        "off" => "Off",
        null or "" => "Unknown",
        _ => mode,
    };

    private static StatusTone ModeTone(string? mode) => mode switch
    {
        "training" => StatusTone.Info,
        "idle" => StatusTone.Good,
        "paused" => StatusTone.Warn,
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

    /// <summary>A drag or an arrow: the grid's rows in their new order, saved at once (owner, 2026-12-16: no Save button).</summary>
    private async Task ReorderAsync(List<FactoryQueueDto> rows)
    {
        // The rows the grid does not show (blocked, given up) keep their places after it.
        _order = [.. rows, .. _order.Where(q => !rows.Contains(q))];
        _dirty = true; // the refresh loop must not put the old order back while this saves
        await PostOrderAsync([.. rows.Where(q => q.Id is not null).Select(q => q.Id!)], null, null);
    }

    private async Task ResetOrderAsync() => await PostOrderAsync([], "Order reset", "The factory goes back to its own order from its next check.");

    private async Task HoldAsync((FactoryQueueDto Row, bool Held) hold)
    {
        if (hold.Row.Id is not { } id)
            return;
        var name = TrainingQueueText.Name(hold.Row);
        await ActAsync(ct => Api.SetFactoryHoldAsync(id, hold.Held, ct), hold.Held ? $"{name} is on hold" : $"{name} resumed",
            hold.Held ? "It stays in the list and never starts until you resume it." : "It can start again in its place.");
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

    private static string QueueLabel(FactoryQueueDto q) => q.Status switch
    {
        "blocked" => "Blocked",
        "gave_up" => "Gave up",
        _ => "Waiting",
    };

    private static StatusTone QueueTone(FactoryQueueDto q) => q.Status switch
    {
        "blocked" => StatusTone.Warn,
        "gave_up" => StatusTone.Bad,
        _ => StatusTone.Muted,
    };

    private bool _acting;
    private AppModal? _liveModal;
    private TrainingNowRow? _liveRow;
    private int _liveKey;
    private string LiveModalTitle => _liveRow is null ? "Live training" : $"Live · {_liveRow.Title}";

    private Task CheckNowAsync() => ActAsync(ct => Api.CheckFactoryNowAsync(ct), "Check started",
        "The factory is checking now. This page updates when it finishes (usually under a minute).");

    private Task SetPausedAsync(bool paused) => ActAsync(ct => Api.SetFactoryPausedAsync(paused, ct), paused ? "Paused" : "Resumed",
        paused ? "The factory starts no new training until you press Resume." : "The factory may start training again from its next check.");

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

    /// <summary>Opens the live training panel in a centered modal over this page.</summary>
    private async Task OpenLive(TrainingNowRow row)
    {
        if (string.IsNullOrWhiteSpace(row.BehaviourId))
            return;
        _liveRow = row;
        _liveKey++;
        StateHasChanged();
        if (_liveModal is not null)
            await _liveModal.OpenAsync(LiveModalTitle);
    }

    private void OnLiveModalClosed() => _liveRow = null;

    private void OpenTestFromLiveModal(string? corner)
    {
        var behaviourId = _liveRow?.BehaviourId;
        _liveModal?.Close();
        _liveRow = null;
        if (string.IsNullOrWhiteSpace(behaviourId))
            return;
        var extra = string.IsNullOrWhiteSpace(corner) ? "" : $"&corner={Uri.EscapeDataString(corner)}";
        Nav.NavigateTo($"{UniteStepper.Href(UniteStepper.HomePath, null, behaviourId)}{extra}");
    }

    private async Task StopRunAsync(TrainingNowRow row)
    {
        var target = !string.IsNullOrWhiteSpace(row.BehaviourId) ? row.BehaviourId
            : row.Key.StartsWith("factory_colab_", StringComparison.OrdinalIgnoreCase) ? row.Key
            : null;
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

    private static StatusTone ColabBalanceTone(double balanceCu) =>
        balanceCu >= 100 ? StatusTone.Good : balanceCu >= 10 ? StatusTone.Warn : StatusTone.Bad;

    private async Task CopyColabLoginAsync(string? command)
    {
        var cmd = string.IsNullOrWhiteSpace(command)
            ? "gcloud auth application-default login --scopes=openid,https://www.googleapis.com/auth/cloud-platform,https://www.googleapis.com/auth/userinfo.email,https://www.googleapis.com/auth/colaboratory"
            : command;
        try
        {
            await JS.InvokeVoidAsync("navigator.clipboard.writeText", cmd);
            Notifications.Notify(NotificationSeverity.Success, "Colab login command copied", "Run it once in PowerShell to unlock unattended Colab GPU training and live CU balance.", 7000);
        }
        catch (Exception)
        {
            Notifications.Notify(NotificationSeverity.Info, "Run once in PowerShell", cmd, 9000);
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _timer?.Dispose();
        _cts?.Dispose();
        GC.SuppressFinalize(this);
    }
}
