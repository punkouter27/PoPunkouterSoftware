using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// One record of training: every UNITE run gets a session on its behaviour, however it was started. Step 3 records its
/// own runs; the command-line starters (<c>scripts/global/unite_pipeline.py</c>, <c>scripts/gcp/gcp_queue.py</c>)
/// <see cref="RegisterAsync">register</see> theirs through the loopback-only <c>POST /api/global/training/runs</c>; runs
/// that never did (trained before this existed, or while the site was down) are <see cref="AdoptAsync">adopted</see>
/// from their folders. A run belongs to the behaviour whose creature and skill are the brain's (sidecar), or, before
/// there is a brain, the trainer command's <c>--creature</c> and <c>--skill</c>.
/// </summary>
public sealed class TrainingRunRegistry(UniteBehaviourStore store, BehaviourLaptopTrainer laptop, GcpTrainingService cloud,
    IWebHostEnvironment env, TimeProvider clock, ILogger<TrainingRunRegistry> logger)
{
    /// <summary>Records (or moves) a command-line run's session. Null when the table cannot be reached.</summary>
    public async Task<(TrainingRunAdoptResultDto? Result, string? Problem)> RegisterAsync(TrainingRunRegisterRequest request, CancellationToken ct)
    {
        var records = await store.ListAsync(ct);
        if (records is null)
            return (null, null);
        var record = !string.IsNullOrWhiteSpace(request.BehaviourId)
            ? records.FirstOrDefault(r => string.Equals(r.Id, request.BehaviourId.Trim(), StringComparison.OrdinalIgnoreCase))
            : null;
        record ??= BehaviourRunAdoption.Match(records, request.Creature, request.Skill);
        if (record is null)
            return (null, NoBehaviour(request.Creature, request.Skill));
        var sessions = await store.ListSessionsAsync(record.Id, ct);
        if (sessions is null)
            return (null, null);

        var result = new TrainingRunAdoptResultDto();
        var now = clock.GetUtcNow();
        var line = $"{request.RunId} -> {record.Id} ({TrainingTargets.Label(request.Target)}, {request.State})";
        if (sessions.FirstOrDefault(s => s.RunId == request.RunId && s.Target == request.Target) is { } existing)
        {
            var planned = request.Iterations ?? existing.PlannedIterations;
            if (existing.State == request.State && existing.PlannedIterations == planned)
            {
                result.Known.Add(line);
                return (result, null);
            }

            // A pipeline reports every chunk: the next chunk's --iters is the schedule Step 4 counts against.
            var moved = existing.State == request.State
                ? existing with { PlannedIterations = planned }
                : existing with
                {
                    State = request.State,
                    EndedAt = request.State == SessionStates.Running ? null : now,
                    Note = request.State == SessionStates.Running ? existing.Note : $"{SessionStates.Label(request.State)} (reported by {Source(request)}).",
                    PlannedIterations = planned,
                };
            if (await store.SaveSessionAsync(moved, ct) != UniteBehaviourWrite.Ok)
                return (null, null);
            result.Adopted.Add(line);
            return (result, null);
        }

        var session = new UniteBehaviourSession
        {
            BehaviourId = record.Id,
            RunId = request.RunId,
            Target = request.Target,
            State = request.State,
            StartedAt = request.StartedAt ?? now,
            EndedAt = request.State == SessionStates.Running ? null : now,
            Checkpoint = request.Target == TrainingTargets.Cloud
                ? BehaviourRunAdoption.CloudCheckpoint(cloud.BucketRoot, request.RunId, request.Subfolder)
                : BehaviourRunAdoption.LaptopCheckpoint(request.RunId),
            Note = $"Started from the command line ({Source(request)}).",
            PlannedIterations = request.Iterations,
        };
        if (await store.SaveSessionAsync(session, ct) != UniteBehaviourWrite.Ok)
            return (null, null);
        await MarkInProgressAsync(record.Id, ct);
        logger.LogInformation("Registered {Target} run {RunId} for {Behaviour} ({Source})", request.Target, request.RunId, record.Id, Source(request));
        result.Adopted.Add(line);
        return (result, null);
    }

    /// <summary>
    /// Gives every UNITE run on this PC that has no session one: laptop run folders (<c>unite/behaviour_runs/*</c>)
    /// and cloud runs launched from here (<c>scripts/gcp/runs/*/job.env</c>, artifacts pulled or still in the bucket).
    /// Idempotent: a run already recorded (on any behaviour) is left as it is. Null when the table cannot be reached.
    /// </summary>
    public async Task<TrainingRunAdoptResultDto?> AdoptAsync(CancellationToken ct)
    {
        var records = await store.ListAsync(ct);
        if (records is null)
            return null;

        var known = new Dictionary<(string Target, string RunId), List<UniteBehaviourSession>>();
        foreach (var record in records)
        {
            if (await store.ListSessionsAsync(record.Id, ct) is not { } sessions)
                return null;
            foreach (var session in sessions)
            {
                if (!known.TryGetValue((session.Target, session.RunId), out var list))
                    known[(session.Target, session.RunId)] = list = [];
                list.Add(session);
            }
        }

        var result = new TrainingRunAdoptResultDto();
        var found = new List<(UniteBehaviourSession Session, CloudRunProbe? Probe)>();
        if (!laptop.IsAvailable && cloud.RepoRoot is null)
        {
            result.Skipped.Add("Nothing to adopt here: run folders are only on the PC (this app on localhost).");
            return result;
        }

        foreach (var (runId, identity, started, planned, why) in LaptopRuns())
        {
            if (known.TryGetValue((TrainingTargets.Laptop, runId), out var recorded))
            {
                result.Known.Add(await CorrectAsync(recorded, started, planned, ct) ?? runId);
                continue;
            }

            if (Pick(records, identity, why, runId, result) is not { } record)
                continue;
            var session = NewSession(record, runId, TrainingTargets.Laptop, started ?? clock.GetUtcNow(), BehaviourRunAdoption.LaptopCheckpoint(runId),
                "unite_pipeline.py or by hand") with
            { PlannedIterations = planned };
            found.Add((session, laptop.Probe(session)));
        }

        foreach (var (runId, identity, subfolder, started, planned, why) in CloudRuns())
        {
            if (known.TryGetValue((TrainingTargets.Cloud, runId), out var recorded))
            {
                result.Known.Add(await CorrectAsync(recorded, started, planned, ct) ?? runId);
                continue;
            }

            if (Pick(records, identity, why, runId, result) is not { } record)
                continue;
            var session = NewSession(record, runId, TrainingTargets.Cloud, started,
                BehaviourRunAdoption.CloudCheckpoint(cloud.BucketRoot, runId, subfolder), "gcp_queue.py") with
            { PlannedIterations = planned };
            found.Add((session, await cloud.ProbeRunAsync(runId, ct)));
        }

        foreach (var (runId, identity, subfolder, started, planned, probe, why) in ColabRuns())
        {
            if (known.TryGetValue((TrainingTargets.Cloud, runId), out var recorded))
            {
                result.Known.Add(await CorrectAsync(recorded, started, planned, ct) ?? runId);
                continue;
            }

            if (Pick(records, identity, why, runId, result) is not { } record)
                continue;
            var checkpoint = string.IsNullOrEmpty(subfolder)
                ? $"{BehaviourTrainingPlan.CloudRunsDir}/{runId}/checkpoint.pt"
                : $"{BehaviourTrainingPlan.CloudRunsDir}/{runId}/{subfolder}/checkpoint.pt";
            var session = NewSession(record, runId, TrainingTargets.Cloud, started, checkpoint, "Google Colab GPU") with
            { PlannedIterations = planned };
            found.Add((session, probe));
        }

        var now = clock.GetUtcNow();
        foreach (var (session, probe) in found)
        {
            var adopted = probe is null
                ? session with { Note = session.Note + " Its state is checked again on every read." }
                : session with
                {
                    State = probe.State,
                    HasCheckpoint = probe.HasCheckpoint,
                    Note = probe.Note ?? session.Note,
                    EndedAt = probe.State == SessionStates.Running ? null : probe.At ?? now,
                };
            if (await store.SaveSessionAsync(adopted, ct) != UniteBehaviourWrite.Ok)
            {
                result.Skipped.Add($"{session.RunId}: the session could not be saved; adopt again.");
                continue;
            }

            await MarkInProgressAsync(session.BehaviourId, ct);
            result.Adopted.Add($"{session.RunId} -> {session.BehaviourId} ({TrainingTargets.Label(session.Target)}, {adopted.State})");
        }

        logger.LogInformation("Adopted {Count} training run(s); {Known} already recorded, {Skipped} skipped",
            result.Adopted.Count, result.Known.Count, result.Skipped.Count);
        return result;
    }

    /// <summary>
    /// A run already recorded: moves its session to the run's real start when it is off by more than
    /// <see cref="BehaviourRunAdoption.StartTolerance"/> (sessions adopted before this read the adoption time), fills its
    /// planned iterations when missing, and drops a duplicate row a half-done move left. Idempotent: a session that is
    /// right is not written. Returns the line for the result.
    /// </summary>
    private async Task<string?> CorrectAsync(List<UniteBehaviourSession> recorded, DateTimeOffset? started, int? planned, CancellationToken ct)
    {
        var session = recorded.MinBy(s => started is { } at ? (s.StartedAt - at).Duration() : TimeSpan.Zero)!;
        foreach (var duplicate in recorded.Where(s => s != session && s.BehaviourId == session.BehaviourId))
            await store.MoveSessionAsync(session, duplicate.StartedAt, ct);

        var moveStart = started is { } real && (session.StartedAt - real).Duration() > BehaviourRunAdoption.StartTolerance;
        var fillPlanned = session.PlannedIterations is null && planned is not null;
        if (!moveStart && !fillPlanned)
            return null;

        var corrected = session with
        {
            StartedAt = moveStart ? started!.Value : session.StartedAt,
            PlannedIterations = session.PlannedIterations ?? planned,
        };
        if (await store.MoveSessionAsync(corrected, session.StartedAt, ct) != UniteBehaviourWrite.Ok)
            return $"{session.RunId}: could not be corrected; adopt again.";
        logger.LogInformation("Corrected {RunId}: started {Old} -> {New}, planned {Planned}", session.RunId, session.StartedAt, corrected.StartedAt,
            corrected.PlannedIterations);
        return $"{session.RunId} (corrected: " + string.Join(", ", new[]
        {
            moveStart ? $"started {corrected.StartedAt:yyyy-MM-dd HH:mm} UTC, not {session.StartedAt:yyyy-MM-dd HH:mm}" : null,
            fillPlanned ? $"{planned} iterations planned" : null,
        }.OfType<string>()) + ")";
    }

    private UniteBehaviourRecord? Pick(List<UniteBehaviourRecord> records, BehaviourRunAdoption.RunIdentity? identity, string? why,
        string runId, TrainingRunAdoptResultDto result)
    {
        if (identity is null)
        {
            result.Skipped.Add($"{runId}: {why}");
            return null;
        }

        if (BehaviourRunAdoption.Match(records, identity.Creature, identity.Skill) is not { } record)
        {
            result.Skipped.Add($"{runId}: {NoBehaviour(identity.Creature, identity.Skill)}");
            return null;
        }

        // A brain from an older UNITE contract than its creature's current one is legacy: it is not this behaviour's run.
        if (identity.ContractVersion is { } brainMajor && ContractMajor(identity.Creature) is { } current && brainMajor != current)
        {
            result.Skipped.Add($"{runId}: a UNITE v{brainMajor} brain; {identity.Creature} is on contract v{current} now.");
            return null;
        }

        return record;
    }

    private static UniteBehaviourSession NewSession(UniteBehaviourRecord record, string runId, string target, DateTimeOffset started,
        string checkpoint, string source) => new()
        {
            BehaviourId = record.Id,
            RunId = runId,
            Target = target,
            State = SessionStates.Running,
            StartedAt = started,
            Checkpoint = checkpoint,
            Note = $"Adopted: trained outside the site ({source}).",
        };

    /// <summary>
    /// Laptop run folders with what names their creature and skill (the sidecar, the pipeline's status, or launch.txt),
    /// when each really started (<see cref="BehaviourRunAdoption.LaptopStart"/>) and its planned iterations (launch.txt's
    /// <c>--iters</c>, or the pipeline's chunk).
    /// </summary>
    private IEnumerable<(string RunId, BehaviourRunAdoption.RunIdentity? Identity, DateTimeOffset? Started, int? Planned, string? Why)> LaptopRuns()
    {
        if (!laptop.IsAvailable)
            yield break;
        var root = laptop.RunsRoot;
        if (!Directory.Exists(root))
            yield break;

        foreach (var dir in Directory.GetDirectories(root).Order(StringComparer.Ordinal))
        {
            var runId = Path.GetFileName(dir);
            if (!BehaviourRunAdoption.IsRunId(runId))
                continue;

            var status = laptop.ReadPipelineStatus(runId);
            var (pipeline, _, pipelineStarted) = BehaviourRunAdoption.ReadPipelineStatus(status);
            var launch = laptop.ReadRunFile(runId, "launch.txt");
            var started = Started(dir, pipelineStarted, launch is not null, laptop.ReadRunFile(runId, "train_log.csv"));
            var planned = BehaviourProgress.PlannedIterations(launch) ?? BehaviourRunAdoption.PipelineChunkIterations(status);
            var sidecar = laptop.ReadRunFile(runId, "policy.json");
            if (sidecar is not null)
            {
                var identity = BehaviourRunAdoption.ReadSidecar(sidecar);
                yield return (runId, identity, started, planned, identity is null ? "its brain is not a UNITE brain (legacy or foreign sidecar)." : null);
                continue;
            }

            var launched = BehaviourRunAdoption.ParseTrainerCommand(launch)?.Identity;
            var named = pipeline ?? launched;
            yield return (runId, named, started, planned, named is null ? "nothing names its creature and skill (no sidecar, pipeline status or launch.txt)." : null);
        }
    }

    /// <summary>
    /// Cloud runs launched from this PC by gcp_queue.py: job.env names the trainer command (and so the creature, skill,
    /// folder and <c>--iters</c>); gcp_queue.py writes it when it launches the VM, so its time is the run's start.
    /// </summary>
    private IEnumerable<(string RunId, BehaviourRunAdoption.RunIdentity? Identity, string? Subfolder, DateTimeOffset Started, int? Planned, string? Why)> CloudRuns()
    {
        if (cloud.RepoRoot is not { } repo)
            yield break;
        var root = Path.Combine(repo, GcpTrainingService.PulledRunsDir);
        if (!Directory.Exists(root))
            yield break;

        foreach (var dir in Directory.GetDirectories(root).Order(StringComparer.Ordinal))
        {
            var runId = Path.GetFileName(dir);
            var envPath = Path.Combine(dir, "job.env");
            if (!BehaviourRunAdoption.IsRunId(runId) || !File.Exists(envPath))
                continue;

            var jobEnv = BehaviourRunAdoption.ReadJobEnv(File.ReadAllText(envPath));
            var started = new DateTimeOffset(File.GetLastWriteTimeUtc(envPath), TimeSpan.Zero);
            var planned = BehaviourProgress.PlannedIterations(jobEnv.GetValueOrDefault("COMMAND"));
            if (jobEnv.GetValueOrDefault("RUN_ID") != runId || BehaviourRunAdoption.ParseTrainerCommand(jobEnv.GetValueOrDefault("COMMAND")) is not { } command)
            {
                yield return (runId, null, null, started, planned, "not one UNITE trainer run (another trainer, or several brains in one job).");
                continue;
            }

            if (BehaviourRunAdoption.CloudSubfolder(runId, command.Out) is not { } subfolder)
            {
                yield return (runId, null, null, started, planned, $"its trainer writes outside cloud_runs/{runId}.");
                continue;
            }

            // The brain, once there is one, has the last word on what it is.
            var pulled = cloud.PulledRunDir(runId) is { } p && File.Exists(Path.Combine(p, "policy.json")) ? File.ReadAllText(Path.Combine(p, "policy.json")) : null;
            var identity = pulled is null ? command.Identity : BehaviourRunAdoption.ReadSidecar(pulled);
            yield return (runId, identity, subfolder, started, planned, identity is null ? "its brain is not a UNITE brain (legacy or foreign sidecar)." : null);
        }
    }

    /// <summary>
    /// Headless Google Colab GPU runs launched from this PC (<c>unite/cloud_runs/*/colab_meta.json</c> +
    /// <c>colab_status.json</c>): adopted into the behaviour's sessions so UNITE Home shows their real status and 10-corner results.
    /// </summary>
    private IEnumerable<(string RunId, BehaviourRunAdoption.RunIdentity? Identity, string? Subfolder, DateTimeOffset Started, int? Planned, CloudRunProbe? Probe, string? Why)> ColabRuns()
    {
        if (cloud.RepoRoot is not { } repo)
            yield break;
        var root = Path.Combine(repo, BehaviourTrainingPlan.CloudRunsDir);
        if (!Directory.Exists(root))
            yield break;

        foreach (var dir in Directory.GetDirectories(root).Order(StringComparer.Ordinal))
        {
            var runId = Path.GetFileName(dir);
            var metaPath = Path.Combine(dir, "colab_meta.json");
            var statusPath = Path.Combine(dir, "colab_status.json");
            if (!BehaviourRunAdoption.IsRunId(runId) || (!File.Exists(metaPath) && !File.Exists(statusPath)))
                continue;

            var meta = File.Exists(metaPath) ? File.ReadAllText(metaPath) : null;
            var status = File.Exists(statusPath) ? File.ReadAllText(statusPath) : null;
            var pulledDir = cloud.PulledRunDir(runId);
            var hasCard = pulledDir is not null && File.Exists(Path.Combine(pulledDir, "policy.training.json"));
            var hasCkpt = pulledDir is not null && File.Exists(Path.Combine(pulledDir, "checkpoint.pt"));
            var info = BehaviourRunAdoption.ReadColabRun(meta, status, hasCard);
            var fallbackStart = new DateTimeOffset(
                File.Exists(metaPath) ? File.GetLastWriteTimeUtc(metaPath) : File.GetLastWriteTimeUtc(statusPath),
                TimeSpan.Zero);
            if (info is null)
            {
                yield return (runId, null, null, fallbackStart, null, null, "colab_meta.json/colab_status.json does not name a valid creature and skill.");
                continue;
            }

            var pulledSidecar = pulledDir is not null && File.Exists(Path.Combine(pulledDir, "policy.json"))
                ? File.ReadAllText(Path.Combine(pulledDir, "policy.json"))
                : null;
            var identity = pulledSidecar is null ? info.Identity : BehaviourRunAdoption.ReadSidecar(pulledSidecar);
            var probe = new CloudRunProbe(info.State, hasCkpt, info.Note, info.Ended);
            yield return (runId, identity, info.Subfolder, info.Started ?? fallbackStart, info.Planned, probe,
                identity is null ? "its brain is not a UNITE brain (legacy or foreign sidecar)." : null);
        }
    }

    private int? ContractMajor(string creature)
    {
        var root = UnitePaths.CreaturesRoot(env.ContentRootPath);
        var path = root is null || !BehaviourIds.IsValid(creature) ? null : Path.Combine(root, creature, "contract.json");
        return path is not null && File.Exists(path) ? CandidateEvaluator.ReadContract(File.ReadAllText(path))?.ContractMajor : null;
    }

    private async Task MarkInProgressAsync(string behaviourId, CancellationToken ct)
    {
        // PRD C1, as Step 3 does: a Not trained behaviour that is training is In progress. The ETag keeps an edit made meanwhile.
        var (_, record, etag) = await store.GetAsync(behaviourId, ct);
        if (record is { Status: BehaviourStatuses.NotTrained })
            await store.ReplaceAsync(record with { Status = BehaviourStatuses.InProgress, UpdatedAt = clock.GetUtcNow() }, etag, ct);
    }

    /// <summary>A laptop run folder's real start (<see cref="BehaviourRunAdoption.LaptopStart"/>) from its file times.</summary>
    private static DateTimeOffset? Started(string dir, DateTimeOffset? pipelineStarted, bool hasLaunch, string? log)
    {
        static DateTimeOffset Utc(DateTime t) => new(DateTime.SpecifyKind(t, DateTimeKind.Utc), TimeSpan.Zero);
        var files = new DirectoryInfo(dir).GetFiles();
        var launch = files.FirstOrDefault(f => f.Name == "launch.txt");
        var logFile = files.FirstOrDefault(f => f.Name == "train_log.csv");
        return BehaviourRunAdoption.LaptopStart(pipelineStarted,
            hasLaunch && launch is not null ? Utc(launch.LastWriteTimeUtc) : null,
            Utc(Directory.GetCreationTimeUtc(dir)),
            files.Length == 0 ? null : Utc(files.Min(f => f.LastWriteTimeUtc)),
            logFile is null ? null : Utc(logFile.LastWriteTimeUtc),
            log);
    }

    private static string Source(TrainingRunRegisterRequest request) =>
        string.IsNullOrWhiteSpace(request.Source) ? "the command line" : request.Source.Trim();

    private static string NoBehaviour(string creature, string skill) =>
        $"no behaviour trains {creature} + {skill}. Add one on UNITE Home (/global/home), then adopt again.";
}
