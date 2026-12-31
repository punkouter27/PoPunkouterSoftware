using System.Globalization;
using System.Text.Json;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Builds the live UNITE inventory for <c>0 · UNITE Home</c> (<c>GET /api/global/inventory</c>): every robot model,
/// generated creature/object, behaviour, training run (active, finished, stopped, failed, and orphan folders on disk),
/// published brain, and AI-generated skill with its current status and sibling-app deployment state.
/// </summary>
public sealed class UniteInventoryService(GlobalDataStore data, UniteBehaviourStore store, GcpTrainingService cloud,
    BehaviourLaptopTrainer laptop, LocalTrainingService local, TrainingWiper wiper, UniteCloudCreatures cloudModels,
    PlaygroundStore playground, UniteEventLog eventLog, GitHubDeployedAssetsCache ghDeployed, BehaviourAutoPublisher autoPublisher,
    TimeProvider clock, IWebHostEnvironment env, ILogger<UniteInventoryService> logger)
{
    private static readonly TimeSpan FreshTtl = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan MaxStaleTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(5);
    private readonly Lock _cacheLock = new();
    private UniteInventoryDto? _cached;
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastPrunedAt = DateTimeOffset.MinValue;
    private Task<UniteInventoryDto>? _inflight;

    private string? WorkspaceRoot => local.RepoRoot is { } root ? Directory.GetParent(root)?.FullName : null;

    public void Invalidate()
    {
        lock (_cacheLock)
            _cachedAt = DateTimeOffset.MinValue;
    }

    /// <summary>Kicks off a non-blocking background warm-up on server startup so the first /global/home load is instant.</summary>
    public void StartWarmUp() => _ = EnsureInflightBuild();

    private Task<UniteInventoryDto> EnsureInflightBuild()
    {
        lock (_cacheLock)
        {
            if (_inflight is { IsCompleted: false } running)
                return running;
            // Run with CancellationToken.None so an impatient client disconnect never aborts the shared cache fill!
            var task = Task.Run(async () =>
            {
                var fresh = await BuildCoreAsync(CancellationToken.None);
                lock (_cacheLock)
                {
                    _cached = fresh;
                    _cachedAt = clock.GetUtcNow();
                }
                return fresh;
            });
            _inflight = task;
            return task;
        }
    }

    public async Task<UniteInventoryDto> BuildAsync(CancellationToken ct)
    {
        UniteInventoryDto? snapshot;
        TimeSpan age;
        lock (_cacheLock)
        {
            snapshot = _cached;
            age = clock.GetUtcNow() - _cachedAt;
        }

        if (snapshot is not null && age < FreshTtl)
            return snapshot;

        var buildTask = EnsureInflightBuild();

        // Stale-while-revalidate: return existing snapshot immediately (<1ms) while background refresh updates _cached.
        if (snapshot is not null && age < MaxStaleTtl)
            return snapshot;

        return await buildTask.WaitAsync(ct);
    }

    private async Task<UniteInventoryDto> BuildCoreAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var isLocal = env.IsDevelopment() && local.RepoRoot is not null;
        var deployed = isLocal ? DeployedUniteAssets.Scan(WorkspaceRoot) : new DeployedUniteAssets();
        var items = new List<UniteInventoryItemDto>();
        var notes = new List<string>();

        var unite = data.LoadUnite();
        var crawlBrains = data.LoadBrains();
        var gallery = data.LoadUniteGallery();
        var galleryCornersBySha = gallery.Creatures
            .SelectMany(cr => cr.Brains)
            .Where(b => !string.IsNullOrWhiteSpace(b.PolicySha256) && b.Corners is { Count: > 0 })
            .GroupBy(b => b.PolicySha256, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Corners!.ToDictionary(kv => kv.Key, kv => kv.Value.Pass, StringComparer.Ordinal), StringComparer.OrdinalIgnoreCase);

        // Automatically clean up orphan behaviours whose model folder was removed (throttled so cold reads stay fast).
        if (isLocal && now - _lastPrunedAt >= PruneInterval)
        {
            _lastPrunedAt = now;
            var pruned = await wiper.PruneOrphanBehavioursAsync(ct);
            if (pruned > 0)
                notes.Add($"Auto-removed {pruned} orphan behaviour{(pruned == 1 ? "" : "s")} whose model no longer exists.");
        }

        // ── 1. Models & Generated Objects ───────────────────────────────────────────────
        var behavioursTask = store.ListAsync(ct);
        var skillsTask = store.ListSkillsAsync(ct);
        var exportEventsTask = eventLog.ListByKindAsync(HistoryKinds.Export, ct);
        var ghReposTask = ghDeployed.GetAsync(ct);
        await Task.WhenAll(behavioursTask, skillsTask, exportEventsTask, ghReposTask);

        var behaviours = behavioursTask.Result;
        var skills = skillsTask.Result ?? [];
        var skillsById = skills
            .Where(s => !string.IsNullOrWhiteSpace(s.SkillId))
            .GroupBy(s => s.SkillId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        deployed.AddExportEvents(exportEventsTask.Result);
        GitHubDeployedAssetsCache.ApplyTo(deployed, ghReposTask.Result);
        if (behaviours is null)
            notes.Add("The behaviour table could not be reached right now.");

        var creatureMap = unite.Creatures
            .Where(c => !string.IsNullOrWhiteSpace(c.Id))
            .ToDictionary(c => c.Id, StringComparer.Ordinal);

        var creatureIds = new SortedSet<string>(creatureMap.Keys, StringComparer.Ordinal);
        if (isLocal && local.RepoRoot is { } repoRoot)
        {
            var creaturesDir = Path.Combine(UnitePaths.UniteDir(repoRoot), "creatures");
            if (Directory.Exists(creaturesDir))
            {
                foreach (var dir in Directory.GetDirectories(creaturesDir))
                {
                    var id = Path.GetFileName(dir);
                    if (BehaviourIds.IsValid(id))
                        creatureIds.Add(id);
                }
            }
        }

        var meshOverlays = await store.ListMeshOverlaysAsync(ct);
        var modelCount = 0;
        var generatedCount = 0;
        foreach (var id in creatureIds.OrderBy(x => x == UniteCreatures.R1 ? 0 : 1).ThenBy(x => x, StringComparer.Ordinal))
        {
            creatureMap.TryGetValue(id, out var c);
            var isGenerated = IsGeneratedObject(id, c, local.RepoRoot);
            if (isGenerated)
                generatedCount++;
            else
                modelCount++;

            var apps = deployed.AppsUsingModel(id);
            var hasContract = c?.ContractVersion is not null || !string.IsNullOrWhiteSpace(c?.InterfaceSha)
                || (local.RepoRoot is { } r && File.Exists(Path.Combine(UnitePaths.CreatureDir(r, id), "contract.json")));
            var (status, tone) = apps.Count > 0 ? ("Deployed", "good")
                : hasContract ? ("Ready to train", "info")
                : ("No contract", "warn");

            var localDetailLevel = ReadSkinDetailLevel(local.RepoRoot, id);
            var cloudOverlay = meshOverlays.GetValueOrDefault(id);
            var cloudDetailLevel = cloudOverlay?.DetailLevel ?? 0;
            var meshDetailLevel = string.Equals(id, UniteCreatures.R1, StringComparison.Ordinal)
                ? localDetailLevel
                : Math.Max(localDetailLevel, cloudDetailLevel);
            var modelVersion = ReadModelVersion(local.RepoRoot, id, meshDetailLevel);
            var deployedModelVersions = deployed.DeployedModelVersions(id);
            var outdatedModelRepos = deployedModelVersions
                .Where(kv => kv.Value < modelVersion)
                .Select(kv => kv.Key)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();
            var cloudMeshAhead = isLocal
                && !string.Equals(id, UniteCreatures.R1, StringComparison.Ordinal)
                && cloudDetailLevel > localDetailLevel
                && local.RepoRoot is { } syncRoot
                && File.Exists(Path.Combine(UnitePaths.CreatureDir(syncRoot, id), "contract.json"));
            var details = BuildModelDetails(c, hasContract, hasCloudSkin: cloudDetailLevel > 0);
            if (meshDetailLevel > 0)
                details = string.IsNullOrWhiteSpace(details) ? $"skin Lv {meshDetailLevel}" : $"{details} · skin Lv {meshDetailLevel}";
            DateTimeOffset? updatedAt = cloudOverlay?.UpdatedAt;
            if (local.RepoRoot is { } root)
            {
                var cdir = UnitePaths.CreatureDir(root, id);
                if (Directory.Exists(cdir))
                {
                    var localTime = new DateTimeOffset(Directory.GetLastWriteTimeUtc(cdir), TimeSpan.Zero);
                    updatedAt = updatedAt is { } ctTime && ctTime > localTime ? ctTime : localTime;
                }
            }

            items.Add(new UniteInventoryItemDto
            {
                Category = isGenerated ? UniteInventoryCategories.GeneratedObject : UniteInventoryCategories.Model,
                CategoryLabel = UniteInventoryCategories.Label(isGenerated ? UniteInventoryCategories.GeneratedObject : UniteInventoryCategories.Model),
                Id = id,
                Name = DisplayModelName(id),
                ModelId = id,
                Status = status,
                Tone = tone,
                Version = modelVersion,
                DeployedTo = [.. apps],
                DeployedVersions = deployedModelVersions,
                OutdatedIn = outdatedModelRepos,
                MeshDetailLevel = meshDetailLevel,
                CloudMeshAhead = cloudMeshAhead,
                Where = apps.Count > 0 ? (isLocal ? $"PC · {FormatApps(apps)}" : FormatApps(apps)) : c?.Cloud == true ? "Azure blob store" : isLocal ? "PC repo (not deployed)" : "Repo catalog",
                Details = details,
                UpdatedAt = updatedAt ?? unite.Generated,
                Href = $"/global/factory?model={Uri.EscapeDataString(id)}",
                ActionLabel = "Factory",
            });
        }

        // The brains in the shared brain store, read before the behaviours: a behaviour row and a run row say which
        // of them is theirs, so Ship works from the row the owner is already on (2026-12-10).
        var publishedBrains = ReadPublishedBrains(crawlBrains);
        var publishedByName = publishedBrains
            .Where(p => !string.IsNullOrWhiteSpace(p.Name))
            .GroupBy(p => p.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var publishedBySha = publishedBrains
            .Where(p => !string.IsNullOrWhiteSpace(p.PolicySha256))
            .GroupBy(p => p.PolicySha256, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var inPlayground = await playground.BrainNamesAsync(ct);

        // ── 2. Behaviours & Training Runs ───────────────────────────────────────────────
        var trackedLaptopRuns = new HashSet<string>(StringComparer.Ordinal);
        var trackedCloudRuns = new HashSet<string>(StringComparer.Ordinal);
        var runningCount = 0;
        var trainingRunCount = 0;

        var orderedBehaviours = (behaviours ?? [])
            .OrderBy(x => x.Retired ? 1 : 0)
            .ThenBy(x => x.Creature, StringComparer.Ordinal)
            .ThenBy(x => x.Title, StringComparer.Ordinal)
            .ToList();

        using var behaviourGate = new SemaphoreSlim(24, 24);
        var loadedBehaviours = await Task.WhenAll(orderedBehaviours.Select(async b =>
        {
            await behaviourGate.WaitAsync(ct);
            try
            {
                var storedTask = store.ListSessionsAsync(b.Id, ct);
                var storedCandidatesTask = store.ListCandidatesAsync(b.Id, ct);
                var versionsTask = store.ListVersionsAsync(b.Id, ct);
                await Task.WhenAll(storedTask, storedCandidatesTask, versionsTask);

                var sessions = await GlobalBehaviourEndpoints.RefreshAsync(storedTask.Result ?? [], store, cloud, laptop, clock, ct);
                var candidates = await GlobalBehaviourEndpoints.IngestAsync(b, sessions, storedCandidatesTask.Result ?? [], store, cloud, laptop, clock, env, ct, cloudModels, autoPublisher);
                var versions = versionsTask.Result ?? [];

                var runningCloudLogs = new Dictionary<string, string?>(StringComparer.Ordinal);
                var activeCloudSessions = sessions.Where(x => x.Target == TrainingTargets.Cloud && x.State == SessionStates.Running).ToList();
                if (activeCloudSessions.Count > 0)
                {
                    var fetched = await Task.WhenAll(activeCloudSessions.Select(x => cloud.ReadRunFileAsync(x.RunId, "train_log.csv", ct)));
                    for (var i = 0; i < activeCloudSessions.Count; i++)
                        runningCloudLogs[activeCloudSessions[i].RunId] = fetched[i];
                }

                return (Behaviour: b, Sessions: sessions, Candidates: candidates, Versions: versions, RunningCloudLogs: runningCloudLogs);
            }
            finally
            {
                behaviourGate.Release();
            }
        }));

        var behaviourByCreatureSkill = (behaviours ?? [])
            .Where(x => !x.Retired && !string.IsNullOrWhiteSpace(x.Creature) && !string.IsNullOrWhiteSpace(x.Skill))
            .GroupBy(x => $"{UniteCreatures.OrDefault(x.Creature)}__{x.Skill}", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var behaviourByRunId = new Dictionary<string, UniteBehaviourRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in loadedBehaviours)
        {
            foreach (var s in entry.Sessions)
            {
                if (!string.IsNullOrWhiteSpace(s.RunId))
                    behaviourByRunId[s.RunId] = entry.Behaviour;
            }
        }

        foreach (var entry in loadedBehaviours)
        {
            var b = entry.Behaviour;
            var sessions = entry.Sessions;
            var candidates = entry.Candidates;
            var versions = entry.Versions;
            var runningCloudLogs = entry.RunningCloudLogs;
            var creature = UniteCreatures.OrDefault(b.Creature);
            skillsById.TryGetValue(b.Skill, out var genSkill);
            var baseBehaviours = ResolveBaseBehaviours(b, sessions, genSkill, skillsById, behaviourByCreatureSkill, behaviourByRunId);
            var fromScratch = BehaviourInheritance.IsScratchOnlySkill(b.Skill)
                || BehaviourInheritance.IsExplicitScratch(b.ParentSkill);
            var candidateByRun = candidates
                .Where(c => !string.IsNullOrWhiteSpace(c.RunId))
                .GroupBy(c => c.RunId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(c => c.ProducedAt).First(), StringComparer.Ordinal);
            var isImproving = b.Status == BehaviourStatuses.InProgress && (b.BasedOnVersion is not null || b.LatestVersion is > 0);
            var newestCandidate = (isImproving
                    ? candidates.Where(c => !BehaviourAutoPublisher.IsStaleForAutoPublish(b, c, versions))
                    : candidates)
                .OrderByDescending(c => c.ProducedAt)
                .FirstOrDefault();

            var runningSession = sessions.OrderByDescending(s => s.StartedAt).FirstOrDefault(s => s.State == SessionStates.Running);
            var hasRunning = runningSession is not null;
            var latestSession = sessions.OrderByDescending(s => s.StartedAt).FirstOrDefault();
            var displaySession = runningSession ?? latestSession;
            var (bStatus, bTone) = UniteRunStatus.ResolveBehaviour(
                b.Retired,
                hasRunning,
                b.Status,
                latestSession?.State,
                latestSession?.Note,
                newestCandidate is not null);

            // The latest Complete version's brain: named by Mark Complete, so it exists even before the crawl lists it.
            var latestBrain = b.LatestVersion is int latest and > 0 ? BehaviourVersioning.BrainName(b.Id, latest) : "";
            publishedByName.TryGetValue(latestBrain, out var latestRow);

            var versionPart = b.LatestVersion > 0 ? $"v{b.LatestVersion}" : "no version yet";
            var behVersion = b.LatestVersion is int lv and > 0 ? lv : (latestRow is not null ? BrainRegistry.ParseVersion(latestRow.Name) : 0);
            var behDeployedVersions = deployed.DeployedBehaviorVersions(creature, b.Skill, latestRow?.Name, latestRow?.PolicySha256);
            var behOutdatedIn = behVersion > 0
                ? behDeployedVersions.Where(kv => kv.Value < behVersion).Select(kv => kv.Key).OrderBy(x => x, StringComparer.Ordinal).ToList()
                : [];
            var finishedSession = sessions
                .Where(s => s.State != SessionStates.Running)
                .OrderByDescending(s => s.EndedAt ?? s.StartedAt)
                .FirstOrDefault();
            var trainingDurationSec = await ResolveTrainingDurationSecondsAsync(finishedSession, laptop, cloud, ct);
            items.Add(new UniteInventoryItemDto
            {
                Category = UniteInventoryCategories.Behaviour,
                CategoryLabel = UniteInventoryCategories.Label(UniteInventoryCategories.Behaviour),
                Id = b.Id,
                Name = b.Title,
                ModelId = creature,
                BehaviourId = b.Id,
                Version = behVersion,
                PolicySha256 = newestCandidate?.PolicySha256 ?? "",
                PublishedBrain = latestBrain,
                PublishedSha256 = latestRow?.PolicySha256 ?? "",
                InPlayground = latestBrain.Length > 0 && inPlayground.Contains(latestBrain),
                DeployedTo = latestRow is null ? [] : [.. deployed.AppsUsingBrain(latestRow.PolicySha256, latestRow.Name)],
                DeployedShas = latestRow is null ? [] : deployed.DeployedBrainShas(latestRow.PolicySha256, latestRow.Name),
                DeployedVersions = behDeployedVersions,
                OutdatedIn = behOutdatedIn,
                Skill = b.Skill,
                ParentSkill = b.ParentSkill,
                FromScratch = fromScratch,
                Status = bStatus,
                Tone = bTone,
                Corners = newestCandidate?.Corners is { Count: > 0 } bc ? new Dictionary<string, bool>(bc, StringComparer.Ordinal) : [],
                BonusCorners = newestCandidate?.BonusCorners is { Count: > 0 } bbc ? new Dictionary<string, bool>(bbc, StringComparer.Ordinal) : [],
                HardenExtraTime = b.HardenExtraTime,
                BaseBehaviours = baseBehaviours,
                TrainingTarget = displaySession?.Target ?? "",
                TrainingDurationSeconds = trainingDurationSec,
                Where = displaySession is null ? "" : TrainingTargets.Describe(displaySession.Target, displaySession.RunId, displaySession.Note),
                Details = $"{b.Skill} · {versionPart}",
                UpdatedAt = b.UpdatedAt,
                Href = $"/global/factory?model={Uri.EscapeDataString(creature)}&behaviour={Uri.EscapeDataString(b.Id)}",
                ActionLabel = hasRunning ? "Status" : "Factory",
            });

            foreach (var s in sessions.OrderByDescending(x => x.StartedAt))
            {
                trainingRunCount++;
                if (s.Target == TrainingTargets.Cloud)
                    trackedCloudRuns.Add(s.RunId);
                else
                    trackedLaptopRuns.Add(s.RunId);

                if (s.State == SessionStates.Running)
                    runningCount++;

                var logCsv = s.Target == TrainingTargets.Laptop
                    ? await laptop.ReadRunFileAsync(s.RunId, "train_log.csv", ct)
                    : runningCloudLogs.GetValueOrDefault(s.RunId);
                var launchTxt = s.Target == TrainingTargets.Laptop
                    ? await laptop.ReadRunFileAsync(s.RunId, "launch.txt", ct)
                    : null;
                var progress = BehaviourProgress.Build(b, s, logCsv, launchTxt);

                var runDetails = BuildRunDetails(s, progress);
                candidateByRun.TryGetValue(s.RunId, out var runCandidate);
                var runCorners = runCandidate?.Corners is { Count: > 0 } rc
                    ? new Dictionary<string, bool>(rc, StringComparer.Ordinal)
                    : [];
                var (runStatus, runTone) = UniteRunStatus.Resolve(s.State, progress.Percent, runCorners);
                var runPublished = runCandidate is not null && publishedBySha.TryGetValue(runCandidate.PolicySha256, out var hit) ? hit : null;
                items.Add(new UniteInventoryItemDto
                {
                    Category = UniteInventoryCategories.Training,
                    CategoryLabel = UniteInventoryCategories.Label(UniteInventoryCategories.Training),
                    Id = s.RunId,
                    Name = $"{b.Title} ({s.RunId})",
                    ModelId = creature,
                    BehaviourId = b.Id,
                    PolicySha256 = runCandidate?.PolicySha256 ?? "",
                    PublishedBrain = runPublished?.Name ?? "",
                    PublishedSha256 = runPublished?.PolicySha256 ?? "",
                    InPlayground = runPublished is not null && inPlayground.Contains(runPublished.Name),
                    Skill = b.Skill,
                    ParentSkill = b.ParentSkill,
                    FromScratch = fromScratch,
                    Status = runStatus,
                    Tone = runTone,
                    Corners = runCorners,
                    BonusCorners = runCandidate?.BonusCorners is { Count: > 0 } rbc ? new Dictionary<string, bool>(rbc, StringComparer.Ordinal) : [],
                    HardenExtraTime = b.HardenExtraTime,
                    BaseBehaviours = ResolveBaseBehaviours(b, [s], genSkill, skillsById, behaviourByCreatureSkill, behaviourByRunId),
                    TrainingTarget = s.Target,
                    ProgressPercent = progress.Percent,
                    EnvSteps = progress.EnvSteps,
                    EpisodeSeconds = progress.EpisodeSeconds,
                    FallsPerMinute = progress.FallsPerMinute,
                    EtaMinutes = progress.EtaMinutes,
                    Where = TrainingTargets.Describe(s.Target, s.RunId, s.Note),
                    Details = runDetails,
                    UpdatedAt = s.EndedAt ?? s.StartedAt,
                    Href = $"/global/factory?model={Uri.EscapeDataString(creature)}&behaviour={Uri.EscapeDataString(b.Id)}",
                    ActionLabel = s.State == SessionStates.Finished ? "View in 3D" : "Status",
                });
            }
        }

        // ── 3. Orphan Training Folders on PC Disk ───────────────────────────────────────
        var orphanCount = 0;
        if (isLocal && local.RepoRoot is { } localRoot)
        {
            var laptopRoot = laptop.RunsRoot;
            if (Directory.Exists(laptopRoot))
            {
                foreach (var dir in Directory.GetDirectories(laptopRoot).OrderByDescending(Directory.GetLastWriteTimeUtc))
                {
                    var runId = Path.GetFileName(dir);
                    if (trackedLaptopRuns.Contains(runId))
                        continue;
                    orphanCount++;
                    trainingRunCount++;
                    var hasOnnx = File.Exists(Path.Combine(dir, "policy.onnx"));
                    items.Add(new UniteInventoryItemDto
                    {
                        Category = UniteInventoryCategories.Training,
                        CategoryLabel = UniteInventoryCategories.Label(UniteInventoryCategories.Training),
                        Id = runId,
                        Name = runId,
                        ModelId = GuessCreatureFromRunId(runId, creatureIds),
                        Status = "Orphan folder",
                        Tone = "warn",
                        Where = "PC disk only",
                        Details = hasOnnx ? "Unlinked laptop run folder with policy.onnx" : "Unlinked laptop run folder (no policy.onnx)",
                        UpdatedAt = new DateTimeOffset(Directory.GetLastWriteTimeUtc(dir), TimeSpan.Zero),
                        Href = "/global/factory",
                        ActionLabel = "Training",
                    });
                }
            }

            var pulledRoot = Path.Combine(localRoot, GcpTrainingService.PulledRunsDir);
            if (Directory.Exists(pulledRoot))
            {
                foreach (var dir in Directory.GetDirectories(pulledRoot).OrderByDescending(Directory.GetLastWriteTimeUtc))
                {
                    var runId = Path.GetFileName(dir);
                    if (trackedCloudRuns.Contains(runId))
                        continue;
                    orphanCount++;
                    trainingRunCount++;
                    items.Add(new UniteInventoryItemDto
                    {
                        Category = UniteInventoryCategories.Training,
                        CategoryLabel = UniteInventoryCategories.Label(UniteInventoryCategories.Training),
                        Id = runId,
                        Name = runId,
                        ModelId = GuessCreatureFromRunId(runId, creatureIds),
                        Status = "Orphan folder",
                        Tone = "warn",
                        Where = "Pulled cloud copy",
                        Details = "Unlinked pulled Google Cloud run folder on PC",
                        UpdatedAt = new DateTimeOffset(Directory.GetLastWriteTimeUtc(dir), TimeSpan.Zero),
                        Href = "/global/factory",
                        ActionLabel = "Training",
                    });
                }
            }
        }

        // ── 4. Published Brains ─────────────────────────────────────────────────────────
        var deployedBrainCount = 0;
        foreach (var brain in publishedBrains)
        {
            var apps = deployed.AppsUsingBrain(brain.PolicySha256, brain.Name);
            if (apps.Count > 0)
                deployedBrainCount++;

            var isLegacy = string.Equals(brain.Status, "legacy", StringComparison.OrdinalIgnoreCase);
            var (status, tone) = apps.Count > 0 ? ("Deployed", "good")
                : isLegacy ? ("Legacy (not deployed)", "muted")
                : isLocal && deployed.AppsScanned > 0 ? ("Not deployed", "warn")
                : ("Complete", "info");

            var detailParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(brain.Skill))
                detailParts.Add(brain.Skill);
            if (!string.IsNullOrWhiteSpace(brain.Status))
                detailParts.Add(brain.Status);
            if (brain.Portable)
                detailParts.Add("portable");
            if (brain.PolicySha256.Length >= 8)
                detailParts.Add(brain.PolicySha256[..8]);

            DateTimeOffset? pubDate = DateTimeOffset.TryParse(brain.Published, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed : null;

            galleryCornersBySha.TryGetValue(brain.PolicySha256, out var brainCorners);
            var brainCreature = UniteCreatures.OrDefault(brain.Creature);
            var brainVersion = BrainRegistry.ParseVersion(brain.Name);
            var brainDeployedVersions = deployed.DeployedBehaviorVersions(brainCreature, brain.Skill, brain.Name, brain.PolicySha256);
            var brainOutdatedIn = brainDeployedVersions
                .Where(kv => kv.Value < brainVersion)
                .Select(kv => kv.Key)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();
            var brainBases = ResolveBrainBaseBehaviours(brain, brainCreature, skillsById, behaviourByCreatureSkill, publishedBySha);
            items.Add(new UniteInventoryItemDto
            {
                Category = UniteInventoryCategories.Brain,
                CategoryLabel = UniteInventoryCategories.Label(UniteInventoryCategories.Brain),
                Id = string.IsNullOrWhiteSpace(brain.PolicySha256) ? brain.Name : brain.PolicySha256,
                Name = brain.Name,
                ModelId = brainCreature,
                Version = brainVersion,
                PolicySha256 = brain.PolicySha256,
                ParentSha256 = brain.ParentSha256,
                Skill = brain.Skill,
                FromScratch = BehaviourInheritance.IsScratchOnlySkill(brain.Skill),
                BaseBehaviours = brainBases,
                InStore = true,
                PublishedBrain = brain.Name,
                PublishedSha256 = brain.PolicySha256,
                InPlayground = inPlayground.Contains(brain.Name),
                Status = status,
                Tone = tone,
                Corners = brainCorners is { Count: > 0 } ? new Dictionary<string, bool>(brainCorners, StringComparer.Ordinal) : [],
                DeployedTo = [.. apps],
                DeployedShas = deployed.DeployedBrainShas(brain.PolicySha256, brain.Name),
                DeployedVersions = brainDeployedVersions,
                OutdatedIn = brainOutdatedIn,
                Where = apps.Count > 0 ? FormatApps(apps) : "stpobrains (not deployed)",
                Details = string.Join(" · ", detailParts),
                UpdatedAt = pubDate,
                Href = brain.PolicySha256.Length >= 8
                    ? $"/global/results?run={Uri.EscapeDataString(brain.PolicySha256)}"
                    : "/global/brains",
                ActionLabel = "View in 3D",
            });
        }

        // Populate IsBaseSkill and direct ChildBehaviours across both Behaviour rows and non-legacy published Brain rows per model
        // (so CLI/factory-published brains like Unitree R1's Stand/Walk also clearly display their inheritance hierarchy).
        var lineageItemsByModel = items
            .Where(i => !string.IsNullOrWhiteSpace(i.ModelId)
                && (i.Category == UniteInventoryCategories.Behaviour
                    || (i.Category == UniteInventoryCategories.Brain
                        && !i.Status.StartsWith("Legacy", StringComparison.OrdinalIgnoreCase))))
            .GroupBy(i => i.ModelId, StringComparer.OrdinalIgnoreCase);
        foreach (var group in lineageItemsByModel)
        {
            var list = group.ToList();
            foreach (var child in list)
            {
                if (child.BaseBehaviours.Count == 0)
                    continue;
                var directParentLabel = child.BaseBehaviours[^1];
                var parentSlug = directParentLabel.Trim().ToLowerInvariant().Replace(' ', '_');
                var childDisplay = !string.IsNullOrWhiteSpace(child.Skill) && child.Category == UniteInventoryCategories.Brain
                    ? BehaviourInheritance.FormatSkillLabel(child.Skill)
                    : child.Name;
                foreach (var parent in list.Where(p =>
                    !string.Equals(p.Id, child.Id, StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(p.Name, directParentLabel, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(p.Skill, parentSlug, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(p.Skill?.Replace('_', ' '), directParentLabel, StringComparison.OrdinalIgnoreCase))))
                {
                    parent.IsBaseSkill = true;
                    if (!parent.ChildBehaviours.Contains(childDisplay, StringComparer.OrdinalIgnoreCase))
                        parent.ChildBehaviours.Add(childDisplay);
                }
            }
            foreach (var row in list)
            {
                if (row.ChildBehaviours.Count > 1)
                    row.ChildBehaviours.Sort(StringComparer.OrdinalIgnoreCase);
                else if (row.ChildBehaviours.Count == 0
                    && string.Equals(row.Skill, BehaviourSkills.Stand, StringComparison.OrdinalIgnoreCase))
                    row.IsBaseSkill = true;
            }
        }

        // ── 5. AI-Generated Custom Skills ───────────────────────────────────────────────
        foreach (var sk in skills.OrderBy(s => s.SkillId, StringComparer.Ordinal))
        {
            var bodySummary = sk.BodyTypes.Count > 0 ? string.Join(", ", sk.BodyTypes) : "any body";
            items.Add(new UniteInventoryItemDto
            {
                Category = UniteInventoryCategories.Skill,
                CategoryLabel = UniteInventoryCategories.Label(UniteInventoryCategories.Skill),
                Id = sk.SkillId,
                Name = string.IsNullOrWhiteSpace(sk.Label) ? sk.SkillId : sk.Label,
                ModelId = "",
                Status = sk.SmokeVerified ? "Verified" : "Generated",
                Tone = sk.SmokeVerified ? "good" : "info",
                Where = "Azure Table",
                Details = $"Base {sk.Base} · {bodySummary}",
                UpdatedAt = sk.UpdatedAt,
                Href = "/global/discover",
                ActionLabel = "Models",
            });
        }

        return new UniteInventoryDto
        {
            Generated = now,
            IsLocalPc = isLocal,
            AppsScanned = deployed.AppsScanned,
            ModelCount = modelCount,
            GeneratedObjectCount = generatedCount,
            BehaviourCount = behaviours?.Count ?? 0,
            RunningTrainingCount = runningCount,
            TrainingRunCount = trainingRunCount,
            OrphanRunCount = orphanCount,
            PublishedBrainCount = publishedBrains.Count,
            DeployedBrainCount = deployedBrainCount,
            SkillCount = skills.Count,
            Items = items,
            Note = notes.Count > 0 ? string.Join(" ", notes) : null,
        };
    }

    private static List<string> ResolveBaseBehaviours(
        UniteBehaviourRecord b,
        IReadOnlyList<UniteBehaviourSession> sessions,
        UniteGeneratedSkillRecord? genSkill,
        IReadOnlyDictionary<string, UniteGeneratedSkillRecord> skillsById,
        IReadOnlyDictionary<string, UniteBehaviourRecord> byCreatureSkill,
        IReadOnlyDictionary<string, UniteBehaviourRecord> byRunId)
    {
        var creature = UniteCreatures.OrDefault(b.Creature);

        string LabelForSkill(string skillId)
        {
            if (byCreatureSkill.TryGetValue($"{creature}__{skillId}", out var beh)
                && !string.Equals(beh.Id, b.Id, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(beh.Title))
            {
                return beh.Title.Trim();
            }
            return BehaviourInheritance.FormatSkillLabel(skillId);
        }

        (string? ExplicitParent, string? GeneratedBase) LookupParent(string skillId)
        {
            byCreatureSkill.TryGetValue($"{creature}__{skillId}", out var beh);
            skillsById.TryGetValue(skillId, out var sk);
            return (beh?.ParentSkill, sk?.Base);
        }

        // 1. Canonical ordered inheritance chain from root ancestor -> direct parent (e.g. ["stand", "walk"] for "run").
        var chainSkills = BehaviourTrainingPlan.ResolveInheritanceChain(
            b.Skill,
            b.ParentSkill,
            genSkill?.Base,
            LookupParent);

        // 2. If a session actually warm-started from a different behaviour on the same model (and not explicit scratch),
        // prepend its own ancestry so the lineage reflects reality.
        if (!BehaviourInheritance.IsExplicitScratch(b.ParentSkill))
        {
            var latestSessionParent = sessions
                .OrderByDescending(s => s.StartedAt)
                .Select(s => s.StartedFrom)
                .Where(sf => !string.IsNullOrWhiteSpace(sf))
                .Select(sf => byRunId.TryGetValue(sf!, out var other) ? other : null)
                .FirstOrDefault(other => other is not null && !string.Equals(other.Id, b.Id, StringComparison.OrdinalIgnoreCase));

            if (latestSessionParent is not null
                && !string.IsNullOrWhiteSpace(latestSessionParent.Skill)
                && !chainSkills.Contains(latestSessionParent.Skill, StringComparer.OrdinalIgnoreCase))
            {
                var sessionChain = BehaviourTrainingPlan.ResolveInheritanceChain(
                    latestSessionParent.Skill,
                    latestSessionParent.ParentSkill,
                    skillsById.GetValueOrDefault(latestSessionParent.Skill)?.Base,
                    LookupParent);
                sessionChain.Add(latestSessionParent.Skill);
                if (chainSkills.Count == 0)
                    chainSkills = sessionChain;
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>(chainSkills.Count);
        foreach (var sk in chainSkills)
        {
            if (string.Equals(sk, b.Skill, StringComparison.OrdinalIgnoreCase))
                continue;
            var label = LabelForSkill(sk);
            if (!string.IsNullOrWhiteSpace(label) && seen.Add(label))
                list.Add(label);
        }
        return list;
    }

    private static List<string> ResolveBrainBaseBehaviours(
        PublishedBrainRow brain,
        string creature,
        IReadOnlyDictionary<string, UniteGeneratedSkillRecord> skillsById,
        IReadOnlyDictionary<string, UniteBehaviourRecord> byCreatureSkill,
        IReadOnlyDictionary<string, PublishedBrainRow> publishedBySha)
    {
        if (string.IsNullOrWhiteSpace(brain.Skill))
            return [];

        string LabelForSkill(string skillId)
        {
            if (byCreatureSkill.TryGetValue($"{creature}__{skillId}", out var beh)
                && !string.IsNullOrWhiteSpace(beh.Title))
            {
                return beh.Title.Trim();
            }
            return BehaviourInheritance.FormatSkillLabel(skillId);
        }

        (string? ExplicitParent, string? GeneratedBase) LookupParent(string skillId)
        {
            byCreatureSkill.TryGetValue($"{creature}__{skillId}", out var beh);
            skillsById.TryGetValue(skillId, out var sk);
            return (beh?.ParentSkill, sk?.Base);
        }

        skillsById.TryGetValue(brain.Skill, out var genSkill);
        byCreatureSkill.TryGetValue($"{creature}__{brain.Skill}", out var matchingBeh);
        var chainSkills = BehaviourTrainingPlan.ResolveInheritanceChain(
            brain.Skill,
            matchingBeh?.ParentSkill,
            genSkill?.Base,
            LookupParent);

        // If ParentSha256 points to a published parent brain of a different skill and canonical chain is empty, include its lineage.
        if (chainSkills.Count == 0
            && !string.IsNullOrWhiteSpace(brain.ParentSha256)
            && publishedBySha.TryGetValue(brain.ParentSha256, out var parentBrain)
            && !string.IsNullOrWhiteSpace(parentBrain.Skill)
            && !string.Equals(parentBrain.Skill, brain.Skill, StringComparison.OrdinalIgnoreCase))
        {
            var parentChain = BehaviourTrainingPlan.ResolveInheritanceChain(
                parentBrain.Skill,
                null,
                skillsById.GetValueOrDefault(parentBrain.Skill)?.Base,
                LookupParent);
            parentChain.Add(parentBrain.Skill);
            chainSkills = parentChain;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>(chainSkills.Count);
        foreach (var sk in chainSkills)
        {
            if (string.Equals(sk, brain.Skill, StringComparison.OrdinalIgnoreCase))
                continue;
            var label = LabelForSkill(sk);
            if (!string.IsNullOrWhiteSpace(label) && seen.Add(label))
                list.Add(label);
        }
        return list;
    }

    private sealed record PublishedBrainRow(string Name, string Creature, string Skill, string Status, string PolicySha256, bool Portable, string? Published, string? ParentSha256, bool LocalOnly = false);

    private List<PublishedBrainRow> ReadPublishedBrains(GlobalBrainsDto fallback)
    {
        if (local.RepoRoot is { } root)
        {
            var path = UniteSandbox.IsEnabled
                ? UniteSandbox.BrainsIndexPath
                : Path.Combine(UnitePaths.UniteDir(root), "brains.json");
            if (File.Exists(path))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(path));
                    if (doc.RootElement.TryGetProperty("brains", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        var rows = new List<PublishedBrainRow>();
                        foreach (var el in arr.EnumerateArray())
                        {
                            var name = Str(el, "name");
                            if (name.Length == 0)
                                continue;
                            rows.Add(new PublishedBrainRow(
                                name,
                                Str(el, "creature"),
                                Str(el, "skill"),
                                Str(el, "status"),
                                Str(el, "policy_sha256"),
                                el.TryGetProperty("portable", out var p) && p.ValueKind == JsonValueKind.True,
                                Str(el, "published") is { Length: > 0 } pub ? pub : null,
                                Str(el, "parent_sha256") is { Length: > 0 } par ? par : null,
                                el.TryGetProperty("local_only", out var lo) && lo.ValueKind == JsonValueKind.True));
                        }
                        // brains.json is the snapshot of the cloud index (the one list, UniteCloudBrains): once that is
                        // canonical it decides which brains exist; its brains the snapshot lacks are added either way.
                        if (data.CloudBrains is { } cb)
                        {
                            var snapshot = cb.Current;
                            rows = [.. UniteCloudBrains.Existing(snapshot, rows, r => r.PolicySha256, r => r.LocalOnly)];
                            var seen = rows.Select(r => r.PolicySha256).ToHashSet(StringComparer.OrdinalIgnoreCase);
                            foreach (var b in snapshot.Brains)
                            {
                                if (!string.IsNullOrWhiteSpace(b.PolicySha256) && seen.Add(b.PolicySha256))
                                {
                                    rows.Add(new PublishedBrainRow(
                                        b.Name, b.Creature ?? "", b.Skill ?? "", b.Status ?? "",
                                        b.PolicySha256, b.Portable, b.Published, null));
                                }
                            }
                        }
                        return rows;
                    }
                }
                catch (Exception ex) when (ex is IOException or JsonException)
                {
                    logger.LogWarning(ex, "Could not read {Path}; falling back to crawl snapshot", path);
                }
            }
        }

        return [.. fallback.Brains.Select(b => new PublishedBrainRow(
            b.Name, b.Creature ?? "", b.Skill ?? "", b.Status ?? "", b.PolicySha256 ?? "", b.Portable, b.Published, null))];
    }

    private static bool IsGeneratedObject(string id, GlobalCreatureDto? creature, string? repoRoot)
    {
        if (id == UniteCreatures.R1 || creature?.Hardware == true)
            return false;

        if (repoRoot is not null)
        {
            var importPath = Path.Combine(UnitePaths.CreatureDir(repoRoot, id), "import", "import.json");
            if (File.Exists(importPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(importPath));
                    var root = doc.RootElement;
                    var source = Str(root, "source");
                    var tool = Str(root, "tool");
                    var mode = Str(root, "mode");
                    if (source.Contains("primitive", StringComparison.OrdinalIgnoreCase)
                        || source.Contains("generated", StringComparison.OrdinalIgnoreCase)
                        || source.Contains("code", StringComparison.OrdinalIgnoreCase)
                        || tool.Contains("primitive", StringComparison.OrdinalIgnoreCase)
                        || mode.Contains("primitive", StringComparison.OrdinalIgnoreCase)
                        || mode.Contains("ai", StringComparison.OrdinalIgnoreCase)
                        || root.TryGetProperty("preset", out _)
                        || root.TryGetProperty("prompt", out _))
                        return true;
                }
                catch (Exception ex) when (ex is IOException or JsonException)
                {
                    // Fall through to metadata heuristic.
                }
            }
        }

        return creature is not null && creature.Skinned.Count == 0 && creature.Meshes == 0;
    }

    internal static int ReadModelVersion(string? repoRoot, string modelId, int meshDetailLevel)
    {
        var stored = 0;
        if (!string.IsNullOrWhiteSpace(repoRoot))
        {
            var vpath = Path.Combine(UnitePaths.CreatureDir(repoRoot, modelId), "model_version.json");
            if (File.Exists(vpath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(vpath));
                    if (doc.RootElement.TryGetProperty("version", out var v) && v.TryGetInt32(out var iv))
                        stored = iv;
                }
                catch (Exception ex) when (ex is IOException or JsonException)
                {
                    // Fall back to detail-level version below.
                }
            }
        }
        return Math.Max(1, Math.Max(stored, 1 + Math.Max(0, meshDetailLevel)));
    }

    internal static int ReadSkinDetailLevel(string? repoRoot, string modelId)
    {
        if (string.IsNullOrWhiteSpace(repoRoot))
            return 0;
        var cdir = UnitePaths.CreatureDir(repoRoot, modelId);
        var skinPath = Path.Combine(cdir, "skin.glb");
        if (!File.Exists(skinPath))
            return 0;
        try
        {
            using var fs = File.OpenRead(skinPath);
            Span<byte> hdr = stackalloc byte[20];
            if (fs.Read(hdr) == 20 && hdr[0] == (byte)'g' && hdr[1] == (byte)'l' && hdr[2] == (byte)'T' && hdr[3] == (byte)'F')
            {
                var jsonLen = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(12, 4));
                if (jsonLen > 0 && jsonLen <= 2 * 1024 * 1024)
                {
                    var jsonBytes = new byte[jsonLen];
                    if (fs.Read(jsonBytes, 0, jsonLen) == jsonLen)
                    {
                        using var doc = JsonDocument.Parse(jsonBytes);
                        if (doc.RootElement.TryGetProperty("asset", out var asset)
                            && asset.TryGetProperty("extras", out var extras)
                            && extras.TryGetProperty("unite", out var unite)
                            && unite.TryGetProperty("detail_level", out var lvl)
                            && lvl.TryGetInt32(out var n) && n > 0)
                        {
                            return n;
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            // Fall back to level 1 when skin.glb exists.
        }
        return 1;
    }

    private static string BuildModelDetails(GlobalCreatureDto? c, bool hasContract, bool hasCloudSkin = false)
    {
        var parts = new List<string>();
        if (c is not null)
        {
            if (!string.IsNullOrWhiteSpace(c.Kind))
                parts.Add(c.Kind);
            parts.Add(c.Joints == 0 ? "rigid (0 joints)" : $"{c.Joints} joints");
            parts.Add(c.Skinned.Count > 0 || hasCloudSkin ? "3D skinned mesh" : "physics shapes");
            if (c.ContractVersion is { } v)
                parts.Add($"UNITE v{v}");
        }
        else if (hasContract)
        {
            parts.Add("contract ready (uncrawled)");
        }
        return string.Join(" · ", parts);
    }

    private static string BuildRunDetails(UniteBehaviourSession s, BehaviourRunProgressDto p)
    {
        var parts = new List<string>();
        if (p.EnvSteps is { } steps)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{steps / 1e6:0.0}M steps"));
        if (p.EpisodeSeconds is { } sec)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{sec:0.0} s stay-up"));
        if (p.FallsPerMinute is { } falls)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{falls:0.0} falls/min"));
        if (parts.Count == 0 && !string.IsNullOrWhiteSpace(s.Note))
            parts.Add(s.Note);
        if (parts.Count == 0)
            parts.Add(s.RunId);
        return string.Join(" · ", parts);
    }

    private static string GuessCreatureFromRunId(string runId, IEnumerable<string> knownCreatures)
    {
        if (runId.StartsWith("r1_", StringComparison.OrdinalIgnoreCase))
            return UniteCreatures.R1;
        foreach (var id in knownCreatures)
        {
            if (runId.StartsWith(id + "_", StringComparison.OrdinalIgnoreCase))
                return id;
        }
        return "";
    }

    private static string DisplayModelName(string id) => id switch
    {
        UniteCreatures.R1 => "Unitree R1",
        { Length: > 0 } => char.ToUpperInvariant(id[0]) + id[1..].Replace('_', ' '),
        _ => id,
    };

    private static string FormatApps(IReadOnlyList<string> apps) =>
        apps.Count <= 2 ? string.Join(", ", apps) : $"{apps.Count} apps";

    internal static async Task<double?> ResolveTrainingDurationSecondsAsync(
        UniteBehaviourSession? session, BehaviourLaptopTrainer laptop, GcpTrainingService cloud, CancellationToken ct)
    {
        if (session is null || string.IsNullOrWhiteSpace(session.RunId))
            return null;
        try
        {
            var speedJson = session.Target == TrainingTargets.Cloud
                ? await cloud.ReadRunFileAsync(session.RunId, "speed.json", ct)
                : await laptop.ReadRunFileAsync(session.RunId, "speed.json", ct);
            if (!string.IsNullOrWhiteSpace(speedJson))
            {
                using var doc = JsonDocument.Parse(speedJson);
                if (doc.RootElement.TryGetProperty("wall_s", out var wallEl) && wallEl.TryGetDouble(out var wall) && wall > 0)
                    return wall;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException)
        {
            // Fall through to session timestamps.
        }
        if (session.EndedAt is { } ended && ended > session.StartedAt)
            return Math.Round((ended - session.StartedAt).TotalSeconds, 1);
        return null;
    }

    private static string Str(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()?.Trim() ?? ""
            : "";
}
