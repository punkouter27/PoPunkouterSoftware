using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

public partial class GlobalUniteHome
{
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
        _drawerTitle = $"Add behaviour · {UniteStepper.ModelName(modelId)}";
        _drawerKey++;
        if (_drawer is not null)
            await _drawer.OpenAsync();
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
        StatusMessage = string.IsNullOrWhiteSpace(saved.Note)
            ? $"Saved {saved.Behaviour.Title}. Click Start when you're ready to add it to the training queue."
            : $"Saved {saved.Behaviour.Title}. {saved.Note} Click Start when you're ready to add it to the training queue.";
        Api.InvalidateGlobal();
        await LoadAsync();
    }

    private bool _confirmDeleteAllBehaviours;
    private bool _deletingAllBehaviours;
    private string? _confirmDeleteBehaviourId;
    private string? _deletingBehaviourId;

    private bool CanDeleteBehaviourRow(UniteInventoryItemDto item) =>
        item.Category == UniteInventoryCategories.Behaviour
        && !string.IsNullOrWhiteSpace(item.BehaviourId)
        && !UniteHomeTree.IsTraining(item)
        && UniteHomeTree.LiveTrainingFor(item, _factory) is null;

    private async Task DeleteBehaviourRowAsync(UniteInventoryItemDto item)
    {
        if (_deletingBehaviourId is not null || _deletingAllBehaviours || string.IsNullOrWhiteSpace(item.BehaviourId))
            return;
        var id = item.BehaviourId;
        _deletingBehaviourId = id;
        _problem = null;
        try
        {
            var (result, problem) = await Api.RemoveBehaviourAsync(id);
            _confirmDeleteBehaviourId = null;
            if (_disposed)
                return;
            if (problem is not null)
            {
                _problem = problem;
                return;
            }
            if (_watchItem is not null && string.Equals(_watchItem.BehaviourId, id, StringComparison.Ordinal))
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
            if (string.Equals(_deletingBehaviourId, id, StringComparison.Ordinal))
                _deletingBehaviourId = null;
            if (string.Equals(_confirmDeleteBehaviourId, id, StringComparison.Ordinal))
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
            _confirmDeleteAllBehaviours = false;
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
            _confirmDeleteAllBehaviours = false;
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

    /// <summary>The complete brains a model export copies to target Unreal repos.</summary>
    private List<string> PackBrains(string modelId) => UniteModelPack.Brains(_data?.Items ?? [], modelId);

    /// <summary>Passing behaviours (5/5 or 10/10) not yet published; auto-published when exporting.</summary>
    private List<UniteInventoryItemDto> UnpublishedReadyBehaviours(string modelId) =>
        UniteModelPack.UnpublishedReadyBehaviours(_data?.Items ?? [], modelId);

    private void OnPackReposChanged(object? value)
    {
        var allowed = ExportTargetRepos.ToHashSet(StringComparer.Ordinal);
        _packSelectedRepos = value is IEnumerable<string> list
            ? [.. list.Where(r => allowed.Contains(r)).Distinct(StringComparer.Ordinal)]
            : [];
    }

    /// <summary>
    /// Auto-publishes any passing unpublished behaviours, then exports the model and all of its complete brains
    /// (hash checked) + UE5 presets to the selected Unreal GitHub repo(s).
    /// </summary>
    private async Task CopyPackAsync(string modelId)
    {
        var brains = PackBrains(modelId);
        var readyToPublish = _packDryRun ? [] : UnpublishedReadyBehaviours(modelId);
        var allowed = ExportTargetRepos.ToHashSet(StringComparer.Ordinal);
        var repos = _packSelectedRepos.Where(r => allowed.Contains(r)).ToList();
        if ((brains.Count == 0 && readyToPublish.Count == 0) || repos.Count == 0)
        {
            if (_packDryRun && brains.Count == 0 && UnpublishedReadyBehaviours(modelId).Count > 0)
                _packResult = (modelId, false, "Dry run only checks already-published brains. Uncheck Dry run to auto-publish passing behaviors.", "");
            return;
        }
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
                foreach (var b in PackBrains(modelId))
                    publishedNames.Add(b);
                brains = [.. publishedNames.Order(StringComparer.Ordinal)];
                if (brains.Count == 0)
                {
                    _packResult = (modelId, false, $"Published {Plural(readyToPublish.Count, "behavior")} for {name}, but no brain name was returned for export.", log.ToString().Trim());
                    return;
                }
            }

            foreach (var repo in repos)
            {
                _packProgress = _packDryRun
                    ? $"Dry-run verifying {done + 1} of {repos.Count}: {name} ({Plural(brains.Count, "brain")}) → {repo}…"
                    : $"Exporting {done + 1} of {repos.Count}: {name} ({Plural(brains.Count, "brain")}) → {repo} on GitHub…";
                StateHasChanged();
                var resp = await Api.CopyModelPackToGitHubAsync(modelId, brains, repo, runAccept: _packAccept, includeUe5Presets: true, dryRun: _packDryRun);
                done++;
                log.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"=== {name} → {repo} ({(_packDryRun ? "Dry run" : "GitHub")}): {(resp.Ok ? "OK" : "FAILED")} ===");
                log.AppendLine(resp.Output);
                log.AppendLine();
                if (!resp.Ok)
                    failed.Add(repo);
            }
            var summary = failed.Count == 0
                ? (_packDryRun
                    ? $"Dry-run verified {name} and {Plural(brains.Count, "brain")} for {string.Join(", ", repos)} (nothing pushed)."
                    : $"Exported {name} and {Plural(brains.Count, "brain")} to GitHub: {string.Join(", ", repos)}{(_packAccept ? " (acceptance passed)" : "")}.")
                : $"{failed.Count} of {repos.Count} {(_packDryRun ? "dry-run verification(s)" : "GitHub repo export(s)")} failed ({string.Join(", ", failed)}). See Details.";
            _packResult = (modelId, failed.Count == 0, summary, log.ToString().Trim());
            if (!_packDryRun)
            {
                Api.InvalidateGlobal();
                await LoadAsync();
            }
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

    private List<HomeModelRow> SelectedDeletableModels =>
        [.. _models.Where(m => _selectedModelIds.Contains(m.Id) && CanDeleteModel(m))];

    private bool IsModelSelected(string modelId) => _selectedModelIds.Contains(modelId);

    private bool AllDeletableSelected
    {
        get
        {
            var deletable = DeletableModels;
            return deletable.Count > 0 && deletable.All(m => _selectedModelIds.Contains(m.Id));
        }
    }

    private void ToggleModelSelected(string modelId, bool selected)
    {
        if (selected)
            _selectedModelIds.Add(modelId);
        else
            _selectedModelIds.Remove(modelId);
    }

    private void ToggleSelectAllDeletable(bool selected)
    {
        _selectedModelIds.Clear();
        if (selected)
        {
            foreach (var m in DeletableModels)
                _selectedModelIds.Add(m.Id);
        }
    }

    private void ClearSelectedModels() => _selectedModelIds.Clear();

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

    private async Task OpenBulkDeleteModalAsync()
    {
        var targets = SelectedDeletableModels;
        if (targets.Count == 0)
            return;
        _deleteTargets = targets;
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
                _selectedModelIds.Remove(model.Id);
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
