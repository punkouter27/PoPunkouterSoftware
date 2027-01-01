using System.Text.Json;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Delete behaviour, Delete model and Delete ALL training and models (owner, 2026-12-08). One place for the rules:
/// <list type="bullet">
/// <item>Nothing is deleted while any affected run is training (the trainer would keep writing): stop it on Step 3 first.</item>
/// <item>A behaviour goes with everything it owns: its table rows (runs, candidates, versions) and each run's files
/// (the laptop folder, the cloud bucket folder, a copy pulled to this PC). Files go first, rows last, so a delete that
/// fails half-way can simply be pressed again.</item>
/// <item>Only models and published brains deployed to sibling UNITE apps (the Unreal apps and PoRobotTrain) are kept.
/// Every other published brain is removed from <c>unite/brains.json</c> and <c>stpobrains</c> (<c>brains.py remove</c>),
/// and every other model is removed on the PC (<c>scripts/global/remove_model.py</c>).</item>
/// </list>
/// </summary>
public sealed partial class TrainingWiper(UniteBehaviourStore store, GcpTrainingService cloud, BehaviourLaptopTrainer laptop,
    LocalTrainingService local, UniteCloudCreatures cloudModels, UniteCloudBrains cloudBrains, UniteToolsClient tools,
    ComputeBackendService compute, GlobalDataStore dataStore, IConfiguration config, TimeProvider clock, UniteHistoryService history,
    ILogger<TrainingWiper> logger, UniteFactoryCloudStore? factoryCloud = null)
{
    private string GitHubOwner => config["AppScan:Owner"] is { Length: > 0 } owner ? owner : "punkouter27";
    private string? GitHubToken => config["GitHub:PersonalAccessToken"] is { Length: > 0 } pat ? pat : null;

    private bool CanDeleteLocalModels =>
        laptop.IsAvailable && local.RepoRoot is { } root && File.Exists(RemoverScript(root));

    private bool CanDeleteRepoModelRemotely =>
        tools.IsConfigured && !string.IsNullOrWhiteSpace(GitHubToken);

    /// <summary>An outcome the endpoint turns into a response: a result (200), or a status code and the reason.</summary>
    public sealed record Outcome(TrainingDeleteResultDto? Result, int Status, string? Problem)
    {
        public static Outcome Done(TrainingDeleteResultDto result) => new(result, StatusCodes.Status200OK, null);
        public static Outcome Refused(int status, string problem) => new(null, status, problem);
    }

    private static Outcome TableUnavailable() => Outcome.Refused(StatusCodes.Status503ServiceUnavailable,
        "The behaviour table cannot be reached right now, so nothing was deleted. Try again in a minute.");

    /// <summary>Null when models and published brains can be deleted here (PC or Azure via tools service + GitHub), else why not.</summary>
    public string? ModelDeleteUnavailable =>
        CanDeleteLocalModels || CanDeleteRepoModelRemotely
            ? null
            : "Models and brains are managed on your PC: open http://localhost:8000 there to delete them.";

    /// <summary>Null when models made on the Azure site (the blob store) can be deleted here, else why not.</summary>
    public string? CloudModelDeleteUnavailable =>
        tools.IsConfigured ? null : "The UNITE tools service is not set up on this host, so cloud models cannot be deleted here.";

    /// <summary>Ids of true cloud-created models in the blob store (excludes built-in repo models that only have a cloud mesh overlay).</summary>
    public List<string> CloudModelIds()
    {
        var repoIds = dataStore.LoadUnite().Creatures
            .Where(c => !c.Cloud)
            .Select(c => c.Id)
            .ToHashSet(StringComparer.Ordinal);
        return [.. cloudModels.Current.Unite
            .Select(c => c.Id)
            .Where(id => !repoIds.Contains(id))];
    }

    private string? WorkspaceRoot => local.RepoRoot is { } root ? Directory.GetParent(root)?.FullName : null;

    private DeployedUniteAssets ScanDeployed() => DeployedUniteAssets.Scan(WorkspaceRoot);

    /// <summary>Model ids currently deployed in sibling UNITE apps (for the Step 1 UI).</summary>
    public List<string> DeployedModelIds()
    {
        if (!CanDeleteLocalModels || local.RepoRoot is not { } root)
            return [UniteCreatures.R1];

        var deployed = ScanDeployed();
        var creatures = Path.Combine(UnitePaths.UniteDir(root), "creatures");
        var ids = new SortedSet<string>(StringComparer.Ordinal) { UniteCreatures.R1 };
        if (Directory.Exists(creatures))
        {
            foreach (var dir in Directory.GetDirectories(creatures))
            {
                var id = Path.GetFileName(dir);
                if (deployed.IsModelDeployed(id))
                    ids.Add(id);
            }
        }

        return [.. ids];
    }

    private static string RemoverScript(string repoRoot) => Path.Combine(repoRoot, "scripts", "global", "remove_model.py");

    /// <summary>
    /// Automatically deletes any behaviour (plus its runs and non-deployed published brains) whose model directory
    /// no longer exists in <c>unite/creatures/</c> (owner, 2026-12-08). Runs on the PC only; skips any behaviour
    /// with an actively running training session.
    /// </summary>
    public async Task<int> PruneOrphanBehavioursAsync(CancellationToken ct)
    {
        if (!CanDeleteLocalModels || local.RepoRoot is not { } root)
            return 0;

        var creaturesDir = Path.Combine(UnitePaths.UniteDir(root), "creatures");
        if (!Directory.Exists(creaturesDir))
            return 0;

        var existingModels = Directory.GetDirectories(creaturesDir)
            .Select(Path.GetFileName)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
        if (existingModels.Count == 0)
            return 0;

        // Models made on the Azure site live in stpobrains/creatures/, not on this PC's disk: never prune their behaviours.
        if (cloudModels.IsEnabled)
        {
            var snap = cloudModels.Current.ReadAt == DateTimeOffset.MinValue
                ? await cloudModels.RefreshAsync(ct)
                : cloudModels.Current;
            if (snap.Problem is not null)
                return 0; // cloud store unreachable: skip pruning rather than risking cloud models' behaviours
            foreach (var c in snap.Unite)
                existingModels.Add(c.Id);
        }

        if (await store.ListAsync(ct) is not { Count: > 0 } records)
            return 0;

        var orphans = records.Where(r => !existingModels.Contains(UniteCreatures.OrDefault(r.Creature))).ToList();
        if (orphans.Count == 0)
            return 0;

        var deployed = ScanDeployed();
        var published = ReadPublishedBrains();
        var removedIds = new List<string>();

        foreach (var orphan in orphans)
        {
            var versions = await store.ListVersionsAsync(orphan.Id, ct) ?? [];
            var result = new TrainingDeleteResultDto();
            if (await DeleteBehavioursAsync([orphan], result, deleteRows: true, ct) is not null)
                continue; // still training or table error: leave it alone

            removedIds.Add(orphan.Id);
            var shas = versions.Select(v => v.PolicySha256).Where(s => !string.IsNullOrWhiteSpace(s))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (shas.Count > 0)
            {
                var matching = published.Where(b => shas.Contains(b.PolicySha256)).ToList();
                if (matching.Count > 0)
                    await RemovePublishedBrainsAsync(matching, deployed, result, ct);
            }
        }

        if (removedIds.Count > 0)
            logger.LogWarning("Auto-removed {Count} orphan behaviour(s) whose model was removed: {Ids}", removedIds.Count, string.Join(", ", removedIds));

        return removedIds.Count;
    }

    /// <summary>Delete behaviour: the behaviour, its runs, their files, and any non-deployed published brains it produced.</summary>
    public async Task<Outcome> DeleteBehaviourAsync(string id, bool force = false, CancellationToken ct = default)
    {
        var (found, record, _) = await store.GetAsync(id, ct);
        if (found == UniteBehaviourWrite.Missing)
            return Outcome.Refused(StatusCodes.Status404NotFound, $"There is no behaviour '{id}'.");
        if (record is null)
            return TableUnavailable();

        var versions = await store.ListVersionsAsync(id, ct);
        if (versions is null)
            return TableUnavailable();

        var result = new TrainingDeleteResultDto();
        if (await DeleteBehavioursAsync([record], result, deleteRows: true, ct, stopRunning: force) is { } refused)
            return refused;

        if (versions.Count > 0)
        {
            var shas = versions.Select(v => v.PolicySha256).Where(s => !string.IsNullOrWhiteSpace(s))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (shas.Count > 0)
            {
                if (CanDeleteLocalModels)
                {
                    var matching = ReadPublishedBrains().Where(b => shas.Contains(b.PolicySha256)).ToList();
                    if (matching.Count > 0)
                        await RemovePublishedBrainsAsync(matching, ScanDeployed(), result, ct);
                }
                else if (tools.IsConfigured || cloudBrains.IsEnabled)
                {
                    foreach (var sha in shas)
                    {
                        var (removed, _) = await RemoveCloudBrainByShaAsync(sha, ct);
                        if (removed)
                            result.Brains.Add(sha[..Math.Min(12, sha.Length)]);
                    }
                }
            }
        }

        if (local.RepoRoot is { } root)
            FactoryPriorities.RemoveBehaviour(root, record.Id, record.Creature, record.Skill, clock.GetUtcNow());

        await history.RecordAsync(HistoryKinds.Delete, $"behaviour:{record.Id}", $"Deleted behaviour “{record.Title}”", ct,
            behaviour: record, details: DeleteDetails(result));
        return Outcome.Done(result);
    }

    /// <summary>
    /// Delete all behaviors: stops active training, pauses the factory with auto-creation off, reads one table snapshot,
    /// and runs history archiving, bulk table deletion, cloud/local run cleanup, and brain unpublishing in parallel.
    /// All models in <c>unite/creatures/</c> and <c>_model_jobs</c> rows are kept intact.
    /// </summary>
    public async Task<Outcome> DeleteAllBehavioursAsync(CancellationToken ct)
    {
        var snapshotTask = store.ReadSnapshotAsync(ct);
        var now = clock.GetUtcNow();
        var alreadyStoppedRuns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stopTasks = new List<Task>();

        void QueueStopTrainingRun(FactoryTrainingDto tr)
        {
            if (string.IsNullOrWhiteSpace(tr.RunId) || !alreadyStoppedRuns.Add(tr.RunId))
                return;
            if (string.Equals(tr.Device, ComputeBackendIds.ColabGpu, StringComparison.OrdinalIgnoreCase)
                || tr.RunId.StartsWith("factory_colab_", StringComparison.OrdinalIgnoreCase))
            {
                stopTasks.Add(compute.TryStopColabRunAsync(tr.RunId, ct));
            }
            else if (tr.Device?.StartsWith("laptop", StringComparison.OrdinalIgnoreCase) == true)
            {
                laptop.ForceStop(tr.RunId);
            }
            else if (cloud.Mode != "unconfigured")
            {
                stopTasks.Add(BestEffortStopCloudAsync(tr.RunId, ct));
            }
        }

        if (local.RepoRoot is { } root)
        {
            FactoryControls.StopAll(root, now);
            FactoryControls.TryStopCycleProcess(root);

            if (laptop.ActiveRunId() is { } activeLaptop && alreadyStoppedRuns.Add(activeLaptop))
                laptop.ForceStop(activeLaptop);

            var factoryStatus = FactoryStatusReader.ReadFile(root);
            foreach (var tr in factoryStatus.Training)
                QueueStopTrainingRun(tr);
        }

        if (factoryCloud?.IsEnabled == true)
        {
            if (await factoryCloud.ReadAsync(ct) is { Training.Count: > 0 } cloudFactoryStatus)
            {
                foreach (var tr in cloudFactoryStatus.Training)
                    QueueStopTrainingRun(tr);
            }
            stopTasks.Add(factoryCloud.StopAndClearBehavioursAsync(now, ct));
        }

        if (await snapshotTask is not { } snapshot)
            return TableUnavailable();

        foreach (var session in snapshot.Sessions)
        {
            if (session.State != SessionStates.Running || !alreadyStoppedRuns.Add(session.RunId))
                continue;
            if (session.Target == TrainingTargets.Cloud)
            {
                stopTasks.Add(Task.WhenAll(
                    compute.TryStopColabRunAsync(session.RunId, ct),
                    cloud.Mode != "unconfigured" ? BestEffortStopCloudAsync(session.RunId, ct) : Task.CompletedTask));
            }
            else
            {
                laptop.ForceStop(session.RunId);
            }
        }

        if (stopTasks.Count > 0)
            await Task.WhenAll(stopTasks);

        // Collect all published SHAs and (creature, skill) prefixes from the in-memory snapshot (zero extra table reads).
        var versionShas = snapshot.Versions
            .Select(v => v.Version.PolicySha256)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var deletedNamePrefixes = snapshot.Records
            .Select(r => $"{UniteCreatures.OrDefault(r.Creature)}_{r.Skill}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var archiveSnapshot = new UniteTableSnapshot
        {
            Records = snapshot.Records,
            Sessions = snapshot.Sessions,
            Versions = snapshot.Versions,
            Candidates = snapshot.Candidates,
            Skills = snapshot.Skills,
        };
        var archiveTask = history.ArchiveSnapshotAsync(archiveSnapshot, ct);
        var tableDeleteTask = store.DeleteAllBehavioursAndSkillsAsync(ct);

        var cloudSessions = snapshot.Sessions.Where(s => s.Target == TrainingTargets.Cloud).ToList();
        var cloudFilesTask = DeleteCloudRunFilesInParallelAsync(cloudSessions, ct);

        var localFilesTask = Task.Run(() =>
        {
            var (deleted, problems) = laptop.DeleteAllRuns();
            var pulledNotes = new TrainingDeleteResultDto();
            DeletePulledCloudRuns(pulledNotes);
            return (deleted, notes: problems.Concat(pulledNotes.Notes).ToList());
        }, ct);

        var brainsTask = RemoveMatchingBrainsAsync(versionShas, deletedNamePrefixes, ct);

        await Task.WhenAll(archiveTask, tableDeleteTask, cloudFilesTask, localFilesTask, brainsTask);

        if (tableDeleteTask.Result is null)
            return TableUnavailable();

        var localSessionsCount = snapshot.Sessions.Count(s => s.Target != TrainingTargets.Cloud);
        var result = new TrainingDeleteResultDto
        {
            Behaviours = [.. snapshot.Records.Select(r => r.Title)],
            Runs = cloudSessions.Count + Math.Max(localFilesTask.Result.deleted, localSessionsCount),
        };
        result.Brains.AddRange(brainsTask.Result.Brains);
        result.Notes.AddRange(cloudFilesTask.Result);
        result.Notes.AddRange(localFilesTask.Result.notes);
        result.Notes.AddRange(brainsTask.Result.Notes);

        if (local.RepoRoot is { } repoRoot)
        {
            FactoryPriorities.Save(repoRoot, [], now);
            FactoryStatusReader.ClearAllBehaviours(repoRoot);
        }

        dataStore.InvalidateCache();
        logger.LogWarning("Delete all behaviors: {Behaviours} behaviours, {Runs} runs, {Brains} brains (models kept)",
            result.Behaviours.Count, result.Runs, result.Brains.Count);
        await history.RecordAsync(HistoryKinds.Wipe, "behaviours",
            $"Deleted all behaviors: {result.Behaviours.Count} behaviour(s), {result.Runs} run(s)", ct,
            details: DeleteDetails(result));
        return Outcome.Done(result);
    }

    private async Task BestEffortStopCloudAsync(string runId, CancellationToken ct)
    {
        try
        {
            await cloud.RequestStopAsync(runId, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Best effort: stopping runs should never block wiping behaviors.
        }
    }

    private async Task<List<string>> DeleteCloudRunFilesInParallelAsync(List<UniteBehaviourSession> cloudSessions, CancellationToken ct)
    {
        if (cloudSessions.Count == 0)
            return [];
        using var gate = new SemaphoreSlim(16, 16);
        var notes = await Task.WhenAll(cloudSessions.Select(async session =>
        {
            await gate.WaitAsync(ct);
            try
            {
                return await cloud.DeleteRunFilesAsync(session.RunId, ct);
            }
            finally
            {
                gate.Release();
            }
        }));
        return [.. notes.OfType<string>()];
    }

    private async Task<TrainingDeleteResultDto> RemoveMatchingBrainsAsync(
        HashSet<string> versionShas, HashSet<string> deletedNamePrefixes, CancellationToken ct)
    {
        var brainsResult = new TrainingDeleteResultDto();
        if (CanDeleteLocalModels)
        {
            var matching = ReadPublishedBrains()
                .Where(b => versionShas.Contains(b.PolicySha256)
                    || deletedNamePrefixes.Any(prefix =>
                        string.Equals(b.Name, prefix, StringComparison.OrdinalIgnoreCase)
                        || b.Name.StartsWith(prefix + "_", StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (matching.Count > 0)
            {
                await RemovePublishedBrainsAsync(matching, ScanDeployed(), brainsResult, ct);
                if (cloudBrains.IsEnabled)
                    await cloudBrains.RefreshAsync(ct);
            }
        }
        else if (tools.IsConfigured || cloudBrains.IsEnabled)
        {
            if (cloudBrains.IsEnabled && cloudBrains.Current.ReadAt == DateTimeOffset.MinValue)
                await cloudBrains.RefreshAsync(ct);
            var matching = cloudBrains.Current.Brains
                .Where(b => versionShas.Contains(b.PolicySha256)
                    || deletedNamePrefixes.Any(prefix =>
                        string.Equals(b.Name, prefix, StringComparison.OrdinalIgnoreCase)
                        || b.Name.StartsWith(prefix + "_", StringComparison.OrdinalIgnoreCase)))
                .ToList();
            foreach (var brain in matching)
            {
                var (removed, _) = await RemoveCloudBrainByShaAsync(brain.PolicySha256, ct);
                if (removed)
                    brainsResult.Brains.Add(brain.Name);
            }
        }
        return brainsResult;
    }

    /// <summary>
    /// Delete model: stops all in-progress training (Colab, GCP Spot VM, laptop), removes queued/factory entries,
    /// deletes every behaviour of the model (complete, training, or untrained) and unused AI skills, then removes both
    /// cloud and local model/brain traces. Never the Unitree R1; deployed models require <paramref name="force"/>.
    /// </summary>
    public async Task<Outcome> DeleteModelAsync(string id, bool force = false, CancellationToken ct = default)
    {
        if (!BehaviourIds.IsValid(id))
            return Outcome.Refused(StatusCodes.Status400BadRequest, $"'{id}' is not a model id.");
        if (id == UniteCreatures.R1)
            return Outcome.Refused(StatusCodes.Status409Conflict, "The Unitree R1 is your physical robot twin: it cannot be deleted.");

        if (cloudModels.IsEnabled && cloudModels.Current.ReadAt == DateTimeOffset.MinValue)
            await cloudModels.RefreshAsync(ct);

        var hasCloud = cloudModels.Current.Has(id);
        var canDeleteLocal = CanDeleteLocalModels && local.RepoRoot is not null;
        var canDeleteRemoteRepo = !canDeleteLocal && CanDeleteRepoModelRemotely;
        var hasLocalDir = canDeleteLocal && Directory.Exists(UnitePaths.CreatureDir(local.RepoRoot!, id));
        var inRepoCatalog = dataStore.LoadUnite().Creatures.Any(c => !c.Cloud && string.Equals(c.Id, id, StringComparison.Ordinal));
        var inLocalCatalog = canDeleteLocal && inRepoCatalog;
        var inRemoteRepoCatalog = canDeleteRemoteRepo && inRepoCatalog;

        if (!canDeleteLocal && !canDeleteRemoteRepo && (inRepoCatalog || !hasCloud))
            return Outcome.Refused(StatusCodes.Status409Conflict, ModelDeleteUnavailable!);
        if (hasCloud && !hasLocalDir && !inLocalCatalog && !inRemoteRepoCatalog && CloudModelDeleteUnavailable is { } cloudWhy)
            return Outcome.Refused(StatusCodes.Status409Conflict, cloudWhy);
        if (!hasCloud && !hasLocalDir && !inLocalCatalog && !inRemoteRepoCatalog)
            return Outcome.Refused(StatusCodes.Status404NotFound, $"There is no model '{id}'.");

        var deployed = canDeleteLocal ? ScanDeployed() : new DeployedUniteAssets();
        var apps = canDeleteLocal ? deployed.AppsUsingModel(id) : [];
        if (apps.Count > 0 && !force)
            return Outcome.Refused(StatusCodes.Status409Conflict, $"Model '{id}' is deployed in {string.Join(", ", apps)} and cannot be deleted.");

        if (await store.ListAsync(ct) is not { } records)
            return TableUnavailable();

        var result = new TrainingDeleteResultDto();
        var own = records.Where(r => UniteCreatures.OrDefault(r.Creature) == id).ToList();
        var ownIds = own.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);

        // 1. Stop any active Colab or factory-launched cloud runs for this model FIRST (in parallel).
        var alreadyStoppedRuns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var colabStopTask = compute.StopColabRunsForModelAsync(id, ownIds, ct);
        var factoryCloudStopTasks = new List<Task>();

        if (local.RepoRoot is { } factoryRoot)
        {
            var factoryStatus = FactoryStatusReader.ReadFile(factoryRoot);
            foreach (var tr in factoryStatus.Training.Where(t =>
                         string.Equals(t.Creature, id, StringComparison.OrdinalIgnoreCase)
                         || (!string.IsNullOrWhiteSpace(t.Behaviour) && ownIds.Contains(t.Behaviour))))
            {
                if (string.IsNullOrWhiteSpace(tr.RunId) || !alreadyStoppedRuns.Add(tr.RunId))
                    continue;
                if (string.Equals(tr.Device, ComputeBackendIds.LaptopCpu, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(tr.Device, ComputeBackendIds.LaptopGpu, StringComparison.OrdinalIgnoreCase))
                {
                    laptop.ForceStop(tr.RunId);
                }
                else if (cloud.Mode != "unconfigured"
                         && !string.Equals(tr.Device, ComputeBackendIds.ColabGpu, StringComparison.OrdinalIgnoreCase))
                {
                    factoryCloudStopTasks.Add(cloud.RequestStopAsync(tr.RunId, ct));
                }
            }
        }

        var colabStops = await colabStopTask;
        if (factoryCloudStopTasks.Count > 0)
            await Task.WhenAll(factoryCloudStopTasks);

        foreach (var colabStop in colabStops)
        {
            if (!string.IsNullOrWhiteSpace(colabStop.RunId))
                alreadyStoppedRuns.Add(colabStop.RunId);
            if (colabStop.Ok)
                logger.LogInformation("Stopped active Colab run {RunId} while deleting model {Id}", colabStop.RunId, id);
            else if (!string.IsNullOrWhiteSpace(colabStop.Output))
                result.Notes.Add(colabStop.Output);
        }

        // 2. Stop all running behaviour sessions, delete every run's files, and remove all behaviour rows.
        if (await DeleteBehavioursAsync(own, result, deleteRows: true, ct, stopRunning: true, alreadyStoppedRuns) is { } refused)
            return refused;

        // 3. Delete orphaned AI-generated skills owned solely by this model's deleted behaviours.
        var usedByOthers = records
            .Where(r => !ownIds.Contains(r.Id))
            .Select(r => r.Skill)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidateSkills = own
            .Select(r => r.Skill)
            .Where(s => !string.IsNullOrWhiteSpace(s) && !usedByOthers.Contains(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (candidateSkills.Count > 0)
        {
            await Task.WhenAll(candidateSkills.Select(async skillId =>
            {
                var (skillFound, _) = await store.GetSkillAsync(skillId, ct);
                if (skillFound == UniteBehaviourWrite.Ok)
                    await store.DeleteSkillAsync(skillId, ct);
            }));
        }

        // 4. Remove queued / priority / charter / status entries for this model and its behaviours.
        if (local.RepoRoot is { } repoRoot)
        {
            FactoryPriorities.RemoveForModel(repoRoot, id, ownIds, clock.GetUtcNow());
            FactoryCharacters.Remove(repoRoot, id);
            FactoryCharter.RemoveModelReferences(repoRoot, id);
            FactoryStatusReader.RemoveModelReferences(repoRoot, id, ownIds);
        }

        // 5. Delete cloud model and cloud brains when configured / present.
        // Remote repo-model deletes (Azure) prune brains and push remove_model.py via ca-unite-tools (which owns blob write RBAC).
        if (inRemoteRepoCatalog)
        {
            var (removedBrains, brainProblem) = await tools.RemoveBrainsAsync(id, allowBuiltIn: true, keepBlobs: true, ct);
            foreach (var name in removedBrains)
            {
                if (!result.Brains.Contains(name, StringComparer.Ordinal))
                    result.Brains.Add(name);
            }
            if (brainProblem is not null)
                result.Notes.Add($"Its cloud brains were kept: {brainProblem}");
            else if (removedBrains.Count > 0 && cloudBrains.IsEnabled)
                await cloudBrains.RefreshAsync(ct);

            var (repoStatus, sha, repoProblem) = await tools.DeleteRepoModelAsync(
                id, GitHubOwner, "PoPunkouterSoftware", GitHubToken!, ct);
            if (repoProblem is not null)
                return Outcome.Refused(repoStatus, repoProblem);

            if (!result.Models.Contains(id, StringComparer.Ordinal))
                result.Models.Add(id);
            dataStore.MarkModelDeleted(id);
            if (hasCloud)
                await cloudModels.RefreshAsync(ct);
            if (!string.IsNullOrWhiteSpace(sha))
                result.Notes.Add($"Removed '{id}' from PoPunkouterSoftware on GitHub (commit {sha}); Azure will redeploy shortly.");
        }
        else
        {
            var hasCloudBrains = cloudBrains.Current.Brains.Any(b => string.Equals(UniteCreatures.OrDefault(b.Creature), id, StringComparison.Ordinal));
            if (hasCloud || (!canDeleteLocal && tools.IsConfigured && hasCloudBrains))
            {
                if (CloudModelDeleteUnavailable is { } unavailableCloud)
                {
                    result.Notes.Add($"Cloud traces were kept: {unavailableCloud}");
                }
                else
                {
                    var (removedCloudBrains, unpublishProblem) = await tools.RemoveBrainsAsync(id, ct);
                    foreach (var name in removedCloudBrains)
                    {
                        if (!result.Brains.Contains(name, StringComparer.Ordinal))
                            result.Brains.Add(name);
                    }
                    if (unpublishProblem is not null)
                        result.Notes.Add($"Its cloud brains were kept: {unpublishProblem}");
                    else if (removedCloudBrains.Count > 0)
                        await cloudBrains.RefreshAsync(ct);

                    if (hasCloud)
                    {
                        var (status, problem) = await tools.DeleteAsync(id, ct);
                        if (problem is not null && status != StatusCodes.Status404NotFound)
                        {
                            if (!canDeleteLocal)
                                return Outcome.Refused(status, problem);
                            result.Notes.Add($"Cloud model blobs could not be deleted: {problem}");
                        }
                        else
                        {
                            await cloudModels.RefreshAsync(ct);
                            if (!result.Models.Contains(id, StringComparer.Ordinal))
                                result.Models.Add(id);
                        }
                    }
                }
            }
        }

        // 6. Delete local published brains, mirrored stpobrains package blobs, and all local files/caches/logs via remove_model.py.
        if (canDeleteLocal)
        {
            var mirrorCleanupTask = !hasCloud && cloudModels.IsEnabled
                ? cloudModels.DeleteLocalPackageAsync(id, ct)
                : Task.FromResult(0);
            var ownBrains = ReadPublishedBrains().Where(b => string.Equals(b.Creature, id, StringComparison.Ordinal)).ToList();
            if (ownBrains.Count > 0)
            {
                await RemovePublishedBrainsAsync(ownBrains, deployed, result, ct);
                if (cloudBrains.IsEnabled)
                    await cloudBrains.RefreshAsync(ct);
            }

            await RemoveModelFilesAsync(id, result, ct);
            await mirrorCleanupTask;
            if (apps.Count > 0)
                result.Notes.Add($"Sibling app{(apps.Count == 1 ? "" : "s")} keep their own deployed copies: {string.Join(", ", apps)}.");
        }

        dataStore.InvalidateCache();
        logger.LogInformation("Deleted model {Id} (cloud={HasCloud}, local={CanLocal}) and {Count} behaviour(s)",
            id, hasCloud, canDeleteLocal, own.Count);
        await history.RecordAsync(HistoryKinds.Delete, $"model:{id}", $"Deleted model {id}", ct, creature: id,
            target: hasCloud && !canDeleteLocal ? TrainingTargets.Cloud : TrainingTargets.Laptop, details: DeleteDetails(result));
        return Outcome.Done(result);
    }

    /// <summary>
    /// Delete ALL training and models: every behaviour (retired ones and AI-generated skills too), every run's files,
    /// every laptop run folder (adopted or not), every non-deployed published brain, and every non-deployed model.
    /// Only models and published brains deployed to sibling UNITE apps are kept.
    /// </summary>
    public async Task<Outcome> WipeAllAsync(CancellationToken ct)
    {
        if (await store.ListAsync(ct) is not { } records)
            return TableUnavailable();

        var result = new TrainingDeleteResultDto();
        if (await DeleteBehavioursAsync(records, result, deleteRows: false, ct) is { } refused)
            return refused;

        // Run folders no behaviour lists (never adopted, or left by an older delete) would be adopted back later.
        var (orphans, problems) = laptop.DeleteAllRuns();
        result.Runs += orphans;
        result.Notes.AddRange(problems);
        DeletePulledCloudRuns(result);

        // The history keeps what Delete ALL removes: every behaviour's runs and versions, the AI skills and the model builds.
        foreach (var record in records)
            await history.ArchiveBehaviourAsync(record, ct);
        await history.ArchiveSharedRowsAsync(ct);

        if (await store.DeleteEverythingAsync(ct) is null)
            return TableUnavailable();
        result.Behaviours = [.. records.Select(r => r.Title).Order(StringComparer.Ordinal)];

        if (!CanDeleteLocalModels)
        {
            result.Notes.Add("Models and brains were kept: Delete ALL of repo files runs on your PC (http://localhost:8000).");
        }
        else
        {
            var deployed = ScanDeployed();
            if (deployed.AppsScanned == 0)
            {
                result.Notes.Add("No sibling UNITE apps were found beside this repo, so models and brains were kept to avoid deleting ones deployed to other apps.");
            }
            else
            {
                await RemovePublishedBrainsAsync(ReadPublishedBrains(), deployed, result, ct);

                var creatures = Path.Combine(UnitePaths.UniteDir(local.RepoRoot!), "creatures");
                var keptModels = new List<string>();
                if (Directory.Exists(creatures))
                {
                    foreach (var dir in Directory.GetDirectories(creatures).Order(StringComparer.Ordinal))
                    {
                        var id = Path.GetFileName(dir);
                        if (!BehaviourIds.IsValid(id))
                            continue;
                        var apps = deployed.AppsUsingModel(id);
                        if (apps.Count > 0)
                            keptModels.Add($"{id} ({FormatApps(apps)})");
                        else if (id == UniteCreatures.R1)
                            keptModels.Add(id);
                        else
                            await RemoveModelFilesAsync(id, result, ct);
                    }
                }

                if (keptModels.Count > 0)
                    result.Notes.Add($"Kept deployed model{(keptModels.Count == 1 ? "" : "s")}: {string.Join(", ", keptModels)}.");
            }
        }

        logger.LogWarning("Delete ALL: {Behaviours} behaviours, {Runs} runs, {Brains} brains, models {Models}",
            result.Behaviours.Count, result.Runs, result.Brains.Count, string.Join(", ", result.Models));
        await history.RecordAsync(HistoryKinds.Wipe, "all", $"Deleted ALL: {result.Behaviours.Count} behaviour(s), {result.Runs} run(s)", ct,
            details: DeleteDetails(result));
        return Outcome.Done(result);
    }

    /// <summary>
    /// When <paramref name="stopRunning"/> is false, refuses (409) when any of <paramref name="records"/> is training;
    /// when true, stops every active session (Colab, GCP Spot VM, laptop process) without probing live cloud state first,
    /// then deletes each run's files and (when <paramref name="deleteRows"/>) each behaviour's rows in parallel.
    /// Null when it went through.
    /// </summary>
    private async Task<Outcome?> DeleteBehavioursAsync(List<UniteBehaviourRecord> records, TrainingDeleteResultDto result,
        bool deleteRows, CancellationToken ct, bool stopRunning = false, HashSet<string>? alreadyStoppedRuns = null)
    {
        if (records.Count == 0)
            return null;

        const int maxConcurrency = 8;
        using var gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);

        // Fetch sessions for all behaviours concurrently; skip RefreshAsync when stopRunning is true
        // because we are unconditionally stopping and removing every session rather than checking whether to refuse.
        var sessionLoadTasks = records.Select(async record =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var stored = await store.ListSessionsAsync(record.Id, ct);
                if (stored is null)
                    return (Record: record, Sessions: (List<UniteBehaviourSession>?)null);
                var resolved = stopRunning
                    ? stored
                    : await GlobalBehaviourEndpoints.RefreshAsync(stored, store, cloud, laptop, clock, ct);
                return (Record: record, Sessions: (List<UniteBehaviourSession>?)resolved);
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        var loaded = await Task.WhenAll(sessionLoadTasks);
        if (loaded.Any(x => x.Sessions is null))
            return TableUnavailable();

        var sessions = loaded.ToDictionary(x => x.Record.Id, x => x.Sessions!, StringComparer.Ordinal);

        if (stopRunning)
        {
            var toStop = records
                .SelectMany(r => sessions[r.Id])
                .Where(s => s.State == SessionStates.Running
                            && (alreadyStoppedRuns is null || alreadyStoppedRuns.Add(s.RunId)))
                .ToList();

            if (toStop.Count > 0)
            {
                await Task.WhenAll(toStop.Select(async session =>
                {
                    await gate.WaitAsync(ct);
                    try
                    {
                        if (session.Target == TrainingTargets.Cloud)
                        {
                            var colabTask = compute.TryStopColabRunAsync(session.RunId, ct);
                            var gcpTask = cloud.Mode != "unconfigured"
                                ? cloud.RequestStopAsync(session.RunId, ct)
                                : Task.CompletedTask;
                            await Task.WhenAll(colabTask, gcpTask);
                        }
                        else
                        {
                            laptop.ForceStop(session.RunId);
                        }
                    }
                    finally
                    {
                        gate.Release();
                    }
                }));
            }
        }
        else
        {
            var training = records.Where(r => sessions[r.Id].Any(s => s.State == SessionStates.Running)).ToList();
            if (training.Count == 1 && UniteBehaviourCatalog.DeleteProblem(training[0], training: true) is { } one)
                return Outcome.Refused(StatusCodes.Status409Conflict, one);
            if (training.Count > 1)
                return Outcome.Refused(StatusCodes.Status409Conflict,
                    $"{string.Join(", ", training.Select(r => r.Title))} are training now. Stop them on UNITE Home first, then delete. Nothing was deleted.");
        }

        // Delete every run's files in parallel (keeping result.Notes in deterministic record/session order).
        var allSessions = records.SelectMany(r => sessions[r.Id]).ToList();
        if (allSessions.Count > 0)
        {
            var deleteFileNotes = await Task.WhenAll(allSessions.Select(async session =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    return session.Target == TrainingTargets.Cloud
                        ? await cloud.DeleteRunFilesAsync(session.RunId, ct)
                        : laptop.DeleteRun(session.RunId);
                }
                finally
                {
                    gate.Release();
                }
            }));

            result.Runs += allSessions.Count;
            foreach (var note in deleteFileNotes)
            {
                if (note is not null)
                    result.Notes.Add(note);
            }
        }

        if (!deleteRows)
            return null;

        // Archive and delete each behaviour's rows in parallel (passing preloaded sessions to avoid duplicate queries).
        var rowDeleteOutcomes = await Task.WhenAll(records.Select(async record =>
        {
            await gate.WaitAsync(ct);
            try
            {
                await history.ArchiveBehaviourAsync(record, ct, sessions[record.Id]);
                var outcome = await store.DeleteBehaviourAsync(record.Id, ct);
                return (Record: record, Outcome: outcome);
            }
            finally
            {
                gate.Release();
            }
        }));

        if (rowDeleteOutcomes.Any(x => x.Outcome == UniteBehaviourWrite.Unavailable))
            return TableUnavailable();

        foreach (var item in rowDeleteOutcomes)
            result.Behaviours.Add(item.Record.Title);

        return null;
    }

    /// <summary>What a delete removed, one fact per line, for its History row.</summary>
    private static IEnumerable<string> DeleteDetails(TrainingDeleteResultDto result)
    {
        if (result.Behaviours.Count > 0) yield return $"Behaviours: {string.Join(", ", result.Behaviours)}";
        yield return $"Runs removed: {result.Runs}";
        if (result.Brains.Count > 0) yield return $"Brains removed: {string.Join(", ", result.Brains)}";
        if (result.Models.Count > 0) yield return $"Models removed: {string.Join(", ", result.Models)}";
        foreach (var note in result.Notes)
            yield return $"Note: {note}";
    }

    private static string FormatApps(IReadOnlyList<string> apps) =>
        apps.Count <= 2 ? string.Join(", ", apps) : $"{apps.Count} apps";

    /// <summary>Delete ALL: every copy <c>gcp_queue.py pull</c> left on this PC (their bucket folders went with their runs).</summary>
    private void DeletePulledCloudRuns(TrainingDeleteResultDto result)
    {
        if (cloud.RepoRoot is not { } repo)
            return;
        var root = Path.Combine(repo, GcpTrainingService.PulledRunsDir);
        if (!Directory.Exists(root))
            return;
        foreach (var dir in Directory.GetDirectories(root))
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result.Notes.Add($"The pulled cloud run {Path.GetFileName(dir)} could not be deleted ({ex.Message}).");
            }
        }
    }

    /// <summary>Runs <c>remove_model.py</c> (stdlib only; direct Python avoids uv startup overhead) and records what it removed.</summary>
    private async Task RemoveModelFilesAsync(string id, TrainingDeleteResultDto result, CancellationToken ct)
    {
        var repo = local.RepoRoot!;
        var py = UniteToolRunner.FindLocalRobottrainPython(repo) ?? "python";
        var direct = await ProcessRunner.RunAsync(py, ["-X", "utf8", RemoverScript(repo), id], repo, TimeSpan.FromMinutes(2), ct: ct);
        bool ok;
        string output;
        if (direct.Started)
        {
            ok = direct.Succeeded;
            output = (direct.Stdout + "\n" + direct.Stderr).Trim();
        }
        else
        {
            (ok, output) = await UniteToolRunner.RunAsync(repo, UniteToolRunner.UvArgs(), ["-X", "utf8", RemoverScript(repo), id], logger, ct);
        }
        var line = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault(l => l.StartsWith('{'));
        List<string> problems = [];
        if (line is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("problems", out var p) && p.ValueKind == JsonValueKind.Array)
                    problems = [.. p.EnumerateArray().Select(x => x.GetString()).OfType<string>()];
            }
            catch (JsonException)
            {
                // The tool's last line was not its result: treated like any failed run below.
            }
        }

        if (ok && problems.Count == 0)
        {
            if (!result.Models.Contains(id, StringComparer.Ordinal))
                result.Models.Add(id);
        }
        else
            result.Notes.Add($"Model {id} was not fully deleted: " + (problems.Count > 0 ? string.Join(" ", problems) : output.Trim()));
    }
}
