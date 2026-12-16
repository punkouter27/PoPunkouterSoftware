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
            if (train.Ok)
            {
                StatusMessage = train.Mode == "queued"
                    ? $"Added '{saved.Title}' to the Training Queue (#1) — starts automatically on Google Cloud when the active run finishes."
                    : $"Created '{saved.Title}' and started training on {TrainingTargets.Label(target)}.";
            }
            else
            {
                OpenBehaviour(saved.Id, UniteStages.Train);
                _modelProblem = (modelId, $"Created '{saved.Title}', but training did not start: {UniteAutopilot.FirstLine(train.Output)} Start it from 2. Train.");
            }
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

    private async Task QuickTrainBehaviourAsync(string modelId, UniteInventoryItemDto item)
    {
        if (string.IsNullOrWhiteSpace(item.BehaviourId) || _rowTrainBusy is not null)
            return;
        _rowTrainBusy = item.BehaviourId;
        StatusMessage = null;
        _modelProblem = null;
        try
        {
            var target = GetQuickTarget(modelId);
            var train = await Api.TrainBehaviourAsync(item.BehaviourId, new BehaviourTrainRequest
            {
                Target = target,
                Pipeline = target == TrainingTargets.Laptop,
            });
            Api.InvalidateGlobal();
            await LoadAsync();
            if (train.Ok)
            {
                StatusMessage = train.Mode == "queued"
                    ? $"Added '{item.Name}' to the Training Queue (#1) — starts automatically on Google Cloud when the active run finishes."
                    : $"Started training '{item.Name}' on {TrainingTargets.Label(target)}.";
            }
            else
            {
                _modelProblem = (modelId, $"Could not start '{item.Name}': {UniteAutopilot.FirstLine(train.Output)}");
            }
        }
        catch (Exception ex)
        {
            _modelProblem = (modelId, FriendlyError.Describe(ex));
        }
        finally
        {
            _rowTrainBusy = null;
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

    private Task OpenAddBehaviourDrawerAsync(string modelId) => OpenAddBehaviourDrawerAsync(modelId, title: null, learn: null);

    private async Task OpenAddBehaviourDrawerAsync(string modelId, string? title, string? learn)
    {
        _editingBehaviour = null;
        _editForm = new UniteBehaviourEditRequest
        {
            Creature = modelId,
            Title = GlobalFormat.Shorten(title, UniteBehaviourEditRequestValidator.MaxTitle),
            Requirements = GlobalFormat.Shorten(learn, UniteBehaviourEditRequestValidator.MaxRequirements),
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

    private void OnPackReposChanged(object? value)
    {
        var allowed = UnrealExportRepos.ToHashSet(StringComparer.Ordinal);
        _packSelectedRepos = value is IEnumerable<string> list
            ? [.. list.Where(r => allowed.Contains(r)).Distinct(StringComparer.Ordinal)]
            : [];
    }

    /// <summary>
    /// Copy pack: for each selected Unreal app repo, clones it from GitHub, adopts the model, copies every brain in the
    /// pack (hash checked) + UE5 presets, commits, and pushes back to GitHub.
    /// </summary>
    private async Task CopyPackAsync(string modelId)
    {
        var brains = PackBrains(modelId);
        var allowed = UnrealExportRepos.ToHashSet(StringComparer.Ordinal);
        var repos = _packSelectedRepos.Where(r => allowed.Contains(r)).ToList();
        if (brains.Count == 0 || repos.Count == 0)
            return;
        var name = UniteStepper.ModelName(modelId);
        _packBusy = true;
        _packResult = null;
        var log = new System.Text.StringBuilder();
        var failed = new List<string>();
        var done = 0;
        try
        {
            foreach (var repo in repos)
            {
                _packProgress = $"Pushing {done + 1} of {repos.Count}: {name} ({Plural(brains.Count, "brain")}) → {repo} on GitHub…";
                StateHasChanged();
                var resp = await Api.CopyModelPackToGitHubAsync(modelId, brains, repo, runAccept: _packAccept, includeUe5Presets: true);
                done++;
                log.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"=== {name} → {repo} (GitHub): {(resp.Ok ? "OK" : "FAILED")} ===");
                log.AppendLine(resp.Output);
                log.AppendLine();
                if (!resp.Ok)
                    failed.Add(repo);
            }
            var summary = failed.Count == 0
                ? $"Pushed {name} and {Plural(brains.Count, "brain")} to GitHub: {string.Join(", ", repos)}{(_packAccept ? " (acceptance passed)" : "")}."
                : $"{failed.Count} of {repos.Count} GitHub repo push(es) failed ({string.Join(", ", failed)}). See Details.";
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
