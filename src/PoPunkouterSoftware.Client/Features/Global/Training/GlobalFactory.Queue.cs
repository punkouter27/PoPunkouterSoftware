using PoPunkouterSoftware.Shared;
using Radzen;

namespace PoPunkouterSoftware.Client;

public partial class GlobalFactory
{
    private List<FactoryQueueDto> _order = [];
    private bool _dirty;
    private bool _saving;
    private bool _acting;
    private bool _preparingBatch;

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
        if (IsLocalReadOnly)
            return;
        _order = [.. rows, .. _order.Where(q => !rows.Contains(q))];
        _dirty = true;
        await PostOrderAsync([.. rows.Where(q => q.Id is not null).Select(q => q.Id!)], null, null);
    }

    private async Task RemoveAsync(FactoryQueueDto row)
    {
        if (IsLocalReadOnly)
            return;
        if (TrainingQueueText.RequestId(row) is { Length: > 0 } reqId)
        {
            _acting = true;
            try
            {
                var (status, problem) = await Api.DeleteFactoryRequestAsync(reqId, _cts?.Token ?? default);
                if (problem is not null)
                {
                    Notifications.Notify(NotificationSeverity.Error, $"Could not delete {TrainingQueueText.Behaviour(row)}", problem, 8000);
                    return;
                }
                if (status is not null)
                    _data = status;
                Notifications.Notify(NotificationSeverity.Success, "Deleted", $"Removed model request {TrainingQueueText.Behaviour(row)}.", 6000);
                Api.InvalidateGlobal();
                await LoadAsync();
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                Notifications.Notify(NotificationSeverity.Error, $"Could not delete {TrainingQueueText.Behaviour(row)}", ex.Message, 8000);
            }
            finally
            {
                _acting = false;
            }
            return;
        }
        if (row.Behaviour is not { Length: > 0 } id)
            return;
        _acting = true;
        try
        {
            var (result, problem) = await Api.RemoveBehaviourAsync(id, force: true, ct: _cts?.Token ?? default);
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

    private int LiveFocusCompleteCount(string focusModel, int reportedCount)
    {
        if (_inventory?.Items is not { Count: > 0 } items)
            return reportedCount;
        var invCount = items.Count(i =>
            string.Equals(i.ModelId, focusModel, StringComparison.OrdinalIgnoreCase)
            && (UniteHomeTree.IsCompleteBehaviour(i) || UniteHomeTree.IsReadyToComplete(i)));
        return Math.Max(reportedCount, invCount);
    }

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
        await ActAsync(
            ct => Api.StartFactoryGoAsync(ct),
            "Factory GO",
            isCloudMode
                ? "Saved to cloud; your PC's factory will run automated model/behavior creation and queue training on its next cycle."
                : "Automated model creation, behavior creation, and queue training are running.");
    }

    private async Task StopAutoCreateAsync()
    {
        if (_acting)
            return;
        var isCloudMode = _host is { IsLocalPc: false };
        await ActAsync(
            ct => Api.StopFactoryAutoCreateAsync(ct),
            "Auto-create stopped",
            isCloudMode
                ? "Saved to cloud; no new models or behaviors will be created. Active and queued training continues."
                : "No new models or behaviors will be created. Active and queued training continues.");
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
        if (IsLocalReadOnly)
            return;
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

    public static ComputeBackendStatusDto? ResolveTrainBackend(
        IReadOnlyList<ComputeBackendStatusDto>? backends,
        bool isCloudView)
    {
        if (backends is not { Count: > 0 })
            return null;
        return backends.FirstOrDefault(b => b.Selected)
            ?? (isCloudView
                ? backends.Where(b => b.Enabled).OrderBy(b => b.SpeedRank).FirstOrDefault()
                : null);
    }

    public static bool ShouldDispatchViaFactory(
        ComputeBackendStatusDto backend,
        bool isCloudView,
        bool canTrainCloud) =>
        string.Equals(backend.Id, ComputeBackendIds.ColabGpu, StringComparison.OrdinalIgnoreCase)
        || (isCloudView && !canTrainCloud);

    private async Task TrainNowAsync(FactoryQueueDto row)
    {
        if (IsLocalReadOnly || string.IsNullOrWhiteSpace(row.Behaviour) || _acting)
            return;

        var isCloudView = _host is { IsLocalPc: false };
        var canTrainCloud = _host?.CanTrainCloud == true;
        string? target;
        if (_data?.ComputeBackends is { Count: > 0 } backends)
        {
            var selected = ResolveTrainBackend(backends, isCloudView);
            if (selected is null)
            {
                Notifications.Notify(NotificationSeverity.Error, "Training unavailable",
                    "No enabled compute backend is available.", 8000);
                return;
            }

            if (ShouldDispatchViaFactory(selected, isCloudView, canTrainCloud))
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
                    Notifications.Notify(NotificationSeverity.Success, $"Launching on {selected.Label}",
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

    private async Task GenerateSkillForQueueAsync(FactoryQueueDto row)
    {
        if (IsLocalReadOnly || string.IsNullOrWhiteSpace(row.Behaviour) || _acting)
            return;

        _acting = true;
        try
        {
            Notifications.Notify(NotificationSeverity.Info, "Generating skill code",
                $"Generating validated reward code for {TrainingQueueText.Name(row)}…", 4000);
            var resp = await Api.GenerateBehaviourSkillAsync(row.Behaviour, ct: _cts?.Token ?? default);
            Notifications.Notify(
                resp.Ok ? NotificationSeverity.Success : NotificationSeverity.Error,
                resp.Ok ? "Skill code generated" : "Skill generation failed",
                string.IsNullOrWhiteSpace(resp.Message) ? TrainingQueueText.Name(row) : resp.Message,
                resp.Ok ? 6000 : 8000);
            if (resp.Ok)
            {
                Api.InvalidateGlobal();
                await LoadAsync();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            Notifications.Notify(NotificationSeverity.Error, "Skill generation failed", ex.Message, 8000);
        }
        finally
        {
            _acting = false;
        }
    }

    private async Task RetryAsync(FactoryQueueDto row)
    {
        if (IsLocalReadOnly || string.IsNullOrWhiteSpace(row.Behaviour) || _acting)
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
}
