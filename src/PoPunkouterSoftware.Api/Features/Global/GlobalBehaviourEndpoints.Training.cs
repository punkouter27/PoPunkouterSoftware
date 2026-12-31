using FluentValidation;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// The R1 behaviour workshop (docs/prd.md Epics B–F, docs/architecture.md, R1 behaviour workshop): <c>/api/global/behaviours</c>, owner-only like
/// the rest of <c>/api/global</c>.
/// </summary>
/// <remarks>
/// The first read seeds the table from the crawl's R1 skills backlog (owner's decision D2: the table then becomes
/// the source of truth). When the table cannot be reached the same seed is returned with <c>saved: false</c>, so
/// the page still shows the behaviours, read-only.
/// </remarks>
internal static partial class GlobalBehaviourEndpoints
{
    /// <summary>How long a training VM's links to a cloud model's files work: it downloads them within minutes of boot.</summary>
    private static readonly TimeSpan CloudModelLinkLifetime = TimeSpan.FromHours(3);

    private static void MapTrainingRoutes(WebApplication app, RouteGroupBuilder behaviours)
    {
        // ── Training (slice 3): one session per run of the trainer; running sessions are re-checked on every read ──

        // The UNITE factory (scripts/global/unite_factory.py) trains a behaviour's AI-generated skill on its own cloud
        // jobs: it needs the validated plug-in and its trainer spec as files. Read-only; 404 when the skill is built in.
        behaviours.MapGet("/{id}/skill-files", async (string id, UniteBehaviourStore store, CancellationToken ct) =>
            {
                var (found, record, _) = await store.GetAsync(id, ct);
                if (found == UniteBehaviourWrite.Missing)
                    return Results.Problem($"There is no behaviour '{id}'.", statusCode: StatusCodes.Status404NotFound);
                if (record is null)
                    return Unavailable();
                var (_, skill) = await store.GetSkillAsync(record.Skill, ct);
                if (skill is null)
                    return Results.Problem($"'{record.Skill}' is not an AI-generated skill.", statusCode: StatusCodes.Status404NotFound);
                var pyFile = $"{skill.SkillId}.py";
                var body = new System.Text.Json.Nodes.JsonObject
                {
                    ["skill_id"] = skill.SkillId,
                    ["file"] = pyFile,
                    ["code"] = skill.Code,
                    ["spec"] = skill.ToTrainerSpecJson(pyFile),
                };
                return Results.Text(body.ToJsonString(), "application/json");
            })
            .WithName("GetBehaviourSkillFiles");

        // Automated reward-shaping critic & early-stop heuristic (item 16): saves GCP Spot GPU budget.
        behaviours.MapPost("/{id}/critic", async (string id, UniteBehaviourStore store, TrainingCriticService critic, CancellationToken ct) =>
            {
                var (found, record, _) = await store.GetAsync(id, ct);
                if (found == UniteBehaviourWrite.Missing)
                    return Results.Problem($"There is no behaviour '{id}'.", statusCode: StatusCodes.Status404NotFound);
                if (record is null)
                    return Unavailable();
                var sessions = await store.ListSessionsAsync(id, ct) ?? [];
                var candidates = await store.ListCandidatesAsync(id, ct) ?? [];
                var (_, skill) = await store.GetSkillAsync(record.Skill, ct);
                return Results.Ok(await critic.EvaluateAsync(record, sessions, candidates, skill, ct));
            })
            .WithName("EvaluateBehaviourCritic")
            .RequireSameOrigin();

        behaviours.MapGet("/{id}", async (string id, GlobalDataStore data, UniteBehaviourStore store,
                GcpTrainingService cloud, BehaviourLaptopTrainer laptop, BehaviourPublisher publisher,
                BehaviourSkillGenerator generator, LocalTrainingService local, UniteCloudCreatures cloudModels,
                BehaviourAutoPublisher autoPublisher, TimeProvider clock, IWebHostEnvironment env, CancellationToken ct) =>
            {
                var (found, record, _) = await store.GetAsync(id, ct);
                if (found == UniteBehaviourWrite.Missing)
                    return Results.Problem($"There is no behaviour '{id}'.", statusCode: StatusCodes.Status404NotFound);
                if (record is null)
                    return Unavailable();

                var (_, generatedSkill) = await store.GetSkillAsync(record.Skill, ct);
                var dynamicSkills = generatedSkill is null ? null : new[] { generatedSkill.ToSkillDto() };
                var sessions = await RefreshAsync(await store.ListSessionsAsync(id, ct) ?? [], store, cloud, laptop, clock, ct);
                var candidates = await store.ListCandidatesAsync(id, ct) ?? [];
                candidates = await IngestAsync(record, sessions, candidates, store, cloud, laptop, clock, env, ct, cloudModels, autoPublisher);
                var newest = sessions.MaxBy(s => s.StartedAt);
                var resume = newest is null ? null : BehaviourTrainingPlan.ContinueSource(sessions, newest.Target);
                var versions = await store.ListVersionsAsync(id, ct) ?? [];
                var basis = record.BasedOnVersion is { } basedOn ? versions.FirstOrDefault(v => v.Version == basedOn) : null;
                var bodyType = BodyType(record.Creature, data, env);
                var brains = await SeedBrainsAsync(record, candidates, sessions, store, bodyType, ct);
                var startFrom = new[] { TrainingTargets.Cloud, TrainingTargets.Laptop }
                    .Select(t => BehaviourTrainingPlan.Seed(record, t, basis, brains, cloud.BucketRoot, laptop.HasLatestCheckpoint, bodyType, baseSkill: generatedSkill?.Base))
                    .OfType<BehaviourSeedDto>()
                    .ToList();
                var creatureId = UniteCreatures.OrDefault(record.Creature);
                string? cloudProblem = local.RepoRoot is { } repoRoot
                    ? await UncommittedCreatureProblemAsync(repoRoot, creatureId, ct)
                    : null;
                if (cloudProblem is not null && await cloudModels.HasPackageFilesAsync(creatureId, ct))
                    cloudProblem = null;
                return Results.Ok(new UniteBehaviourDetailDto
                {
                    Behaviour = Project(record, data, dynamicSkills),
                    Sessions = [.. sessions.OrderByDescending(s => s.StartedAt).Select(s => s.ToDto())],
                    Candidates = candidates,
                    Versions = versions,
                    CanComplete = publisher.IsAvailable,
                    LaptopAvailable = laptop.IsAvailable,
                    LaptopGpu = laptop.UsesGpu(record.Skill, dynamicSkills),
                    IsArm64 = laptop.IsArm64,
                    LaptopTrainingNote = laptop.PlatformNote,
                    CloudMode = cloud.Mode,
                    CloudProblem = cloudProblem,
                    StartProblem = BehaviourTrainingPlan.StartProblem(record, sessions, new BehaviourTrainRequest(), BodyType(record.Creature, data, env), dynamicSkills),
                    ContinueRunId = resume?.RunId,
                    ExportRunId = laptop.IsAvailable ? BehaviourTrainingPlan.ExportSource(sessions)?.RunId : null,
                    StartFrom = startFrom,
                    GeneratedSkill = generatedSkill?.ToSummaryDto(),
                    CanGenerateSkill = generator.IsAvailable,
                });
            })
            .WithName("GetGlobalBehaviour");

        behaviours.MapPost("/{id}/train", async (string id, BehaviourTrainRequest request, UniteBehaviourStore store,
                GcpTrainingService cloud, BehaviourLaptopTrainer laptop, LocalTrainingService local, TimeProvider clock,
                GlobalDataStore data, IWebHostEnvironment env, UniteCloudCreatures cloudModels, CancellationToken ct) =>
            {
                var (found, record, etag) = await store.GetAsync(id, ct);
                if (found == UniteBehaviourWrite.Missing)
                    return Results.Problem($"There is no behaviour '{id}'.", statusCode: StatusCodes.Status404NotFound);
                if (record is null)
                    return Unavailable();
                var stored = await store.ListSessionsAsync(id, ct);
                if (stored is null)
                    return Unavailable();

                var (_, generatedSkill) = await store.GetSkillAsync(record.Skill, ct);
                var dynamicSkills = generatedSkill is null ? null : new[] { generatedSkill.ToSkillDto() };
                var sessions = await RefreshAsync(stored, store, cloud, laptop, clock, ct);
                if (BehaviourTrainingPlan.StartProblem(record, sessions, request, BodyType(record.Creature, data, env), dynamicSkills) is { } problem)
                    return Results.Problem(problem, statusCode: StatusCodes.Status409Conflict);

                // Cloud VMs clone the git repo: refuse to launch a Spot VM if a newly imported creature has uncommitted files locally
                // and has not been mirrored to stpobrains/creatures/<id>/files/.
                string? uncommittedProblem = null;
                var mirroredInBlob = false;
                if (request.Target == TrainingTargets.Cloud && !request.Dry)
                {
                    var creatureId = UniteCreatures.OrDefault(record.Creature);
                    mirroredInBlob = cloudModels.Current.Has(creatureId) || await cloudModels.HasPackageFilesAsync(creatureId, ct);
                    if (local.RepoRoot is { } repoRoot)
                    {
                        uncommittedProblem = await UncommittedCreatureProblemAsync(repoRoot, creatureId, ct);
                        if (!mirroredInBlob && uncommittedProblem is not null)
                            return Results.Problem(uncommittedProblem, statusCode: StatusCodes.Status409Conflict);
                    }
                }

                var from = request.Continue ? BehaviourTrainingPlan.ContinueSource(sessions, request.Target) : null;
                var now = clock.GetUtcNow();

                // A new run fine-tunes the best brain it can start from (owner, 2026-12-03: 10M steps from scratch barely
                // taught the R1 to stand): after Improve the Complete version it improves, else the behaviour's own best
                // brain, else the best brain of the same model (the R1 stand from the walk). "From scratch" opts out.
                BehaviourVersionDto? basis = null;
                if (from is null && !request.Scratch && record.BasedOnVersion is { } basedOn)
                {
                    basis = (await store.ListVersionsAsync(id, ct) ?? []).FirstOrDefault(v => v.Version == basedOn);
                    if (basis is not null && basis.Target != request.Target)
                    {
                        if (request.Quick)
                        {
                            // Allow fast local GPU quick-smoke runs even when the prior version was trained on Cloud/Colab.
                            basis = null;
                        }
                        else
                        {
                            return Results.Problem($"v{basedOn} was trained on {TrainingTargets.Label(basis.Target)}; improve it there, where its checkpoint is.",
                                statusCode: StatusCodes.Status409Conflict);
                        }
                    }
                }

                BehaviourSeedDto? seed = null;
                if (from is null && !request.Scratch)
                {
                    var bodyType = BodyType(record.Creature, data, env);
                    var brains = await SeedBrainsAsync(record, await store.ListCandidatesAsync(id, ct) ?? [], sessions, store, bodyType, ct);
                    seed = BehaviourTrainingPlan.Seed(record, request.Target, basis, brains, cloud.BucketRoot, laptop.HasLatestCheckpoint, bodyType, baseSkill: generatedSkill?.Base);
                }

                // A Continue keeps its checkpoint's schedule and curriculum (unite_train.py takes the iterations from the checkpoint).
                var quick = request.Quick && from is null;
                var fullCurriculum = from?.StartedFrom is not null;
                TrainActionResponse launched;
                string? checkpoint = null;
                int planned;
                if (request.Target == TrainingTargets.Cloud)
                {
                    // A model made on the site (or mirrored from localhost) lives in the cloud model store, not in git: the VM downloads its package.
                    IReadOnlyList<TrainingPayloadBuilder.VmFile>? modelFiles = null;
                    var creatureId = UniteCreatures.OrDefault(record.Creature);
                    if (cloudModels.Current.Has(creatureId) || (mirroredInBlob && uncommittedProblem is not null))
                    {
                        modelFiles = await cloudModels.FileLinksAsync(creatureId, sign: !request.Dry, CloudModelLinkLifetime, ct);
                        if (modelFiles is null)
                        {
                            return Results.Problem($"The files of the cloud model '{creatureId}' could not be read from the model store. Try again in a minute.",
                                statusCode: StatusCodes.Status503ServiceUnavailable);
                        }
                    }

                    var job = BehaviourTrainingPlan.CloudJob(record, from?.Checkpoint, request.Hours, seed?.Checkpoint, quick, fullCurriculum, generatedSkill, algo: request.Algo, peftRank: request.PeftRank, useAmpStyle: request.UseAmpStyle);
                    planned = TrainingSchedule.PlannedIterations(false, quick, record.Skill, record.MinTrainingHours);
                    launched = await cloud.LaunchBehaviourAsync(job, request.Dry, modelFiles, ct);
                    if (!request.Dry && !launched.Ok && launched.Mode == "quota-busy" && local.RepoRoot is { } factoryRoot)
                    {
                        var workId = $"behaviour:{record.Id}";
                        var label = string.IsNullOrWhiteSpace(record.Creature) ? record.Title : $"{record.Creature}: {record.Title}";
                        FactoryPriorities.EnqueueFront(factoryRoot, workId, now, label);
                        var why = launched.Output.Split('\n', 2)[0].Trim();
                        launched = new TrainActionResponse
                        {
                            Ok = true,
                            Mode = "queued",
                            Output = $"Queued '{record.Title}' as #1 in the Training Queue — {why} The factory will start it automatically on Google Cloud once the active run finishes.",
                        };
                    }
                    if (launched is { Ok: true, RunId: { } run })
                        checkpoint = BehaviourTrainingPlan.CloudCheckpoint(cloud.BucketRoot, run);
                }
                else
                {
                    var usesGpu = laptop.UsesGpu(record.Skill, dynamicSkills);
                    var (localRate, _) = TrainingSchedule.ResolveLocalRate(data.LoadSpeed(), UniteCreatures.OrDefault(record.Creature), usesGpu);
                    planned = TrainingSchedule.PlannedIterations(usesGpu, quick, record.Skill, record.MinTrainingHours, localRate);
                    launched = laptop.Start(record, BehaviourTrainingPlan.RunId(record.Id, now), from, request.Dry, seed?.Checkpoint, quick, fullCurriculum, generatedSkill, request.Pipeline, stepsPerSecond: localRate, algo: request.Algo, peftRank: request.PeftRank, useAmpStyle: request.UseAmpStyle);
                    if (launched is { Ok: true, RunId: { } run })
                        checkpoint = $"{BehaviourTrainingPlan.LaptopRunFolder(run)}/checkpoint.pt";
                }

                if (from is not null)
                    planned = from.PlannedIterations ?? BehaviourProgress.PlannedIterations(from.Target == TrainingTargets.Laptop
                        ? laptop.ReadRunFile(from.RunId, "launch.txt") : null) ?? planned;
                var startedFrom = from?.StartedFrom ?? (seed is null ? null : seed.Version is { } v ? $"v{v}" : seed.RunId);
                if (launched.Ok && launched.Mode != "queued")
                {
                    launched.Output = (from is not null
                        ? $"Continues {from.RunId}{(startedFrom is null ? "" : $" (fine-tuned from {startedFrom})")}."
                        : seed is not null
                            ? $"Starts from {SeedLabel(seed)}, on the full envelope (--curriculum full)."
                            : "Starts from scratch (random weights).") + $" {planned} iterations.\n" + launched.Output;
                }

                if (request.Dry || !launched.Ok || launched.RunId is null || checkpoint is null)
                    return Results.Ok(launched);

                var saved = await store.SaveSessionAsync(new UniteBehaviourSession
                {
                    BehaviourId = record.Id,
                    RunId = launched.RunId,
                    Target = request.Target,
                    StartedAt = now,
                    ContinuedFrom = from?.RunId,
                    Checkpoint = checkpoint,
                    PlannedIterations = planned,
                    StartedFrom = startedFrom,
                }, ct);
                if (saved != UniteBehaviourWrite.Ok)
                    launched.Output += "\nWARNING: the run started but its session could not be recorded; check the table before starting another.";

                // PRD C1: starting moves a Not trained behaviour to In progress. The ETag keeps an edit made meanwhile.
                if (record.Status == BehaviourStatuses.NotTrained)
                    await store.ReplaceAsync(record with { Status = BehaviourStatuses.InProgress, UpdatedAt = now }, etag, ct);

                return Results.Ok(launched);
            })
            .WithName("TrainGlobalBehaviour")
            .RequireSameOrigin();

        behaviours.MapPost("/{id}/stop", async (string id, UniteBehaviourStore store, GcpTrainingService cloud,
                BehaviourLaptopTrainer laptop, ComputeBackendService compute, UniteRunArchive runArchive,
                UniteInventoryService inventory, TimeProvider clock, CancellationToken ct) =>
            {
                if (compute.TryStopColabRun(id) is { } colabStopped)
                    return Results.Ok(colabStopped);

                var stored = await store.ListSessionsAsync(id, ct);
                if (stored is null)
                    return Unavailable();

                var sessions = await RefreshAsync(stored, store, cloud, laptop, clock, ct);
                if (sessions.FirstOrDefault(s => s.State == SessionStates.Running) is not { } running)
                    return Results.Problem("Nothing is training for this behaviour.", statusCode: StatusCodes.Status409Conflict);

                if (running.RunId.StartsWith("factory_colab_", StringComparison.OrdinalIgnoreCase))
                {
                    var now = clock.GetUtcNow();
                    _ = compute.TryStopColabRun(running.RunId);
                    await store.SaveSessionAsync(running with
                    {
                        State = SessionStates.Stopped,
                        EndedAt = now,
                        Note = "Stopped from the website.",
                    }, ct);
                    var stoppedJson = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        run_id = running.RunId,
                        status = "stopped",
                        ended_at = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
                        last_line = "Stopped from the website",
                    });
                    await runArchive.WriteTextAsync(running.RunId, "colab_status.json", stoppedJson, ct);
                    inventory.Invalidate();
                    return Results.Ok(new TrainActionResponse
                    {
                        Ok = true,
                        Mode = "stop",
                        RunId = running.RunId,
                        Output = $"Stopped Google Colab session {running.RunId}.",
                    });
                }

                return Results.Ok(running.Target == TrainingTargets.Cloud
                    ? await cloud.RequestStopAsync(running.RunId, ct)
                    : laptop.RequestStop(running.RunId));
            })
            .WithName("StopGlobalBehaviour")
            .RequireSameOrigin();

        // Export now: a stopped laptop run's checkpoint becomes a brain (ONNX + 10-environment check) without more
        // training. The session runs again until the card appears, then finishes and is ingested like any other.
        behaviours.MapPost("/{id}/export", async (string id, BehaviourExportRequest request, UniteBehaviourStore store,
                GcpTrainingService cloud, BehaviourLaptopTrainer laptop, TimeProvider clock, CancellationToken ct) =>
            {
                var (found, record, _) = await store.GetAsync(id, ct);
                if (found == UniteBehaviourWrite.Missing)
                    return Results.Problem($"There is no behaviour '{id}'.", statusCode: StatusCodes.Status404NotFound);
                if (record is null)
                    return Unavailable();
                var stored = await store.ListSessionsAsync(id, ct);
                if (stored is null)
                    return Unavailable();

                var sessions = await RefreshAsync(stored, store, cloud, laptop, clock, ct);
                if (BehaviourTrainingPlan.ExportSource(sessions) is not { } source)
                {
                    return Results.Problem("There is no stopped laptop run with a checkpoint to export (and nothing may be training).",
                        statusCode: StatusCodes.Status409Conflict);
                }

                var launched = laptop.Export(record, source, request.Dry);
                if (request.Dry || !launched.Ok)
                    return Results.Ok(launched);

                var saved = await store.SaveSessionAsync(source with
                {
                    State = SessionStates.Running,
                    EndedAt = null,
                    Note = "Exporting the stopped checkpoint.",
                }, ct);
                if (saved != UniteBehaviourWrite.Ok)
                    launched.Output += "\nWARNING: the export started but its session could not be updated; Refresh may not show the brain.";
                return Results.Ok(launched);
            })
            .WithName("ExportGlobalBehaviour")
            .RequireSameOrigin();

    }
}
