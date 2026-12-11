using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

public partial class GlobalUniteHome
{
    private string GetQuickPrompt(string modelId) => _quickPrompts.TryGetValue(modelId, out var p) ? p : "";
    private void SetQuickPrompt(string modelId, string? val) => _quickPrompts[modelId] = val ?? "";
    private string GetQuickTarget(string modelId) =>
        _quickTargets.TryGetValue(modelId, out var t) && (CanTrainLaptop || t != TrainingTargets.Laptop) ? t : DefaultQuickTarget;
    private void SetQuickTarget(string modelId, string? val) => _quickTargets[modelId] = string.IsNullOrWhiteSpace(val) ? DefaultQuickTarget : val;

    private async Task QuickCreateAndTrainAsync(string modelId)
    {
        var prompt = GetQuickPrompt(modelId).Trim();
        if (prompt.Length == 0)
            return;

        _quickBusyModel = modelId;
        StatusMessage = null;
        _modelProblem = null;
        try
        {
            var title = prompt.Length <= 48 ? prompt : prompt[..48].Trim();
            var target = GetQuickTarget(modelId);
            var bodyType = _unite?.Creatures.FirstOrDefault(c => c.Id == modelId)?.Kind;
            var inferred = BehaviourSkills.Infer(prompt, bodyType, _behavioursList?.Skills);
            var skillId = inferred ?? BehaviourSkills.NewSkillId(title);
            var req = new UniteBehaviourEditRequest
            {
                Id = BehaviourSkills.MakeId(modelId, title),
                Creature = modelId,
                Title = title,
                Requirements = prompt,
                Skill = skillId,
                Importance = 5,
            };
            var (saved, problem) = await Api.SaveBehaviourAsync(req, isNew: true);
            if (problem is not null || saved is null)
            {
                _modelProblem = (modelId, problem ?? "The behaviour could not be created.");
                return;
            }

            if (BehaviourSkills.NeedsCode(saved.Skill) && _behavioursList?.CanGenerateSkills == true)
            {
                var gen = await Api.GenerateBehaviourSkillAsync(saved.Id);
                if (!gen.Ok)
                {
                    _modelProblem = (modelId, $"Created '{saved.Title}', but AI could not write its reward: {gen.Message} Open the behaviour and use Edit to try again.");
                    Api.InvalidateGlobal();
                    await LoadAsync();
                    return;
                }
            }

            var train = await Api.TrainBehaviourAsync(saved.Id, new BehaviourTrainRequest
            {
                Target = target,
                Pipeline = target == TrainingTargets.Laptop,
            });
            _quickPrompts[modelId] = "";
            Api.InvalidateGlobal();
            await LoadAsync();
            OpenBehaviour(saved.Id, UniteStages.Train);
            if (train.Ok)
                StatusMessage = $"Created '{saved.Title}' and started training on {TrainingTargets.Label(target)}.";
            else
                _modelProblem = (modelId, $"Created '{saved.Title}', but training did not start: {UniteAutopilot.FirstLine(train.Output)} Start it from 2. Train.");
        }
        catch (Exception ex)
        {
            _modelProblem = (modelId, FriendlyError.Describe(ex));
        }
        finally
        {
            _quickBusyModel = null;
        }
    }

    private async Task StopRunAsync(string behaviourId)
    {
        _deleting = true;
        _deleteProblem = null;
        try
        {
            var resp = await Api.StopBehaviourAsync(behaviourId);
            if (resp.Ok)
                StatusMessage = resp.Output;
            else
                _deleteProblem = resp.Output;
            await LoadAsync();
        }
        catch (Exception ex)
        {
            _deleteProblem = FriendlyError.Describe(ex);
        }
        finally
        {
            _deleting = false;
        }
    }

    private async Task OpenAddModelDrawerAsync()
    {
        _drawerMode = DrawerMode.AddModel;
        _drawerTitle = "Add a model";
        _drawerKey++;
        if (_drawer is not null)
            await _drawer.OpenAsync();
    }

    private async Task OpenAddBehaviourDrawerAsync(string modelId)
    {
        _editingBehaviour = null;
        _editForm = new UniteBehaviourEditRequest
        {
            Creature = modelId,
            Skill = "",
            Importance = 5,
        };
        _editBodyType = _unite?.Creatures.FirstOrDefault(c => c.Id == modelId)?.Kind;
        _drawerMode = DrawerMode.EditBehaviour;
        _drawerTitle = $"Add behaviour · {UniteStepper.ModelName(modelId)}";
        _drawerKey++;
        if (_drawer is not null)
            await _drawer.OpenAsync();
    }

    private async Task OpenEditBehaviourDrawerAsync(string behaviourId)
    {
        var existing = _behavioursList?.Behaviours.FirstOrDefault(b => b.Id == behaviourId);
        if (existing is null)
            return;
        _editingBehaviour = existing;
        _editForm = new UniteBehaviourEditRequest
        {
            Id = existing.Id,
            Title = existing.Title,
            Creature = string.IsNullOrWhiteSpace(existing.Creature) ? GlobalBrainStore.DefaultCreature : existing.Creature,
            Skill = existing.Skill,
            Requirements = existing.Requirements,
            Importance = existing.Importance,
        };
        _editBodyType = _unite?.Creatures.FirstOrDefault(c => c.Id == _editForm.Creature)?.Kind;
        _drawerMode = DrawerMode.EditBehaviour;
        _drawerTitle = $"Edit {existing.Title}";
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
            StatusMessage = $"Still building {UniteStepper.ModelName(build.ModelId)}. It appears in the list when it is ready.";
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
                    _deleteProblem = $"Building {UniteStepper.ModelName(modelId)} failed: {job?.Error ?? "the build was lost."} Use Add model to try again.";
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
        _expandedModels.Add(modelId);
        StatusMessage = $"Added model {UniteStepper.ModelName(modelId)}.";
        Api.InvalidateGlobal();
        await LoadAsync();
    }

    private async Task OnBehaviourSavedAsync((UniteBehaviourDto Behaviour, string? Note) saved)
    {
        CloseDrawer();
        var modelId = string.IsNullOrWhiteSpace(saved.Behaviour.Creature) ? GlobalBrainStore.DefaultCreature : saved.Behaviour.Creature;
        _expandedModels.Add(modelId);
        StatusMessage = string.IsNullOrWhiteSpace(saved.Note) ? $"Saved {saved.Behaviour.Title}." : $"Saved {saved.Behaviour.Title}. {saved.Note}";
        Api.InvalidateGlobal();
        await LoadAsync();
        OpenBehaviour(saved.Behaviour.Id, UniteStages.Train);
    }

    private async Task OnBehaviourRemovedAsync(string message)
    {
        CloseDrawer();
        StatusMessage = message;
        Api.InvalidateGlobal();
        await LoadAsync();
    }

    private async Task OnBrainPublishedAsync(string policySha256)
    {
        var behaviourId = _watchItem?.BehaviourId ?? _selectedItem?.BehaviourId;
        _watchModal?.Close();
        Api.InvalidateGlobal();
        await LoadAsync();
        if (_selectedItem is not null && (string.IsNullOrWhiteSpace(behaviourId) || string.Equals(_selectedItem.BehaviourId, behaviourId, StringComparison.Ordinal)))
        {
            _inspectorTab = UniteStages.Ship;
            SyncUrl();
            return;
        }

        if (behaviourId is { Length: > 0 } && OpenBehaviour(behaviourId, UniteStages.Ship))
            return;
        if (_data?.Items.FirstOrDefault(i => i.Category == UniteInventoryCategories.Brain
                && string.Equals(i.PolicySha256, policySha256, StringComparison.OrdinalIgnoreCase)) is { } brain)
        {
            _expandedModels.Add(brain.ModelId);
            SelectItem(brain, UniteStages.Ship);
        }
    }

    private async Task OnWorkbenchChangedAsync()
    {
        Api.InvalidateGlobal();
        await LoadAsync();
    }

    private void PromptDeleteBrain(UniteInventoryItemDto brain)
    {
        _confirmDeleteAllOrphans = false;
        _unlinkedProblem = null;
        _confirmDeleteBrain = brain;
    }

    private void PromptDeleteAllOrphans()
    {
        _unlinkedOpen = true;
        _confirmDeleteBrain = null;
        _unlinkedProblem = null;
        _confirmDeleteAllOrphans = true;
    }

    private async Task DeleteUnlinkedBrainAsync(UniteInventoryItemDto brain)
    {
        var key = !string.IsNullOrWhiteSpace(brain.PolicySha256) ? brain.PolicySha256 : brain.Name;
        await RunUnlinkedDeleteAsync(() => Api.DeletePublishedBrainAsync(key), $"Deleted brain {brain.Name}");
    }

    private async Task DeleteAllOrphanBrainsAsync() =>
        await RunUnlinkedDeleteAsync(() => Api.DeleteOrphanBrainsAsync(), "Deleted brains without a local model");

    private async Task RunUnlinkedDeleteAsync(Func<Task<(TrainingDeleteResultDto? Result, string? Problem)>> delete, string lead)
    {
        _deleting = true;
        StatusMessage = null;
        _unlinkedProblem = null;
        try
        {
            var (result, problem) = await delete();
            if (problem is not null)
            {
                _unlinkedProblem = problem;
                return;
            }
            _confirmDeleteBrain = null;
            _confirmDeleteAllOrphans = false;
            Api.InvalidateGlobal();
            await LoadAsync();
            StatusMessage = TrainingDeleteText.Describe(result, lead);
        }
        catch (Exception ex)
        {
            _unlinkedProblem = FriendlyError.Describe(ex);
        }
        finally
        {
            _deleting = false;
        }
    }

    /// <summary>The brains a model pack copies, from the whole inventory so a search or filter on the page never leaves one out.</summary>
    private List<string> PackBrains(string modelId) => UniteModelPack.Brains(_data?.Items ?? [], modelId);

    private void TogglePack(string modelId)
    {
        _confirmDeleteModel = null;
        _confirmDeleteBehaviour = null;
        if (_packModel == modelId)
        {
            _packModel = null;
            return;
        }
        _packModel = modelId;
        _packProgress = null;
        if (_packResult?.ModelId != modelId)
            _packResult = null;
    }

    private void TogglePackRepo(string repo, bool on)
    {
        if (on)
            _packRepos.Add(repo);
        else
            _packRepos.Remove(repo);
    }

    /// <summary>
    /// Copy pack: for each ticked app, every brain of the model through the same export as Copy to apps. The first one sets
    /// the model up in the app (adopt + deploy-model); the rest find it there and add their brain to the app's index.
    /// </summary>
    private async Task CopyPackAsync(string modelId)
    {
        var brains = PackBrains(modelId);
        var repos = _exportRepos.Where(r => _packRepos.Contains(r)).ToList();
        if (brains.Count == 0 || repos.Count == 0)
            return;
        var name = UniteStepper.ModelName(modelId);
        _packBusy = true;
        _packResult = null;
        var log = new System.Text.StringBuilder();
        var failed = new List<string>();
        var total = brains.Count * repos.Count;
        var done = 0;
        try
        {
            foreach (var repo in repos)
            {
                foreach (var brain in brains)
                {
                    _packProgress = $"Copying {done + 1} of {total}: {brain} → {repo}…";
                    StateHasChanged();
                    var resp = await Api.ExportBrainToRepoAsync(brain, repo, adoptCreature: true, runAccept: _packAccept,
                        includeUe5Presets: repo.EndsWith("Unreal", StringComparison.Ordinal));
                    done++;
                    log.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"=== {brain} → {repo}: {(resp.Ok ? "OK" : "FAILED")} ===");
                    log.AppendLine(resp.Output);
                    log.AppendLine();
                    if (!resp.Ok)
                        failed.Add($"{brain} → {repo}");
                }
            }
            var summary = failed.Count == 0
                ? $"Copied {name} and {Plural(brains.Count, "brain")} to {string.Join(", ", repos)}{(_packAccept ? ", and checked each one there" : "")}."
                : $"{failed.Count} of {total} copies failed ({string.Join("; ", failed)}); the others worked. See Details.";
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

    private void PromptDeleteBehaviour(string modelId, UniteInventoryItemDto item)
    {
        if (string.IsNullOrWhiteSpace(item.BehaviourId))
            return;
        _confirmDeleteModel = null;
        _modelProblem = null;
        _confirmDeleteBehaviour = (modelId, item.BehaviourId, item.Name);
    }

    private async Task DeleteBehaviourAsync(string modelId, string behaviourId, string name) =>
        await RunDeleteAsync(() => Api.RemoveBehaviourAsync(behaviourId), $"Deleted {name}", modelId);

    private async Task DeleteModelAsync(string modelId, bool force = false) =>
        await RunDeleteAsync(() => Api.DeleteModelAsync(modelId, force), $"Deleted {UniteStepper.ModelName(modelId)}", modelId);

    private async Task WipeAllAsync() =>
        await RunDeleteAsync(() => Api.WipeAllAsync(WipeAllRequest.Phrase), "Deleted all non-deployed training, models and brains");

    private async Task RunDeleteAsync(Func<Task<(TrainingDeleteResultDto? Result, string? Problem)>> delete, string lead, string? modelId = null)
    {
        void Problem(string text)
        {
            if (modelId is null)
                _deleteProblem = text;
            else
                _modelProblem = (modelId, text);
        }

        _deleting = true;
        StatusMessage = null;
        _deleteProblem = null;
        _modelProblem = null;
        try
        {
            var (result, problem) = await delete();
            if (problem is not null)
            {
                Problem(problem);
                return;
            }
            _confirmDeleteModel = null;
            _confirmDeleteBehaviour = null;
            _confirmWipe = false;
            Api.InvalidateGlobal();
            await LoadAsync();
            StatusMessage = TrainingDeleteText.Describe(result, lead);
        }
        catch (Exception ex)
        {
            Problem(FriendlyError.Describe(ex));
        }
        finally
        {
            _deleting = false;
        }
    }
}
