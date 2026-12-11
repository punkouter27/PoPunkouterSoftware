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
/// Every other published brain is removed from <c>docs/unite/brains.json</c> and <c>stpobrains</c> (<c>brains.py remove</c>),
/// and every other model is removed on the PC (<c>scripts/global/remove_model.py</c>).</item>
/// </list>
/// </summary>
public sealed class TrainingWiper(UniteBehaviourStore store, GcpTrainingService cloud, BehaviourLaptopTrainer laptop,
    LocalTrainingService local, UniteCloudCreatures cloudModels, UniteCloudBrains cloudBrains, UniteToolsClient tools, TimeProvider clock,
    UniteHistoryService history, ILogger<TrainingWiper> logger)
{
    /// <summary>An outcome the endpoint turns into a response: a result (200), or a status code and the reason.</summary>
    public sealed record Outcome(TrainingDeleteResultDto? Result, int Status, string? Problem)
    {
        public static Outcome Done(TrainingDeleteResultDto result) => new(result, StatusCodes.Status200OK, null);
        public static Outcome Refused(int status, string problem) => new(null, status, problem);
    }

    private static Outcome TableUnavailable() => Outcome.Refused(StatusCodes.Status503ServiceUnavailable,
        "The behaviour table cannot be reached right now, so nothing was deleted. Try again in a minute.");

    /// <summary>Null when models and published brains can be deleted here, else why not (plain words for the page).</summary>
    public string? ModelDeleteUnavailable =>
        laptop.IsAvailable && local.RepoRoot is { } root && File.Exists(RemoverScript(root))
            ? null
            : "Models and brains are managed on your PC: open http://localhost:8000 there to delete them.";

    /// <summary>Null when models made on the Azure site (the blob store) can be deleted here, else why not.</summary>
    public string? CloudModelDeleteUnavailable =>
        tools.IsConfigured ? null : "The UNITE tools service is not set up on this host, so cloud models cannot be deleted here.";

    /// <summary>Ids of the models kept in the blob store (made on the Azure site).</summary>
    public List<string> CloudModelIds() => [.. cloudModels.Current.Unite.Select(c => c.Id)];

    private string? WorkspaceRoot => local.RepoRoot is { } root ? Directory.GetParent(root)?.FullName : null;

    private DeployedUniteAssets ScanDeployed() => DeployedUniteAssets.Scan(WorkspaceRoot);

    /// <summary>Model ids currently deployed in sibling UNITE apps (for the Step 1 UI).</summary>
    public List<string> DeployedModelIds()
    {
        if (ModelDeleteUnavailable is not null || local.RepoRoot is not { } root)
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
    /// no longer exists in <c>docs/unite/creatures/</c> (owner, 2026-12-08). Runs on the PC only; skips any behaviour
    /// with an actively running training session.
    /// </summary>
    public async Task<int> PruneOrphanBehavioursAsync(CancellationToken ct)
    {
        if (ModelDeleteUnavailable is not null || local.RepoRoot is not { } root)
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
    public async Task<Outcome> DeleteBehaviourAsync(string id, CancellationToken ct)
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
        if (await DeleteBehavioursAsync([record], result, deleteRows: true, ct) is { } refused)
            return refused;

        if (ModelDeleteUnavailable is null && versions.Count > 0)
        {
            var shas = versions.Select(v => v.PolicySha256).Where(s => !string.IsNullOrWhiteSpace(s))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (shas.Count > 0)
            {
                var matching = ReadPublishedBrains().Where(b => shas.Contains(b.PolicySha256)).ToList();
                if (matching.Count > 0)
                    await RemovePublishedBrainsAsync(matching, ScanDeployed(), result, ct);
            }
        }

        await history.RecordAsync(HistoryKinds.Delete, $"behaviour:{record.Id}", $"Deleted behaviour “{record.Title}”", ct,
            behaviour: record, details: DeleteDetails(result));
        return Outcome.Done(result);
    }

    /// <summary>Delete model: every behaviour of the model, its non-deployed published brains, then its files. Never the Unitree R1; deployed models require <paramref name="force"/>.</summary>
    public async Task<Outcome> DeleteModelAsync(string id, bool force = false, CancellationToken ct = default)
    {
        if (!BehaviourIds.IsValid(id))
            return Outcome.Refused(StatusCodes.Status400BadRequest, $"'{id}' is not a model id.");
        if (id != UniteCreatures.R1 && cloudModels.Current.Has(id))
            return await DeleteCloudModelAsync(id, ct);
        if (ModelDeleteUnavailable is { } why)
            return Outcome.Refused(StatusCodes.Status409Conflict, why);

        if (id == UniteCreatures.R1)
            return Outcome.Refused(StatusCodes.Status409Conflict, "The Unitree R1 is your physical robot twin: it cannot be deleted.");

        var deployed = ScanDeployed();
        var apps = deployed.AppsUsingModel(id);
        if (apps.Count > 0 && !force)
            return Outcome.Refused(StatusCodes.Status409Conflict, $"Model '{id}' is deployed in {string.Join(", ", apps)} and cannot be deleted.");
        if (!Directory.Exists(UnitePaths.CreatureDir(local.RepoRoot!, id)))
            return Outcome.Refused(StatusCodes.Status404NotFound, $"There is no model '{id}'.");

        if (await store.ListAsync(ct) is not { } records)
            return TableUnavailable();

        var result = new TrainingDeleteResultDto();
        var own = records.Where(r => UniteCreatures.OrDefault(r.Creature) == id).ToList();
        if (await DeleteBehavioursAsync(own, result, deleteRows: true, ct) is { } refused)
            return refused;

        var ownBrains = ReadPublishedBrains().Where(b => string.Equals(b.Creature, id, StringComparison.Ordinal)).ToList();
        if (ownBrains.Count > 0)
            await RemovePublishedBrainsAsync(ownBrains, deployed, result, ct);

        await RemoveModelFilesAsync(id, result, ct);
        if (apps.Count > 0)
            result.Notes.Add($"Sibling app{(apps.Count == 1 ? "" : "s")} keep their own deployed copies: {string.Join(", ", apps)}.");
        await history.RecordAsync(HistoryKinds.Delete, $"model:{id}", $"Deleted model {id}", ct, creature: id,
            target: TrainingTargets.Laptop, details: DeleteDetails(result));
        return Outcome.Done(result);
    }

    /// <summary>
    /// Delete a model made on the Azure site: its behaviours (runs, candidates, versions, run files) first, then its
    /// published brains (unpublished from the cloud index, as the PC's Delete model does), then its blobs through the
    /// UNITE tools service, which is the only writer of the cloud model store.
    /// </summary>
    private async Task<Outcome> DeleteCloudModelAsync(string id, CancellationToken ct)
    {
        if (CloudModelDeleteUnavailable is { } why)
            return Outcome.Refused(StatusCodes.Status409Conflict, why);
        if (await store.ListAsync(ct) is not { } records)
            return TableUnavailable();

        var result = new TrainingDeleteResultDto();
        var own = records.Where(r => UniteCreatures.OrDefault(r.Creature) == id).ToList();
        if (await DeleteBehavioursAsync(own, result, deleteRows: true, ct) is { } refused)
            return refused;

        var (removed, unpublishProblem) = await tools.RemoveBrainsAsync(id, ct);
        result.Brains.AddRange(removed);
        if (unpublishProblem is not null)
            result.Notes.Add($"Its brains were kept: {unpublishProblem}");
        else if (removed.Count > 0)
            await cloudBrains.RefreshAsync(ct);

        var (status, problem) = await tools.DeleteAsync(id, ct);
        if (problem is not null && status != StatusCodes.Status404NotFound)
            return Outcome.Refused(status, problem);
        await cloudModels.RefreshAsync(ct);
        result.Models.Add(id);
        logger.LogInformation("Deleted cloud model {Id} and {Count} behaviour(s)", id, own.Count);
        await history.RecordAsync(HistoryKinds.Delete, $"model:{id}", $"Deleted cloud model {id}", ct, creature: id,
            target: TrainingTargets.Cloud, details: DeleteDetails(result));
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

        if (ModelDeleteUnavailable is { } why)
        {
            result.Notes.Add($"Models and brains were kept: {why} Press Delete ALL there to delete them.");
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
    /// Refuses (409) when any of <paramref name="records"/> is training; otherwise deletes each run's files, then (when
    /// <paramref name="deleteRows"/>) each behaviour's rows. Null when it went through.
    /// </summary>
    private async Task<Outcome?> DeleteBehavioursAsync(List<UniteBehaviourRecord> records, TrainingDeleteResultDto result,
        bool deleteRows, CancellationToken ct)
    {
        var sessions = new Dictionary<string, List<UniteBehaviourSession>>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            if (await store.ListSessionsAsync(record.Id, ct) is not { } stored)
                return TableUnavailable();
            sessions[record.Id] = await GlobalBehaviourEndpoints.RefreshAsync(stored, store, cloud, laptop, clock, ct);
        }

        var training = records.Where(r => sessions[r.Id].Any(s => s.State == SessionStates.Running)).ToList();
        if (training.Count == 1 && UniteBehaviourCatalog.DeleteProblem(training[0], training: true) is { } one)
            return Outcome.Refused(StatusCodes.Status409Conflict, one);
        if (training.Count > 1)
            return Outcome.Refused(StatusCodes.Status409Conflict,
                $"{string.Join(", ", training.Select(r => r.Title))} are training now. Stop them on UNITE Home first, then delete. Nothing was deleted.");

        foreach (var record in records)
        {
            foreach (var session in sessions[record.Id])
            {
                var note = session.Target == TrainingTargets.Cloud
                    ? await cloud.DeleteRunFilesAsync(session.RunId, ct)
                    : laptop.DeleteRun(session.RunId);
                result.Runs++;
                if (note is not null)
                    result.Notes.Add(note);
            }

            if (!deleteRows)
                continue;
            await history.ArchiveBehaviourAsync(record, ct);
            if (await store.DeleteBehaviourAsync(record.Id, ct) == UniteBehaviourWrite.Unavailable)
                return TableUnavailable();
            result.Behaviours.Add(record.Title);
        }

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

    /// <summary>Reads the live published brain store index (<c>docs/unite/brains.json</c>, or sandbox index).</summary>
    private List<BrainStoreIndex.Entry> ReadPublishedBrains()
    {
        if (local.RepoRoot is not { } root)
            return [];
        var path = UniteSandbox.IsEnabled
            ? UniteSandbox.BrainsIndexPath
            : Path.Combine(UnitePaths.UniteDir(root), "brains.json");
        if (!File.Exists(path))
            return [];
        try
        {
            return BrainStoreIndex.Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            logger.LogWarning(ex, "Could not read published brain index {Path}", path);
            return [];
        }
    }

    /// <summary>
    /// Removes every entry in <paramref name="candidates"/> that is NOT deployed to any sibling UNITE app,
    /// calling <c>brains.py remove</c> and refreshing <c>App_Data/global/brains.json</c>.
    /// </summary>
    private async Task RemovePublishedBrainsAsync(List<BrainStoreIndex.Entry> candidates, DeployedUniteAssets deployed,
        TrainingDeleteResultDto result, CancellationToken ct)
    {
        if (candidates.Count == 0)
            return;
        if (deployed.AppsScanned == 0)
        {
            result.Notes.Add("Brains were kept because no sibling UNITE apps were found beside this repo.");
            return;
        }

        var kept = new List<(BrainStoreIndex.Entry Brain, IReadOnlyList<string> Apps)>();
        var toRemove = new List<BrainStoreIndex.Entry>();
        foreach (var brain in candidates)
        {
            var apps = deployed.AppsUsingBrain(brain.PolicySha256, brain.Name);
            if (apps.Count > 0)
                kept.Add((brain, apps));
            else
                toRemove.Add(brain);
        }

        if (toRemove.Count > 0)
        {
            var repo = local.RepoRoot!;
            var tools = UnitePaths.ToolsDir(repo);
            var args = new List<string> { "brains.py", "remove" };
            if (UniteSandbox.IsEnabled)
                args.Add("--local-only");
            args.AddRange(toRemove.Select(b => string.IsNullOrWhiteSpace(b.PolicySha256) ? b.Name : b.PolicySha256));

            var (ok, output) = await UniteToolRunner.RunAsync(tools, UniteToolRunner.UvArgs(), args, logger, ct);
            if (ok)
            {
                result.Brains.AddRange(toRemove.Select(b => b.Name));
                if (!UniteSandbox.IsEnabled)
                {
                    var (refreshed, refreshOut) = await UniteToolRunner.RunAsync(
                        Path.Combine(repo, "scripts", "global"),
                        UniteToolRunner.UvArgs(),
                        ["-X", "utf8", "build_global_data.py", "--only", "brains"],
                        logger, ct);
                    if (!refreshed)
                    {
                        var tail = refreshOut.Trim().Split('\n').LastOrDefault()?.Trim();
                        result.Notes.Add($"Brain list snapshot could not be refreshed ({tail}); run build_global_data.py --only brains.");
                    }
                }
            }
            else
            {
                var tail = output.Trim().Split('\n').LastOrDefault()?.Trim();
                result.Notes.Add($"Could not delete {toRemove.Count} non-deployed brain{(toRemove.Count == 1 ? "" : "s")} ({tail}).");
            }
        }

        if (kept.Count == 1)
            result.Notes.Add($"Kept deployed brain {kept[0].Brain.Name} ({FormatApps(kept[0].Apps)}).");
        else if (kept.Count > 1)
            result.Notes.Add($"Kept {kept.Count} brains deployed in other apps.");
    }

    /// <summary>
    /// Deletes one published brain (by SHA-256 or name) from <c>docs/unite/brains.json</c> and <c>stpobrains</c>.
    /// Refuses (409) when the brain is deployed to any sibling UNITE app.
    /// </summary>
    public async Task<Outcome> DeletePublishedBrainAsync(string key, CancellationToken ct = default)
    {
        var trimmed = (key ?? "").Trim();
        if (trimmed.Length == 0 || trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains("..", StringComparison.Ordinal))
            return Outcome.Refused(StatusCodes.Status400BadRequest, $"'{key}' is not a valid brain id.");

        if (cloudBrains.IsEnabled && cloudBrains.Current.ReadAt == DateTimeOffset.MinValue)
            await cloudBrains.RefreshAsync(ct);

        var localList = ReadPublishedBrains();
        var localMatch = localList.FirstOrDefault(b =>
            string.Equals(b.PolicySha256, trimmed, StringComparison.OrdinalIgnoreCase)
            || string.Equals(b.Name, trimmed, StringComparison.Ordinal));
        var cloudMatch = cloudBrains.Current.Brains.FirstOrDefault(b =>
            string.Equals(b.PolicySha256, trimmed, StringComparison.OrdinalIgnoreCase)
            || string.Equals(b.Name, trimmed, StringComparison.Ordinal));

        if (localMatch is null && cloudMatch is null)
            return Outcome.Refused(StatusCodes.Status404NotFound, $"There is no published brain '{trimmed}'.");

        var brainName = localMatch?.Name ?? cloudMatch!.Name;
        var sha = localMatch?.PolicySha256 ?? cloudMatch!.PolicySha256;
        var creature = UniteCreatures.OrDefault(localMatch?.Creature ?? cloudMatch!.Creature);

        var deployed = ScanDeployed();
        var apps = deployed.AppsUsingBrain(sha, brainName);
        if (apps.Count > 0)
            return Outcome.Refused(StatusCodes.Status409Conflict, $"Brain '{brainName}' is deployed in {string.Join(", ", apps)} and cannot be deleted.");

        var result = new TrainingDeleteResultDto();
        if (localMatch is not null)
        {
            if (ModelDeleteUnavailable is { } why)
                return Outcome.Refused(StatusCodes.Status409Conflict, why);

            var removed = await RunBrainsRemoveAsync([localMatch], result, ct);
            if (!removed)
                return Outcome.Refused(StatusCodes.Status502BadGateway, result.Notes.LastOrDefault() ?? $"Could not delete brain '{brainName}'.");
            if (cloudBrains.IsEnabled)
                await cloudBrains.RefreshAsync(ct);
        }
        else if (cloudMatch is not null)
        {
            if (CloudModelDeleteUnavailable is { } why)
                return Outcome.Refused(StatusCodes.Status409Conflict, why);

            var siblings = cloudBrains.Current.Brains.Where(b => string.Equals(UniteCreatures.OrDefault(b.Creature), creature, StringComparison.Ordinal)).ToList();
            var deployedSibling = siblings.FirstOrDefault(b => deployed.IsBrainDeployed(b.PolicySha256, b.Name));
            if (deployedSibling is not null)
                return Outcome.Refused(StatusCodes.Status409Conflict, $"Cannot unpublish '{brainName}' from the cloud index while sibling brain '{deployedSibling.Name}' is deployed.");

            var (removedNames, problem) = await tools.RemoveBrainsAsync(creature, ct);
            if (problem is not null)
                return Outcome.Refused(StatusCodes.Status502BadGateway, problem);
            result.Brains.AddRange(removedNames.Count > 0 ? removedNames : [brainName]);
            await cloudBrains.RefreshAsync(ct);
        }

        await history.RecordAsync(HistoryKinds.Delete, $"brain:{brainName}", $"Deleted brain {brainName}", ct,
            creature: creature, target: localMatch is not null ? TrainingTargets.Laptop : TrainingTargets.Cloud,
            details: DeleteDetails(result));
        return Outcome.Done(result);
    }

    /// <summary>
    /// Deletes every non-deployed published brain whose model no longer exists locally or in the cloud model store.
    /// Deployed brains are kept and reported in <see cref="TrainingDeleteResultDto.Notes"/>.
    /// </summary>
    public async Task<Outcome> DeleteOrphanBrainsAsync(CancellationToken ct = default)
    {
        if (ModelDeleteUnavailable is { } why && CloudModelDeleteUnavailable is not null)
            return Outcome.Refused(StatusCodes.Status409Conflict, why);

        var existingModels = new HashSet<string>(StringComparer.Ordinal);
        if (local.RepoRoot is { } root)
        {
            var creaturesDir = Path.Combine(UnitePaths.UniteDir(root), "creatures");
            if (Directory.Exists(creaturesDir))
            {
                foreach (var dir in Directory.GetDirectories(creaturesDir))
                {
                    if (Path.GetFileName(dir) is { Length: > 0 } id)
                        existingModels.Add(id);
                }
            }
        }

        if (cloudModels.IsEnabled)
        {
            var snap = cloudModels.Current.ReadAt == DateTimeOffset.MinValue
                ? await cloudModels.RefreshAsync(ct)
                : cloudModels.Current;
            if (snap.Problem is not null)
                return Outcome.Refused(StatusCodes.Status503ServiceUnavailable,
                    "The cloud model list could not be read right now, so nothing was deleted. Try again in a minute.");
            foreach (var c in snap.Unite)
                existingModels.Add(c.Id);
        }

        if (cloudBrains.IsEnabled && cloudBrains.Current.ReadAt == DateTimeOffset.MinValue)
            await cloudBrains.RefreshAsync(ct);

        var deployed = ScanDeployed();
        var localOrphans = ReadPublishedBrains()
            .Where(b => !existingModels.Contains(UniteCreatures.OrDefault(b.Creature)))
            .ToList();
        var localShas = localOrphans.Select(b => b.PolicySha256).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var cloudOnlyOrphans = cloudBrains.Current.Brains
            .Where(b => !localShas.Contains(b.PolicySha256) && !existingModels.Contains(UniteCreatures.OrDefault(b.Creature)))
            .ToList();

        var toRemoveLocal = new List<BrainStoreIndex.Entry>();
        var kept = new List<(string Name, IReadOnlyList<string> Apps)>();
        foreach (var b in localOrphans)
        {
            var apps = deployed.AppsUsingBrain(b.PolicySha256, b.Name);
            if (apps.Count > 0)
                kept.Add((b.Name, apps));
            else
                toRemoveLocal.Add(b);
        }

        var cloudCreaturesToRemove = new List<string>();
        foreach (var grp in cloudOnlyOrphans.GroupBy(b => UniteCreatures.OrDefault(b.Creature), StringComparer.Ordinal))
        {
            var anyDeployed = false;
            foreach (var b in grp)
            {
                var apps = deployed.AppsUsingBrain(b.PolicySha256, b.Name);
                if (apps.Count > 0)
                {
                    anyDeployed = true;
                    kept.Add((b.Name, apps));
                }
            }
            if (!anyDeployed && !string.IsNullOrWhiteSpace(grp.Key) && grp.Key != UniteCreatures.R1)
                cloudCreaturesToRemove.Add(grp.Key);
        }

        if (toRemoveLocal.Count == 0 && cloudCreaturesToRemove.Count == 0)
        {
            if (kept.Count > 0)
                return Outcome.Refused(StatusCodes.Status409Conflict,
                    kept.Count == 1
                        ? $"Brain '{kept[0].Name}' is deployed in {FormatApps(kept[0].Apps)} and cannot be deleted."
                        : $"All {kept.Count} brains without a local model are deployed to other apps and cannot be deleted.");
            return Outcome.Done(new TrainingDeleteResultDto { Notes = ["No brains without a local model to delete."] });
        }

        var result = new TrainingDeleteResultDto();
        if (toRemoveLocal.Count > 0)
        {
            if (ModelDeleteUnavailable is { } localWhy)
                result.Notes.Add(localWhy);
            else
                await RunBrainsRemoveAsync(toRemoveLocal, result, ct);
        }

        if (cloudCreaturesToRemove.Count > 0)
        {
            if (CloudModelDeleteUnavailable is { } cloudWhy)
            {
                result.Notes.Add(cloudWhy);
            }
            else
            {
                foreach (var creature in cloudCreaturesToRemove)
                {
                    var (removedNames, problem) = await tools.RemoveBrainsAsync(creature, ct);
                    result.Brains.AddRange(removedNames);
                    if (problem is not null)
                        result.Notes.Add($"Could not unpublish cloud brains for {creature}: {problem}");
                }
            }
        }

        if (cloudBrains.IsEnabled && result.Brains.Count > 0)
            await cloudBrains.RefreshAsync(ct);

        if (kept.Count == 1)
            result.Notes.Add($"Kept deployed brain {kept[0].Name} ({FormatApps(kept[0].Apps)}).");
        else if (kept.Count > 1)
            result.Notes.Add($"Kept {kept.Count} brains deployed in other apps.");

        if (result.Brains.Count > 0)
        {
            await history.RecordAsync(HistoryKinds.Delete, "brains:orphans",
                $"Deleted {result.Brains.Count} brain{(result.Brains.Count == 1 ? "" : "s")} without a local model", ct,
                details: DeleteDetails(result));
        }

        return Outcome.Done(result);
    }

    private async Task<bool> RunBrainsRemoveAsync(List<BrainStoreIndex.Entry> toRemove, TrainingDeleteResultDto result, CancellationToken ct)
    {
        var repo = local.RepoRoot!;
        var toolsDir = UnitePaths.ToolsDir(repo);
        var args = new List<string> { "brains.py", "remove" };
        if (UniteSandbox.IsEnabled)
            args.Add("--local-only");
        args.AddRange(toRemove.Select(b => string.IsNullOrWhiteSpace(b.PolicySha256) ? b.Name : b.PolicySha256));

        var (ok, output) = await UniteToolRunner.RunAsync(toolsDir, UniteToolRunner.UvArgs(), args, logger, ct);
        if (!ok)
        {
            var tail = output.Trim().Split('\n').LastOrDefault()?.Trim();
            result.Notes.Add($"Could not delete {toRemove.Count} non-deployed brain{(toRemove.Count == 1 ? "" : "s")} ({tail}).");
            return false;
        }

        result.Brains.AddRange(toRemove.Select(b => b.Name));
        if (!UniteSandbox.IsEnabled)
        {
            var (refreshed, refreshOut) = await UniteToolRunner.RunAsync(
                Path.Combine(repo, "scripts", "global"),
                UniteToolRunner.UvArgs(),
                ["-X", "utf8", "build_global_data.py", "--only", "brains"],
                logger, ct);
            if (!refreshed)
            {
                var tail = refreshOut.Trim().Split('\n').LastOrDefault()?.Trim();
                result.Notes.Add($"Brain list snapshot could not be refreshed ({tail}); run build_global_data.py --only brains.");
            }
        }
        return true;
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

    /// <summary>Runs <c>remove_model.py</c> (it keeps the crawl's JSON style) and records what it removed.</summary>
    private async Task RemoveModelFilesAsync(string id, TrainingDeleteResultDto result, CancellationToken ct)
    {
        var repo = local.RepoRoot!;
        var (ok, output) = await UniteToolRunner.RunAsync(repo, UniteToolRunner.UvArgs(), ["-X", "utf8", RemoverScript(repo), id], logger, ct);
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
            result.Models.Add(id);
        else
            result.Notes.Add($"Model {id} was not fully deleted: " + (problems.Count > 0 ? string.Join(" ", problems) : output.Trim()));
    }
}
