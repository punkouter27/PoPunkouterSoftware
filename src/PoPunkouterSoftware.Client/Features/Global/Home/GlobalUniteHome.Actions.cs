using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

public partial class GlobalUniteHome
{
    private bool IsModelCapReached => _models.Count >= UniteLimits.MaxModels;

    private static bool IsBehaviorCapReached(HomeModelRow model) =>
        model.AllBehaviours.Count >= UniteLimits.MaxBehaviorsPerModel;

    private bool IsBehaviorCapReachedFor(string modelId) =>
        _models.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase)) is { } row
        && IsBehaviorCapReached(row);

    private Task OpenAddModelDrawerAsync() => OpenAddModelDrawerAsync(upload: false, text: null, request: null);

    private async Task OpenAddModelDrawerAsync(bool upload, string? text, string? request)
    {
        if (IsModelCapReached)
        {
            _problem = $"The maximum of {UniteLimits.MaxModels} models has been reached. Delete a model on UNITE Home before adding another.";
            return;
        }
        (_addUpload, _addText, _addRequest) = (upload, text, request);
        _drawerMode = DrawerMode.AddModel;
        _drawerTitle = "Add a model";
        _drawerKey++;
        if (_drawer is not null)
            await _drawer.OpenAsync();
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
            foreach (var m in _models)
            {
                if (seen.Add(m.Id))
                    list.Add(new BehaviourModelOption(m.Id, m.Name, bodyTypes.GetValueOrDefault(m.Id)));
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

    private void OnEditCreatureSelected(string modelId)
    {
        _editBodyType = _unite?.Creatures.FirstOrDefault(c => c.Id == modelId)?.Kind;
        _drawerTitle = $"Add behaviour · {UniteStepper.ModelName(modelId)}";
    }

    private async Task OnBehaviourCompletedAsync(TrainActionResponse resp)
    {
        StatusMessage = GlobalFormat.FirstLine(resp.Output);
        Api.InvalidateGlobal();
        await LoadAsync();
    }

    private Task OpenAddBehaviourDrawerAsync(string modelId) => OpenAddBehaviourDrawerAsync(modelId, title: null, learn: null);

    private async Task OpenAddBehaviourDrawerAsync(string modelId, string? title, string? learn)
    {
        if (IsBehaviorCapReachedFor(modelId))
        {
            _problem = $"{UniteStepper.ModelName(modelId)} already has the maximum of {UniteLimits.MaxBehaviorsPerModel} behaviors. Delete one before adding another.";
            return;
        }
        _editForm = new UniteBehaviourEditRequest
        {
            Creature = modelId,
            Title = GlobalFormat.Shorten(title, UniteBehaviourEditRequestValidator.MaxTitle),
            Requirements = GlobalFormat.Shorten(learn, UniteBehaviourEditRequestValidator.MaxRequirements),
            Skill = "",
            Importance = 5,
        };
        _editBodyType = _unite?.Creatures.FirstOrDefault(c => c.Id == modelId)?.Kind;
        _editIsNew = true;
        _editRequirementsLocked = false;
        _drawerMode = DrawerMode.AddBehaviour;
        _drawerTitle = $"Add behaviour · {UniteStepper.ModelName(modelId)}";
        _drawerKey++;
        if (_drawer is not null)
            await _drawer.OpenAsync();
    }

    private bool CanEditBehaviourRow(UniteInventoryItemDto item) =>
        item.Category == UniteInventoryCategories.Behaviour
        && !string.IsNullOrWhiteSpace(item.BehaviourId)
        && _behavioursList?.Behaviours.Any(b => string.Equals(b.Id, item.BehaviourId, StringComparison.Ordinal)) == true;

    private async Task OpenEditBehaviourDrawerAsync(UniteInventoryItemDto item)
    {
        if (string.IsNullOrWhiteSpace(item.BehaviourId))
            return;
        var beh = _behavioursList?.Behaviours.FirstOrDefault(b => string.Equals(b.Id, item.BehaviourId, StringComparison.Ordinal));
        if (beh is null)
            return;
        _editForm = new UniteBehaviourEditRequest
        {
            Id = beh.Id,
            Creature = UniteCreatures.OrDefault(beh.Creature),
            Title = beh.Title,
            Requirements = beh.Requirements,
            Skill = beh.Skill,
            Importance = beh.Importance,
            Queued = beh.Queued,
            MinTrainingHours = beh.MinTrainingHours,
            ParentSkill = beh.ParentSkill,
            HardenExtraTime = beh.HardenExtraTime,
            UseSuperMimic = beh.UseSuperMimic,
            UseLoRaPeft = beh.UseLoRaPeft,
            UseAmpStyle = beh.UseAmpStyle,
        };
        _editBodyType = _unite?.Creatures.FirstOrDefault(c => c.Id == _editForm.Creature)?.Kind;
        _editIsNew = false;
        _editRequirementsLocked = beh.Status == BehaviourStatuses.Complete;
        _drawerMode = DrawerMode.AddBehaviour;
        _drawerTitle = $"Edit behaviour · {beh.Title}";
        _drawerKey++;
        if (_drawer is not null)
            await _drawer.OpenAsync();
    }

    private async Task OpenInsightsDrawerAsync()
    {
        _drawerMode = DrawerMode.Insights;
        _drawerTitle = "UNITE Insights & History";
        _drawerKey++;
        if (_drawer is not null)
            await _drawer.OpenAsync();
    }

    private string DownloadPackHref(string modelId)
    {
        var brains = AvailablePackBrains(modelId).Where(b => _packSelectedBrains.Contains(b)).ToList();
        var query = brains.Count > 0 ? $"?brains={Uri.EscapeDataString(string.Join(",", brains))}" : "";
        return $"/api/global/models/{Uri.EscapeDataString(modelId)}/download-pack{query}";
    }

    private async Task LoadAcceptanceAsync(string brainName, string repo)
    {
        _packAcceptance = null;
        try
        {
            _packAcceptance = await Api.GetBrainAcceptanceAsync(brainName, repo);
            if (_packAcceptance is null)
                StatusMessage = $"No saved acceptance check yet for {brainName} in {repo}.";
        }
        catch (Exception ex)
        {
            _problem = FriendlyError.Describe(ex);
        }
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
            StatusMessage = $"Still building {UniteStepper.ModelName(build.ModelId)}. It appears here once it is ready.";
            _ = FollowBuildAsync(build.JobId, build.ModelId);
        }
    }

    private void OnModelBuildStarted((string JobId, string ModelId) build) => _pendingBuild = build;

    private async Task FollowBuildAsync(string jobId, string modelId)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
            for (var i = 0; i < 800 && !_disposed && await timer.WaitForNextTickAsync(); i++)
            {
                ModelImportJobDto? job;
                try
                {
                    job = await Api.GetModelImportAsync(jobId);
                }
                catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException)
                {
                    continue;
                }
                if (job is { State: ModelImportStates.Running })
                    continue;
                if (_disposed)
                    return;
                if (job is { State: ModelImportStates.Done })
                    await OnModelImportedAsync(modelId);
                else
                    _problem = $"Building {UniteStepper.ModelName(modelId)} failed: {job?.Error ?? "the build was lost."} Use Add model to try again.";
                await InvokeAsync(StateHasChanged);
                return;
            }
        }
        catch (ObjectDisposedException)
        {
            // The page went away mid-wait.
        }
    }

    private async Task OnModelImportedAsync(string modelId)
    {
        _pendingBuild = null;
        StatusMessage = $"Added model {UniteStepper.ModelName(modelId)}.";
        Api.InvalidateGlobal();
        await LoadAsync();
    }

    private async Task OnBehaviourSavedAsync((UniteBehaviourDto Behaviour, string? Note) saved)
    {
        CloseDrawer();
        var startedLocally = false;
        if (saved.Behaviour.Queued)
        {
            if (_host?.IsLocalPc == true && _host.CanTrainLaptop && !saved.Behaviour.NeedsCode)
            {
                var trainResp = await Api.TrainBehaviourAsync(saved.Behaviour.Id, new BehaviourTrainRequest
                {
                    Target = TrainingTargets.Laptop,
                    Quick = true,
                });
                startedLocally = trainResp.Ok;
                if (!trainResp.Ok && !string.IsNullOrWhiteSpace(trainResp.Output))
                    _problem = GlobalFormat.FirstLine(trainResp.Output);
            }
            else if (CanQueueTraining && _host?.IsLocalPc != true)
            {
                _ = await Api.RestartFactoryBehaviourAsync(saved.Behaviour.Id);
            }
        }
        var defaultMsg = startedLocally
            ? $"Saved {saved.Behaviour.Title} and started local training."
            : saved.Behaviour.Queued
                ? $"Saved & queued {saved.Behaviour.Title} for training."
                : $"Saved {saved.Behaviour.Title}. Click Start when you're ready to train.";
        StatusMessage = string.IsNullOrWhiteSpace(saved.Note)
            ? defaultMsg
            : $"Saved {saved.Behaviour.Title}. {saved.Note}";
        Api.InvalidateGlobal();
        await LoadAsync();
    }

    private string? _matrixBusyModelId;
    private string? _stagingPlaygroundModelId;

    private static List<string> MatrixBehaviourIdsForModel(HomeModelRow model) =>
        model.AllBehaviours
            .Where(b => !string.IsNullOrWhiteSpace(b.BehaviourId) && UniteRlMatrix.IsMatrixBehaviourId(b.BehaviourId))
            .Select(b => b.BehaviourId!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static List<string> TrainedBehaviourIdsForModel(HomeModelRow model) =>
        model.AllBehaviours
            .Where(b => !string.IsNullOrWhiteSpace(b.BehaviourId) && (CanWatchIn3D(b) || UniteHomeTree.IsCompleteBehaviour(b)))
            .Select(b => b.BehaviourId!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private async Task OnRlMatrixCreatedAsync(CreateRlMatrixResponse result)
    {
        CloseDrawer();
        StatusMessage = result.Message;
        Api.InvalidateGlobal();
        await LoadAsync();
    }

    private async Task CreateRlMatrixForModelAsync(HomeModelRow model)
    {
        if (_matrixBusyModelId is not null)
            return;
        _matrixBusyModelId = model.Id;
        _problem = null;
        try
        {
            var bodyType = _unite?.Creatures.FirstOrDefault(c => string.Equals(c.Id, model.Id, StringComparison.OrdinalIgnoreCase))?.Kind;
            var defaultSkill = UniteRlMatrix.DefaultSkillForBodyType(bodyType, _behavioursList?.Skills);
            var defaultParent = BehaviourInheritance.ResolveDirectParent(defaultSkill);
            var hasCompleteParent = !string.IsNullOrWhiteSpace(defaultParent)
                && model.CompleteBehaviours.Any(b => string.Equals(b.Skill, defaultParent, StringComparison.OrdinalIgnoreCase));
            var (result, problem) = await Api.CreateRlMatrixAsync(new CreateRlMatrixRequest
            {
                Creature = model.Id,
                Skill = defaultSkill,
                ParentSkill = hasCompleteParent ? defaultParent : BehaviourInheritance.ScratchParent,
                Queued = true,
            });
            if (_disposed)
                return;
            if (result is null)
            {
                _problem = problem;
                return;
            }
            StatusMessage = result.Message;
            Api.InvalidateGlobal();
            await LoadAsync();
        }
        catch (Exception ex)
        {
            if (!_disposed)
                _problem = FriendlyError.Describe(ex);
        }
        finally
        {
            if (string.Equals(_matrixBusyModelId, model.Id, StringComparison.Ordinal))
                _matrixBusyModelId = null;
        }
    }

    private async Task CompareBehavioursInPlaygroundAsync(HomeModelRow model, IReadOnlyList<string> behaviourIds)
    {
        if (_stagingPlaygroundModelId is not null || behaviourIds.Count == 0)
            return;
        _stagingPlaygroundModelId = model.Id;
        _problem = null;
        try
        {
            var (result, problem) = await Api.StageBehavioursToPlaygroundAsync(new PlaygroundStageBehavioursRequest
            {
                Creature = model.Id,
                BehaviourIds = [.. behaviourIds],
                IncludeCandidates = true,
            });
            if (_disposed)
                return;
            if (result is null)
            {
                _problem = problem;
                return;
            }
            if (!result.Ok || result.BrainNames.Count == 0)
            {
                _problem = result.Message;
                return;
            }
            StatusMessage = result.Message;
            Nav.NavigateTo(result.PlaygroundUrl);
        }
        catch (Exception ex)
        {
            if (!_disposed)
                _problem = FriendlyError.Describe(ex);
        }
        finally
        {
            if (string.Equals(_stagingPlaygroundModelId, model.Id, StringComparison.Ordinal))
                _stagingPlaygroundModelId = null;
        }
    }

    private bool _deletingAllBehaviours;
    private string? _confirmDeleteBehaviourId;
    private string? _deletingBehaviourId;

    private bool CanRetrainBehaviourRow(UniteInventoryItemDto item) =>
        CanQueueTraining
        && item.Category == UniteInventoryCategories.Behaviour
        && !string.IsNullOrWhiteSpace(item.BehaviourId)
        && UniteHomeTree.IsCompleteBehaviour(item)
        && !UniteHomeTree.IsTraining(item)
        && UniteHomeTree.LiveTrainingFor(item, _factory) is null;

    private async Task RetrainBehaviourRowAsync(UniteInventoryItemDto item)
    {
        if (_busyBehaviourId is not null || string.IsNullOrWhiteSpace(item.BehaviourId))
            return;
        var id = item.BehaviourId;
        var existing = _behavioursList?.Behaviours.FirstOrDefault(b => string.Equals(b.Id, id, StringComparison.Ordinal));
        var req = string.IsNullOrWhiteSpace(existing?.Requirements)
            ? $"Retrain {item.Name} on the current {item.ModelId} model."
            : existing.Requirements;
        _busyBehaviourId = id;
        _problem = null;
        try
        {
            var resp = await Api.ImproveBehaviourAsync(id, req);
            if (_disposed)
                return;
            if (!resp.Ok)
            {
                _problem = GlobalFormat.FirstLine(resp.Output);
                return;
            }
            _ = await Api.RestartFactoryBehaviourAsync(id);
            StatusMessage = GlobalFormat.FirstLine(resp.Output);
            Api.InvalidateGlobal();
            await LoadAsync();
        }
        catch (Exception ex)
        {
            if (!_disposed)
                _problem = FriendlyError.Describe(ex);
        }
        finally
        {
            if (string.Equals(_busyBehaviourId, id, StringComparison.Ordinal))
                _busyBehaviourId = null;
        }
    }

    private bool CanCancelImproveRow(UniteInventoryItemDto item) =>
        item.Category == UniteInventoryCategories.Behaviour
        && !string.IsNullOrWhiteSpace(item.BehaviourId)
        && item.Version > 0
        && !UniteHomeTree.IsCompleteBehaviour(item)
        && !UniteHomeTree.IsTraining(item)
        && UniteHomeTree.LiveTrainingFor(item, _factory) is null;

    private async Task CancelImproveBehaviourRowAsync(UniteInventoryItemDto item)
    {
        if (_busyBehaviourId is not null || string.IsNullOrWhiteSpace(item.BehaviourId))
            return;
        var id = item.BehaviourId;
        _busyBehaviourId = id;
        _problem = null;
        try
        {
            var resp = await Api.CancelImproveBehaviourAsync(id);
            if (_disposed)
                return;
            if (!resp.Ok)
            {
                _problem = GlobalFormat.FirstLine(resp.Output);
                return;
            }
            StatusMessage = GlobalFormat.FirstLine(resp.Output);
            Api.InvalidateGlobal();
            await LoadAsync();
        }
        catch (Exception ex)
        {
            if (!_disposed)
                _problem = FriendlyError.Describe(ex);
        }
        finally
        {
            if (string.Equals(_busyBehaviourId, id, StringComparison.Ordinal))
                _busyBehaviourId = null;
        }
    }

    private async Task BatchExportOutdatedAsync()
    {
        var behind = OutdatedRepoExports;
        if (_batchExportBusy || _packBusy || behind.Count == 0)
            return;
        _batchExportBusy = true;
        _problem = null;
        var succeeded = 0;
        var failed = new List<string>();
        try
        {
            for (var i = 0; i < behind.Count; i++)
            {
                var (model, repo) = behind[i];
                var brains = AvailablePackBrains(model.Id);
                if (brains.Count == 0)
                    continue;
                _batchExportProgress = $"Updating {i + 1} of {behind.Count}: {model.Name} → {repo}…";
                StateHasChanged();
                var resp = await Api.CopyModelPackToGitHubAsync(
                    model.Id, brains, repo, runAccept: false, includeUe5Presets: true, dryRun: false,
                    onProgress: phase =>
                    {
                        _batchExportProgress = $"Updating {i + 1} of {behind.Count}: {model.Name} → {repo} ({phase})…";
                        StateHasChanged();
                    });
                if (resp.Ok)
                    succeeded++;
                else
                    failed.Add($"{model.Name}→{repo}");
            }
            Api.InvalidateGlobal();
            await LoadAsync();
            if (failed.Count == 0)
                StatusMessage = $"Updated {Plural(succeeded, "repo export")}.";
            else
                _problem = $"Updated {succeeded}, failed {failed.Count}: {string.Join(", ", failed)}.";
        }
        catch (Exception ex)
        {
            if (!_disposed)
                _problem = FriendlyError.Describe(ex);
        }
        finally
        {
            _batchExportBusy = false;
            _batchExportProgress = null;
        }
    }

    private static string? DeleteRowKey(UniteInventoryItemDto item) =>
        item.Category == UniteInventoryCategories.Behaviour && !string.IsNullOrWhiteSpace(item.BehaviourId)
            ? item.BehaviourId
            : item.Category == UniteInventoryCategories.Brain && !string.IsNullOrWhiteSpace(item.Name)
                ? $"brain:{item.Name}"
                : null;

    private static bool CanDeleteBehaviourRow(UniteInventoryItemDto item) =>
        DeleteRowKey(item) is not null;

    private async Task DeleteBehaviourRowAsync(UniteInventoryItemDto item)
    {
        var key = DeleteRowKey(item);
        if (_deletingBehaviourId is not null || _deletingAllBehaviours || key is null)
            return;
        _deletingBehaviourId = key;
        _problem = null;
        try
        {
            var isBrain = item.Category == UniteInventoryCategories.Brain;
            var (result, problem) = isBrain
                ? await Api.RemovePublishedBrainAsync(item.Name, force: true)
                : await Api.RemoveBehaviourAsync(item.BehaviourId!, force: true);
            _confirmDeleteBehaviourId = null;
            if (_disposed)
                return;
            if (problem is not null)
            {
                _problem = problem;
                return;
            }
            if (_watchItem is not null
                && ((!isBrain && string.Equals(_watchItem.BehaviourId, item.BehaviourId, StringComparison.Ordinal))
                    || (isBrain && string.Equals(_watchItem.Name, item.Name, StringComparison.Ordinal))))
            {
                _watchItem = null;
                _watchCorner = null;
                _watchModal?.Close();
            }
            StatusMessage = TrainingDeleteText.Describe(result, $"Deleted {item.Name}");
            Api.InvalidateGlobal();
            await LoadAsync();
        }
        catch (Exception ex)
        {
            if (!_disposed)
                _problem = FriendlyError.Describe(ex);
        }
        finally
        {
            if (string.Equals(_deletingBehaviourId, key, StringComparison.Ordinal))
                _deletingBehaviourId = null;
            if (string.Equals(_confirmDeleteBehaviourId, key, StringComparison.Ordinal))
                _confirmDeleteBehaviourId = null;
        }
    }

    private async Task DeleteAllBehavioursAsync()
    {
        if (_deletingAllBehaviours)
            return;
        _deletingAllBehaviours = true;
        _problem = null;
        try
        {
            var (result, problem) = await Api.RemoveAllBehavioursAsync();
            if (_disposed)
                return;
            if (problem is not null)
            {
                _problem = problem;
                return;
            }
            if (_watchItem is not null)
            {
                _watchItem = null;
                _watchCorner = null;
                _watchModal?.Close();
            }
            StatusMessage = TrainingDeleteText.Describe(result, "Deleted all behaviors");
            Api.InvalidateGlobal();
            await LoadAsync();
        }
        catch (Exception ex)
        {
            if (!_disposed)
                _problem = FriendlyError.Describe(ex);
        }
        finally
        {
            _confirmDeleteBehaviourId = null;
            _deletingAllBehaviours = false;
        }
    }

    private async Task OnBehaviourRemovedAsync(string message)
    {
        CloseDrawer();
        StatusMessage = message;
        Api.InvalidateGlobal();
        await LoadAsync();
    }

    /// <summary>The default pre-selected brains (one per skill) a model export copies to target Unreal repos.</summary>
    private List<string> PackBrains(string modelId) => UniteModelPack.Brains(_data?.Items ?? [], modelId);

    /// <summary>All non-legacy published brains selectable in the model export modal (includes multiple versions of the same skill).</summary>
    private List<string> AvailablePackBrains(string modelId) => UniteModelPack.AvailableBrains(_data?.Items ?? [], modelId);

    /// <summary>Passing behaviours (5/5 or 10/10) not yet published; auto-published when exporting.</summary>
    private List<UniteInventoryItemDto> UnpublishedReadyBehaviours(string modelId) =>
        UniteModelPack.UnpublishedReadyBehaviours(_data?.Items ?? [], modelId);

    private (string Text, StatusTone Tone)? InProgressRowBadge(HomeModelRow model)
    {
        if (model.InProgressCount == 0)
            return null;
        var running = 0;
        var failed = 0;
        var queued = 0;
        foreach (var item in model.InProgressItems)
        {
            if (UniteHomeTree.IsTraining(item) || UniteHomeTree.LiveTrainingFor(item, _factory) is not null)
                running++;
            else if (item.Status.StartsWith("Failed", StringComparison.OrdinalIgnoreCase))
                failed++;
            else if (UniteHomeTree.QueuePosition(item, _factory) is not null)
                queued++;
        }
        if (running > 0)
            return ($"{running} training", StatusTone.Info);
        if (failed > 0)
            return ($"{failed} failed", StatusTone.Bad);
        if (queued > 0)
            return ($"{queued} queued", StatusTone.Info);
        return ($"{model.InProgressCount} in progress", StatusTone.Warn);
    }

    private static bool IsModelBehindInRepo(HomeModelRow model, string repo) =>
        model.Model.OutdatedIn.Contains(repo, StringComparer.Ordinal)
        || model.CompleteBehaviours.Any(b => b.OutdatedIn.Contains(repo, StringComparer.Ordinal));

    private static (string Text, StatusTone Tone, string Tooltip) DeployedRepoBadge(HomeModelRow model, string repo)
    {
        var modelBehind = model.Model.OutdatedIn.Contains(repo, StringComparer.Ordinal);
        var behBehind = model.CompleteBehaviours.Count(b => b.OutdatedIn.Contains(repo, StringComparer.Ordinal));
        var curVer = Math.Max(1, model.Model.Version);
        var depVer = model.Model.DeployedVersions.TryGetValue(repo, out var dv) && dv > 0 ? dv : 1;
        if (modelBehind)
            return ($"{repo} v{depVer}→v{curVer}", StatusTone.Warn, $"{repo} has model v{depVer}; UNITE has v{curVer} — export to update.");
        if (behBehind > 0)
            return ($"{repo} · {behBehind} update{(behBehind == 1 ? "" : "s")}", StatusTone.Warn, $"{repo} has {behBehind} older behavior version{(behBehind == 1 ? "" : "s")} — export to update.");
        return ($"{repo} v{depVer}", StatusTone.Good, $"{repo} is on model v{depVer}.");
    }

    private static List<string> DeployedReposForModel(HomeModelRow model)
    {
        var repos = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var app in model.Model.DeployedTo)
            repos.Add(app);
        foreach (var b in model.CompleteBehaviours)
        {
            foreach (var app in b.DeployedTo)
                repos.Add(app);
        }
        return [.. repos];
    }

    private UniteInventoryItemDto? FindPublishedBrainItem(string modelId, string brainName) =>
        _data?.Items.FirstOrDefault(i =>
            string.Equals(i.ModelId, modelId, StringComparison.Ordinal)
            && ((i.Category == UniteInventoryCategories.Brain && string.Equals(i.Name, brainName, StringComparison.Ordinal))
                || (i.Category == UniteInventoryCategories.Behaviour && string.Equals(i.PublishedBrain, brainName, StringComparison.Ordinal))));

    private void TogglePackBrain(string brainName, bool selected)
    {
        if (selected)
            _packSelectedBrains.Add(brainName);
        else
            _packSelectedBrains.Remove(brainName);
    }

    private void TogglePackUnpublished(string behaviourId, bool selected)
    {
        if (selected)
            _packSelectedUnpublished.Add(behaviourId);
        else
            _packSelectedUnpublished.Remove(behaviourId);
    }

    private void TogglePackRepo(string repoName, bool selected, string modelId)
    {
        var allowed = ExportTargetReposFor(modelId).ToHashSet(StringComparer.Ordinal);
        if (!allowed.Contains(repoName))
            return;
        if (selected)
        {
            if (!_packSelectedRepos.Contains(repoName, StringComparer.Ordinal))
                _packSelectedRepos.Add(repoName);
        }
        else
        {
            _packSelectedRepos.RemoveAll(r => string.Equals(r, repoName, StringComparison.Ordinal));
        }
    }

    private (string Text, StatusTone Tone) RepoDeployStatus(string modelId, string repo)
    {
        var selectedPublished = AvailablePackBrains(modelId).Where(b => _packSelectedBrains.Contains(b)).ToList();
        var selectedUnpubCount = UnpublishedReadyBehaviours(modelId).Count(b => _packSelectedUnpublished.Contains(b.BehaviourId ?? b.Id));
        var modelRow = _models.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.Ordinal));
        var modelInRepo = modelRow is not null && DeployedReposForModel(modelRow).Contains(repo, StringComparer.Ordinal);
        var modelBehind = modelRow is not null && modelRow.Model.OutdatedIn.Contains(repo, StringComparer.Ordinal);

        if (selectedPublished.Count == 0 && selectedUnpubCount == 0)
        {
            if (modelBehind && modelRow is not null)
            {
                var dv = modelRow.Model.DeployedVersions.TryGetValue(repo, out var v) && v > 0 ? v : 1;
                return ($"Model v{dv} → v{modelRow.Model.Version}", StatusTone.Warn);
            }
            return modelInRepo ? ("Deployed", StatusTone.Good) : ("Not deployed", StatusTone.Muted);
        }

        var deployedMatches = 0;
        var hasMismatchOrMissing = selectedUnpubCount > 0 || modelBehind;
        foreach (var brainName in selectedPublished)
        {
            var item = FindPublishedBrainItem(modelId, brainName);
            if (item is null || !item.DeployedTo.Contains(repo, StringComparer.Ordinal))
            {
                hasMismatchOrMissing = true;
                continue;
            }
            var expectedSha = item.PublishedSha256.Length > 0 ? item.PublishedSha256 : item.PolicySha256;
            if (item.DeployedShas.TryGetValue(repo, out var deployedSha)
                && !string.IsNullOrWhiteSpace(deployedSha)
                && !string.IsNullOrWhiteSpace(expectedSha)
                && !string.Equals(deployedSha, expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                hasMismatchOrMissing = true;
                continue;
            }
            deployedMatches++;
        }

        if (!hasMismatchOrMissing && deployedMatches == selectedPublished.Count && selectedPublished.Count > 0)
            return ("Up to date", StatusTone.Good);
        if (modelBehind && modelRow is not null)
        {
            var dv = modelRow.Model.DeployedVersions.TryGetValue(repo, out var v) && v > 0 ? v : 1;
            return ($"Update: model v{dv}→v{modelRow.Model.Version}", StatusTone.Warn);
        }
        if (modelInRepo || deployedMatches > 0)
            return ("Update available", StatusTone.Warn);
        return ("Not deployed", StatusTone.Muted);
    }

    /// <summary>
    /// Auto-publishes selected passing unpublished behaviours, then exports the model and selected complete brains
    /// (hash checked) + UE5 presets to the selected Unreal GitHub repo(s).
    /// </summary>
    private async Task CopyPackAsync(string modelId)
    {
        var brains = AvailablePackBrains(modelId).Where(b => _packSelectedBrains.Contains(b)).ToList();
        var readyToPublish = UnpublishedReadyBehaviours(modelId)
            .Where(b => _packSelectedUnpublished.Contains(b.BehaviourId ?? b.Id))
            .ToList();
        var allowed = ExportTargetReposFor(modelId).ToHashSet(StringComparer.Ordinal);
        var repos = _packSelectedRepos.Where(r => allowed.Contains(r)).ToList();
        if ((brains.Count == 0 && readyToPublish.Count == 0) || repos.Count == 0)
            return;
        var name = UniteStepper.ModelName(modelId);
        _packBusy = true;
        _packResult = null;
        var log = new System.Text.StringBuilder();
        var failed = new List<string>();
        var done = 0;
        try
        {
            if (readyToPublish.Count > 0)
            {
                var publishedNames = new HashSet<string>(brains, StringComparer.Ordinal);
                var publishDone = 0;
                foreach (var beh in readyToPublish)
                {
                    publishDone++;
                    _packProgress = $"Publishing {publishDone} of {readyToPublish.Count}: {beh.Name} before export…";
                    StateHasChanged();
                    var pub = await Api.CompleteBehaviourAsync(beh.BehaviourId!, beh.PolicySha256!);
                    log.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"=== Publish {beh.Name}: {(pub.Ok ? "OK" : "FAILED")} ===");
                    log.AppendLine(pub.Output);
                    log.AppendLine();
                    if (!pub.Ok)
                    {
                        _packResult = (modelId, false, $"Could not auto-publish {beh.Name} before export. See Details.", log.ToString().Trim());
                        return;
                    }
                    if (!string.IsNullOrWhiteSpace(pub.BrainName))
                        publishedNames.Add(pub.BrainName);
                }
                Api.InvalidateGlobal();
                await LoadAsync();
                brains = [.. publishedNames.Order(StringComparer.Ordinal)];
                if (brains.Count == 0)
                {
                    _packResult = (modelId, false, $"Published {Plural(readyToPublish.Count, "behavior")} for {name}, but no brain name was returned for export.", log.ToString().Trim());
                    return;
                }
            }

            foreach (var repo in repos)
            {
                var idx = done + 1;
                _packProgress = $"Exporting {idx} of {repos.Count}: {name} ({Plural(brains.Count, "brain")}) → {repo} on GitHub…";
                StateHasChanged();
                var resp = await Api.CopyModelPackToGitHubAsync(modelId, brains, repo, runAccept: _packRunAccept, includeUe5Presets: true, dryRun: _packDryRun,
                    onProgress: phase =>
                    {
                        _packProgress = $"Exporting {idx} of {repos.Count}: {name} ({Plural(brains.Count, "brain")}) → {repo} ({phase})…";
                        StateHasChanged();
                    });
                done++;
                log.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"=== {name} → {repo} (GitHub): {(resp.Ok ? "OK" : "FAILED")} ===");
                log.AppendLine(resp.Output);
                log.AppendLine();
                if (!resp.Ok)
                    failed.Add(repo);
            }
            var summary = failed.Count == 0
                ? $"Exported {name} and {Plural(brains.Count, "brain")} to GitHub: {string.Join(", ", repos)}."
                : $"{failed.Count} of {repos.Count} GitHub repo export(s) failed ({string.Join(", ", failed)}). See Details.";
            _packResult = (modelId, failed.Count == 0, summary, log.ToString().Trim());
            Api.InvalidateGlobal();
            await LoadAsync();
        }
        catch (Exception ex)
        {
            _packResult = (modelId, false, FriendlyError.Describe(ex), log.ToString().Trim());
        }
        finally
        {
            _packBusy = false;
            _packProgress = null;
        }
    }

    private string? _refiningModelId;
    private string? _syncingMeshModelId;

    private bool CanRefineMesh(HomeModelRow model) =>
        _host is not null
        && !string.Equals(model.Id, UniteCreatures.R1, StringComparison.Ordinal)
        && (_host.IsLocalPc || _host.CanImportModels);

    private async Task SyncCloudMeshAsync(HomeModelRow model)
    {
        if (_syncingMeshModelId is not null || _host?.IsLocalPc != true)
            return;
        _syncingMeshModelId = model.Id;
        _problem = null;
        StatusMessage = $"Syncing cloud mesh Lv {model.Model.MeshDetailLevel} for {model.Name} into local repo…";
        StateHasChanged();
        try
        {
            var (res, problem) = await Api.SyncModelMeshFromCloudAsync(model.Id);
            if (res is null)
            {
                _problem = problem ?? $"Could not sync cloud mesh for {model.Name}.";
                return;
            }
            StatusMessage = res.Message;
            Api.InvalidateGlobal();
            await LoadAsync();
        }
        catch (Exception ex)
        {
            _problem = $"Could not sync cloud mesh for {model.Name}: {FriendlyError.Describe(ex)}";
        }
        finally
        {
            _syncingMeshModelId = null;
            StateHasChanged();
        }
    }

    private async Task RefineModelMeshAsync(HomeModelRow model)
    {
        if (_refiningModelId is not null || !CanRefineMesh(model))
            return;
        _refiningModelId = model.Id;
        _problem = null;
        var nextLv = model.Model.MeshDetailLevel + 1;
        StatusMessage = $"Adding headless Blender mesh detail to {model.Name} (Lv {model.Model.MeshDetailLevel} → Lv {nextLv})…";
        StateHasChanged();
        try
        {
            var (job, problem) = await Api.RefineModelMeshAsync(model.Id);
            if (job is null)
            {
                _problem = problem ?? $"Could not add mesh detail to {model.Name}.";
                return;
            }
            var current = job;
            while (current.State == ModelImportStates.Running && !_disposed)
            {
                await Task.Delay(TimeSpan.FromSeconds(1.5));
                current = await Api.GetModelImportAsync(job.Id) ?? current;
            }
            if (_disposed)
                return;
            if (current.State == ModelImportStates.Failed)
            {
                _problem = current.Error ?? $"Adding mesh detail to {model.Name} failed.";
                return;
            }
            var r = current.Result;
            var lvlText = r?.DetailLevel is { } dl ? $"Lv {dl}" : $"Lv {nextLv}";
            var meshStats = r is { Verts: > 0, Tris: > 0 }
                ? $" ({r.Verts.Value:N0} verts · {r.Tris.Value:N0} tris)"
                : "";
            StatusMessage = $"Refined {model.Name} mesh to {lvlText}{meshStats}. Click Detail again to add more detail.";
            Api.InvalidateGlobal();
            await LoadAsync();
        }
        catch (Exception ex)
        {
            _problem = $"Could not add mesh detail to {model.Name}: {FriendlyError.Describe(ex)}";
        }
        finally
        {
            _refiningModelId = null;
            StateHasChanged();
        }
    }

    private bool CanDeleteModel(HomeModelRow model)
    {
        if (string.Equals(model.Id, UniteCreatures.R1, StringComparison.Ordinal) || _host is null)
            return false;
        if (_host.CanDeleteModels)
            return true;
        return _host.CanDeleteCloudModels && _host.CloudModels.Contains(model.Id, StringComparer.Ordinal);
    }

    private string DeleteModelTooltip(HomeModelRow model)
    {
        if (string.Equals(model.Id, UniteCreatures.R1, StringComparison.Ordinal))
            return "Unitree R1 is your physical robot twin and cannot be deleted";
        if (!CanDeleteModel(model))
            return _host?.DeleteModelsUnavailableReason ?? "Models cannot be deleted on this host.";
        return $"Delete {model.Name} and all its behaviors";
    }

    private List<HomeModelRow> DeletableModels => [.. _models.Where(CanDeleteModel)];

    private bool HasAnythingToDeleteAll =>
        DeletableModels.Count > 0
        || _models.Any(m => m.AllBehaviours.Count > 0)
        || _playgroundItemCount > 0
        || (_factory?.Training.Count > 0);

    private async Task DeleteAllModelsAndBehavioursAsync()
    {
        if (_deletingAll || _deletingAllBehaviours || _deleteBusy)
            return;
        _deletingAll = true;
        _problem = null;
        StateHasChanged();

        var deletedModelNames = new List<string>();
        var deletedModelIds = new HashSet<string>(StringComparer.Ordinal);
        var deletedBrainCount = 0;
        var playgroundCleared = false;
        var failures = new List<string>();
        var behavioursCleared = false;
        try
        {
            // Always pause the Software Factory (local + cloud), stop any active local/Colab/GCP runs, and clear workshop behaviors.
            var (_, behProblem) = await Api.RemoveAllBehavioursAsync();
            if (_disposed)
                return;
            if (behProblem is not null)
                failures.Add($"Behaviors/factory: {behProblem}");
            else
                behavioursCleared = true;

            var publishedBrains = _models
                .SelectMany(m => m.AllBehaviours)
                .Where(b => b.Category == UniteInventoryCategories.Brain && !string.IsNullOrWhiteSpace(b.Name))
                .Select(b => b.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var brainName in publishedBrains)
            {
                var (_, brainProblem) = await Api.RemovePublishedBrainAsync(brainName, force: true);
                if (_disposed)
                    return;
                if (brainProblem is not null)
                    failures.Add($"{brainName}: {brainProblem}");
                else
                    deletedBrainCount++;
            }

            foreach (var model in DeletableModels.ToList())
            {
                var (_, modProblem) = await Api.DeleteModelAsync(model.Id, force: true);
                if (_disposed)
                    return;
                if (modProblem is not null)
                {
                    failures.Add($"{model.Name}: {modProblem}");
                    continue;
                }
                deletedModelIds.Add(model.Id);
                deletedModelNames.Add(model.Name);
            }

            var (_, pgProblem) = await Api.ClearPlaygroundAsync();
            if (_disposed)
                return;
            if (pgProblem is not null)
                failures.Add($"Playground: {pgProblem}");
            else
            {
                playgroundCleared = true;
                _playgroundItemCount = 0;
            }

            if (_watchItem is not null)
            {
                _watchItem = null;
                _watchCorner = null;
                _watchModal?.Close();
            }
            if (_previewModel is not null && deletedModelIds.Contains(_previewModel.Id))
            {
                _previewModel = null;
                _previewModal?.Close();
            }

            if (deletedModelIds.Count > 0)
            {
                _models = [.. _models.Where(m => !deletedModelIds.Contains(m.Id))];
                if (_data is { Items: not null })
                    _data.Items.RemoveAll(i => deletedModelIds.Contains(i.ModelId) || (i.Category == UniteInventoryCategories.Model && deletedModelIds.Contains(i.Id)));
            }

            if (failures.Count > 0)
                _problem = string.Join(" · ", failures);

            var parts = new List<string>();
            if (behavioursCleared)
                parts.Add("paused factory, stopped active runs, and cleared all behaviors");
            if (deletedModelNames.Count > 0)
                parts.Add($"deleted {Plural(deletedModelNames.Count, "model")} ({string.Join(", ", deletedModelNames)})");
            if (deletedBrainCount > 0)
                parts.Add($"deleted {Plural(deletedBrainCount, "published behavior")}");
            if (playgroundCleared)
                parts.Add("cleared all Playground models and behaviors");
            StatusMessage = parts.Count > 0
                ? char.ToUpperInvariant(parts[0][0]) + string.Join(", ", parts)[1..] + "."
                : "Nothing left to delete.";

            Api.InvalidateGlobal();
            await LoadAsync();
        }
        catch (Exception ex)
        {
            if (!_disposed)
                _problem = FriendlyError.Describe(ex);
        }
        finally
        {
            _confirmDeleteBehaviourId = null;
            _deletingAll = false;
            StateHasChanged();
        }
    }

    private async Task OpenDeleteModelModalAsync(HomeModelRow model)
    {
        if (!CanDeleteModel(model))
            return;
        _deleteTargets = [model];
        _deleteError = null;
        _deleteProgress = null;
        StateHasChanged();
        if (_deleteModelModal is not null)
            await _deleteModelModal.OpenAsync(DeleteModalTitle);
    }

    private void OnDeleteModelModalClosed()
    {
        if (_deleteBusy)
            return;
        _deleteTargets = [];
        _deleteProgress = null;
        _deleteError = null;
    }

    private async Task ConfirmDeleteModelAsync()
    {
        if (_deleteTargets.Count == 0 || _deleteBusy)
            return;
        var targets = _deleteTargets.ToList();
        _deleteBusy = true;
        _deleteError = null;
        _deleteProgress = null;
        StateHasChanged();

        var deletedIds = new HashSet<string>(StringComparer.Ordinal);
        var deletedNames = new List<string>();
        var merged = new TrainingDeleteResultDto();
        var failures = new List<string>();
        try
        {
            for (var i = 0; i < targets.Count; i++)
            {
                var model = targets[i];
                if (targets.Count > 1)
                {
                    _deleteProgress = $"Deleting {i + 1} of {targets.Count}: {model.Name}…";
                    StateHasChanged();
                }

                var (result, problem) = await Api.DeleteModelAsync(model.Id, force: true);
                if (_disposed)
                    return;

                if (problem is not null)
                {
                    failures.Add($"{model.Name}: {problem}");
                    continue;
                }

                deletedIds.Add(model.Id);
                deletedNames.Add(model.Name);
                if (result is not null)
                {
                    merged.Behaviours.AddRange(result.Behaviours);
                    merged.Runs += result.Runs;
                    merged.Brains.AddRange(result.Brains);
                    merged.Models.AddRange(result.Models);
                    merged.Notes.AddRange(result.Notes);
                }
            }

            if (deletedIds.Count > 0)
            {
                // Optimistically remove deleted models right away so the UI updates immediately without waiting for LoadAsync().
                _models = [.. _models.Where(m => !deletedIds.Contains(m.Id))];
                if (_data is { Items: not null })
                    _data.Items.RemoveAll(i => deletedIds.Contains(i.ModelId) || (i.Category == UniteInventoryCategories.Model && deletedIds.Contains(i.Id)));
                if (_previewModel is not null && deletedIds.Contains(_previewModel.Id))
                {
                    _previewModel = null;
                    _previewModal?.Close();
                }
                Api.InvalidateGlobal();
            }

            if (failures.Count > 0)
            {
                _deleteTargets = [.. _deleteTargets.Where(t => !deletedIds.Contains(t.Id))];
                _deleteError = string.Join(" · ", failures);
                if (deletedNames.Count > 0)
                {
                    StatusMessage = $"Deleted {string.Join(", ", deletedNames)}; {Plural(failures.Count, "model")} failed.";
                    _ = LoadAsync();
                }
                return;
            }

            _deleteBusy = false;
            _deleteProgress = null;
            _deleteTargets = [];
            _deleteModelModal?.Close();
            var headline = deletedNames.Count == 1
                ? $"Deleted {deletedNames[0]}"
                : $"Deleted {Plural(deletedNames.Count, "model")} ({string.Join(", ", deletedNames)})";
            StatusMessage = TrainingDeleteText.Describe(merged, headline);
            StateHasChanged();

            if (deletedIds.Count > 0)
                _ = LoadAsync();
        }
        catch (Exception ex)
        {
            if (!_disposed)
                _deleteError = FriendlyError.Describe(ex);
        }
        finally
        {
            _deleteBusy = false;
            _deleteProgress = null;
        }
    }
}
