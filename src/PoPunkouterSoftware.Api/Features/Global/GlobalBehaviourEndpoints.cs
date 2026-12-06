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
internal static class GlobalBehaviourEndpoints
{
    internal static WebApplication MapGlobalBehaviourEndpoints(this WebApplication app)
    {
        app.MapGet("/api/global/host", (IWebHostEnvironment env, LocalTrainingService local, ModelImporter importer,
                BehaviourLaptopTrainer laptop, GcpTrainingService cloud, BehaviourPublisher publisher,
                BrainRepoExporter exporter, BehaviourSkillGenerator generator) =>
            {
                var isLocal = env.IsDevelopment() && local.RepoRoot is not null;
                return Results.Ok(new GlobalHostCapabilitiesDto
                {
                    IsLocalPc = isLocal,
                    EnvironmentLabel = isLocal ? "Local PC" : "Azure",
                    CanImportModels = importer.Unavailable is null,
                    ImportUnavailableReason = importer.Unavailable,
                    CanTrainLaptop = laptop.IsAvailable,
                    HasLaptopGpu = laptop.HasGpu,
                    CanTrainCloud = cloud.Mode != "unconfigured",
                    CloudMode = cloud.Mode,
                    CanPublish = publisher.IsAvailable,
                    CanExportToRepos = exporter.IsAvailable,
                    CanGenerateSkills = generator.IsAvailable,
                });
            })
            .WithTags("Global")
            .WithName("GetGlobalHostCapabilities")
            .RequireAuthorization();

        var behaviours = app.MapGroup("/api/global/behaviours").WithTags("Global").RequireAuthorization();

        behaviours.MapGet("/", async (GlobalDataStore data, UniteBehaviourStore store, BehaviourSkillGenerator generator,
                TimeProvider clock, CancellationToken ct) =>
            {
                var crawl = data.LoadBrains();
                var records = await store.ListAsync(ct);
                var saved = records is not null;
                if (records is { Count: 0 })
                {
                    var seed = UniteBehaviourCatalog.Seed(crawl.Skills, clock.GetUtcNow());
                    saved = await store.AddMissingAsync(seed, ct);
                    records = saved ? await store.ListAsync(ct) ?? seed : seed;
                }

                records ??= UniteBehaviourCatalog.Seed(crawl.Skills, clock.GetUtcNow());
                var dynamicSkills = await LoadDynamicSkillsAsync(store, ct);
                return Results.Ok(new UniteBehaviourListDto
                {
                    Behaviours = UniteBehaviourCatalog.Project(records, crawl.Skills, dynamicSkills),
                    Saved = saved,
                    Crawled = crawl.Generated,
                    Skills = [.. BehaviourSkills.All(dynamicSkills)],
                    CanGenerateSkills = generator.IsAvailable,
                });
            })
            .WithName("GetGlobalBehaviours");

        behaviours.MapPost("/", async (UniteBehaviourEditRequest request, IValidator<UniteBehaviourEditRequest> validator,
                GlobalDataStore data, UniteBehaviourStore store, TimeProvider clock, IWebHostEnvironment env, CancellationToken ct) =>
            {
                var validation = await validator.ValidateAsync(request, ct);
                if (!validation.IsValid)
                    return Results.ValidationProblem(validation.ToDictionary());

                // Every UNITE model can be trained (owner, 2026-12-01), but only a model UNITE knows: one in the catalogue
                // (unite.json) or with a contract in the creatures folder.
                var creature = UniteBehaviourCatalog.CreatureOf(request);
                if (!IsKnownCreature(creature, data, env))
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        [nameof(UniteBehaviourEditRequest.Creature)] = [$"'{creature}' is not a UNITE model. Pick one from Step 1."],
                    });
                }

                var dynamicSkills = await LoadDynamicSkillsAsync(store, ct);
                if (SkillMismatch(request.Skill, BodyType(creature, data, env), dynamicSkills) is { } mismatch)
                    return mismatch;

                var record = UniteBehaviourCatalog.Create(request, clock.GetUtcNow());
                return await store.AddAsync(record, ct) switch
                {
                    UniteBehaviourWrite.Ok => Results.Created($"/api/global/behaviours/{record.Id}", Project(record, data, dynamicSkills)),
                    UniteBehaviourWrite.Conflict => Results.Problem($"A behaviour with the id '{record.Id}' already exists.", statusCode: StatusCodes.Status409Conflict),
                    _ => Unavailable(),
                };
            })
            .WithName("CreateGlobalBehaviour")
            .RequireSameOrigin()
            .ProducesValidationProblem();

        behaviours.MapPut("/{id}", async (string id, UniteBehaviourEditRequest request, IValidator<UniteBehaviourEditRequest> validator,
                GlobalDataStore data, UniteBehaviourStore store, TimeProvider clock, IWebHostEnvironment env, CancellationToken ct) =>
            {
                // The route names the behaviour; an id in the body cannot redirect the edit to another one.
                request.Id = id;
                var validation = await validator.ValidateAsync(request, ct);
                if (!validation.IsValid)
                    return Results.ValidationProblem(validation.ToDictionary());

                var (found, current, etag) = await store.GetAsync(id, ct);
                if (found == UniteBehaviourWrite.Missing)
                    return Results.Problem($"There is no behaviour '{id}'.", statusCode: StatusCodes.Status404NotFound);
                if (current is null)
                    return Unavailable();

                var dynamicSkills = await LoadDynamicSkillsAsync(store, ct);
                if (request.Skill != current.Skill && SkillMismatch(request.Skill, BodyType(current.Creature, data, env), dynamicSkills) is { } mismatch)
                    return mismatch;

                var (edited, problem) = UniteBehaviourCatalog.Edit(current, request, clock.GetUtcNow());
                if (edited is null)
                    return Results.Problem(problem, statusCode: StatusCodes.Status409Conflict);

                return await store.ReplaceAsync(edited, etag, ct) switch
                {
                    UniteBehaviourWrite.Ok => Results.Ok(Project(edited, data, dynamicSkills)),
                    UniteBehaviourWrite.Conflict => Results.Problem($"{current.Title} changed while you were editing it. Reload and try again.", statusCode: StatusCodes.Status409Conflict),
                    UniteBehaviourWrite.Missing => Results.Problem($"There is no behaviour '{id}'.", statusCode: StatusCodes.Status404NotFound),
                    _ => Unavailable(),
                };
            })
            .WithName("UpdateGlobalBehaviour")
            .RequireSameOrigin()
            .ProducesValidationProblem();

        // Remove (Step 2 Edit drawer; owner, 2026-12-05): a behaviour that was never trained is deleted, one with runs or
        // versions is retired (hidden, history and published brains kept). See UniteBehaviourCatalog.Removal.
        behaviours.MapDelete("/{id}", async (string id, UniteBehaviourStore store, GcpTrainingService cloud,
                BehaviourLaptopTrainer laptop, TimeProvider clock, CancellationToken ct) =>
            {
                var (found, current, etag) = await store.GetAsync(id, ct);
                if (found == UniteBehaviourWrite.Missing)
                    return Results.Problem($"There is no behaviour '{id}'.", statusCode: StatusCodes.Status404NotFound);
                if (current is null)
                    return Unavailable();

                var stored = await store.ListSessionsAsync(id, ct);
                var candidates = await store.ListCandidatesAsync(id, ct);
                var versions = await store.ListVersionsAsync(id, ct);
                if (stored is null || candidates is null || versions is null)
                    return Unavailable();

                var sessions = await RefreshAsync(stored, store, cloud, laptop, clock, ct);
                var (delete, problem) = UniteBehaviourCatalog.Removal(current,
                    hasHistory: sessions.Count + candidates.Count + versions.Count > 0,
                    training: sessions.Any(s => s.State == SessionStates.Running));
                if (problem is not null)
                    return Results.Problem(problem, statusCode: StatusCodes.Status409Conflict);

                var write = delete
                    ? await store.DeleteAsync(id, etag, ct)
                    : await store.ReplaceAsync(current with { Retired = true, UpdatedAt = clock.GetUtcNow() }, etag, ct);
                return write switch
                {
                    UniteBehaviourWrite.Ok => Results.NoContent(),
                    UniteBehaviourWrite.Conflict => Results.Problem($"{current.Title} changed while you were removing it. Reload and try again.", statusCode: StatusCodes.Status409Conflict),
                    UniteBehaviourWrite.Missing => Results.Problem($"There is no behaviour '{id}'.", statusCode: StatusCodes.Status404NotFound),
                    _ => Unavailable(),
                };
            })
            .WithName("RemoveGlobalBehaviour")
            .RequireSameOrigin();

        // ── AI skill generation (Step 2 / Step 3): turn a plain-English behaviour into a validated reward plug-in ──
        behaviours.MapPost("/{id}/generate-skill", async (string id, GenerateSkillRequest request, GlobalDataStore data,
                UniteBehaviourStore store, BehaviourSkillGenerator generator, GcpTrainingService cloud,
                BehaviourLaptopTrainer laptop, TimeProvider clock, IWebHostEnvironment env, CancellationToken ct) =>
            {
                var (found, record, _) = await store.GetAsync(id, ct);
                if (found == UniteBehaviourWrite.Missing)
                    return Results.Problem($"There is no behaviour '{id}'.", statusCode: StatusCodes.Status404NotFound);
                if (record is null)
                    return Unavailable();
                if (!BehaviourSkills.NeedsCode(record.Skill))
                    return Results.Problem($"'{record.Skill}' is a built-in catalog skill and cannot be overwritten by AI.", statusCode: StatusCodes.Status409Conflict);

                var sessions = await RefreshAsync(await store.ListSessionsAsync(id, ct) ?? [], store, cloud, laptop, clock, ct);
                if (sessions.Any(s => s.State == SessionStates.Running))
                    return Results.Problem("Stop the running training session before regenerating this behaviour's reward.", statusCode: StatusCodes.Status409Conflict);

                var (_, existingSkill) = await store.GetSkillAsync(record.Skill, ct);
                var bodyType = BodyType(record.Creature, data, env);
                var (generated, message) = await generator.GenerateAsync(
                    record, existingSkill, bodyType, request?.Feedback,
                    request?.TelemetrySummary, request?.KeyframeDataUrl, ct);
                if (generated is null)
                {
                    return Results.Ok(new GenerateSkillResponse
                    {
                        Ok = false,
                        Message = message ?? "Could not generate the reward.",
                    });
                }

                var write = await store.SaveSkillAsync(generated, ct);
                if (write != UniteBehaviourWrite.Ok)
                    return Unavailable();

                var skillDto = generated.ToSkillDto();
                return Results.Ok(new GenerateSkillResponse
                {
                    Ok = true,
                    Message = message,
                    Skill = generated.ToSummaryDto(),
                    Behaviour = Project(record, data, [skillDto]),
                });
            })
            .WithName("GenerateBehaviourSkill")
            .RequireSameOrigin()
            .RequireRateLimiting(RateLimits.AiRewrite);

        // ── Training (slice 3): one session per run of the trainer; running sessions are re-checked on every read ──

        behaviours.MapGet("/{id}", async (string id, GlobalDataStore data, UniteBehaviourStore store,
                GcpTrainingService cloud, BehaviourLaptopTrainer laptop, BehaviourPublisher publisher,
                BehaviourSkillGenerator generator, LocalTrainingService local, TimeProvider clock, IWebHostEnvironment env,
                CancellationToken ct) =>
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
                candidates = await IngestAsync(record, sessions, candidates, store, cloud, laptop, clock, env, ct);
                var newest = sessions.MaxBy(s => s.StartedAt);
                var resume = newest is null ? null : BehaviourTrainingPlan.ContinueSource(sessions, newest.Target);
                var versions = await store.ListVersionsAsync(id, ct) ?? [];
                var basis = record.BasedOnVersion is { } basedOn ? versions.FirstOrDefault(v => v.Version == basedOn) : null;
                var bodyType = BodyType(record.Creature, data, env);
                var brains = await SeedBrainsAsync(record, candidates, sessions, store, data, env, bodyType, ct);
                var startFrom = new[] { TrainingTargets.Cloud, TrainingTargets.Laptop }
                    .Select(t => BehaviourTrainingPlan.Seed(record, t, basis, brains, cloud.BucketRoot, laptop.HasLatestCheckpoint, bodyType))
                    .OfType<BehaviourSeedDto>()
                    .ToList();
                return Results.Ok(new UniteBehaviourDetailDto
                {
                    Behaviour = Project(record, data, dynamicSkills),
                    Sessions = [.. sessions.OrderByDescending(s => s.StartedAt).Select(s => s.ToDto())],
                    Candidates = candidates,
                    Versions = versions,
                    CanComplete = publisher.IsAvailable,
                    LaptopAvailable = laptop.IsAvailable,
                    LaptopGpu = laptop.UsesGpu(record.Skill, dynamicSkills),
                    CloudMode = cloud.Mode,
                    CloudProblem = local.RepoRoot is { } repoRoot
                        ? UncommittedCreatureProblem(repoRoot, record.Creature.Length > 0 ? record.Creature : UniteBehaviourCatalog.R1)
                        : null,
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
                GlobalDataStore data, IWebHostEnvironment env, CancellationToken ct) =>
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

                // Cloud VMs clone the git repo: refuse to launch a Spot VM if a newly imported creature has uncommitted files locally.
                if (request.Target == TrainingTargets.Cloud && !request.Dry && local.RepoRoot is { } repoRoot)
                {
                    var creatureId = record.Creature.Length > 0 ? record.Creature : UniteBehaviourCatalog.R1;
                    if (UncommittedCreatureProblem(repoRoot, creatureId) is { } dirty)
                        return Results.Problem(dirty, statusCode: StatusCodes.Status409Conflict);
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
                        return Results.Problem($"v{basedOn} was trained on {TrainingTargets.Label(basis.Target)}; improve it there, where its checkpoint is.",
                            statusCode: StatusCodes.Status409Conflict);
                    }
                }

                BehaviourSeedDto? seed = null;
                if (from is null && !request.Scratch)
                {
                    var bodyType = BodyType(record.Creature, data, env);
                    var brains = await SeedBrainsAsync(record, await store.ListCandidatesAsync(id, ct) ?? [], sessions, store, data, env, bodyType, ct);
                    seed = BehaviourTrainingPlan.Seed(record, request.Target, basis, brains, cloud.BucketRoot, laptop.HasLatestCheckpoint, bodyType);
                }

                // A Continue keeps its checkpoint's schedule and curriculum (unite_train.py takes the iterations from the checkpoint).
                var quick = request.Quick && from is null;
                var fullCurriculum = from?.StartedFrom is not null;
                TrainActionResponse launched;
                string? checkpoint = null;
                int planned;
                if (request.Target == TrainingTargets.Cloud)
                {
                    var job = BehaviourTrainingPlan.CloudJob(record, from?.Checkpoint, request.Hours, seed?.Checkpoint, quick, fullCurriculum, generatedSkill);
                    planned = TrainingSchedule.PlannedIterations(false, quick);
                    launched = await cloud.LaunchBehaviourAsync(job, request.Dry, ct);
                    if (launched is { Ok: true, RunId: { } run })
                        checkpoint = BehaviourTrainingPlan.CloudCheckpoint(cloud.BucketRoot, run);
                }
                else
                {
                    planned = TrainingSchedule.PlannedIterations(laptop.UsesGpu(record.Skill, dynamicSkills), quick);
                    launched = laptop.Start(record, BehaviourTrainingPlan.RunId(record.Id, now), from, request.Dry, seed?.Checkpoint, quick, fullCurriculum, generatedSkill, request.Pipeline);
                    if (launched is { Ok: true, RunId: { } run })
                        checkpoint = $"{BehaviourTrainingPlan.LaptopRunFolder(run)}/checkpoint.pt";
                }

                if (from is not null)
                    planned = from.PlannedIterations ?? BehaviourProgress.PlannedIterations(from.Target == TrainingTargets.Laptop
                        ? laptop.ReadRunFile(from.RunId, "launch.txt") : null) ?? planned;
                var startedFrom = from?.StartedFrom ?? (seed is null ? null : seed.Version is { } v ? $"v{v}" : seed.RunId);
                if (launched.Ok)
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
                BehaviourLaptopTrainer laptop, TimeProvider clock, CancellationToken ct) =>
            {
                var stored = await store.ListSessionsAsync(id, ct);
                if (stored is null)
                    return Unavailable();

                var sessions = await RefreshAsync(stored, store, cloud, laptop, clock, ct);
                if (sessions.FirstOrDefault(s => s.State == SessionStates.Running) is not { } running)
                    return Results.Problem("Nothing is training for this behaviour.", statusCode: StatusCodes.Status409Conflict);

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

        // ── Mark Complete and Improve (slice 6) ──

        behaviours.MapPost("/{id}/complete", async (string id, BehaviourCompleteRequest request, UniteBehaviourStore store,
                BehaviourPublisher publisher, TimeProvider clock, CancellationToken ct) =>
            {
                var (found, record, etag) = await store.GetAsync(id, ct);
                if (found == UniteBehaviourWrite.Missing)
                    return Results.Problem($"There is no behaviour '{id}'.", statusCode: StatusCodes.Status404NotFound);
                if (record is null)
                    return Unavailable();

                var candidate = (await store.ListCandidatesAsync(id, ct))?.FirstOrDefault(c => c.PolicySha256 == request.PolicySha256);
                if (BehaviourVersioning.CompleteProblem(record, candidate) is { } problem)
                    return Results.Problem(problem, statusCode: StatusCodes.Status409Conflict);
                if (!publisher.IsAvailable)
                    return Results.Problem("Mark Complete runs on the PC (this app on localhost): it publishes to the shared brain store, and brains.json is committed from there.",
                        statusCode: StatusCodes.Status409Conflict);

                var versions = await store.ListVersionsAsync(id, ct) ?? [];
                var next = BehaviourVersioning.NextVersion(record);
                var published = await publisher.PublishAsync(record, candidate!, next, versions.FirstOrDefault(), ct);
                if (!published.Ok)
                    return Results.Ok(new TrainActionResponse { Ok = false, Mode = "complete", Output = published.Output });

                var now = clock.GetUtcNow();
                var version = BehaviourVersioning.Freeze(record, candidate!, now, published.ReportPath);
                if (await store.AddVersionAsync(id, version, ct) != UniteBehaviourWrite.Ok)
                {
                    return Results.Problem($"The brain is in the shared store, but v{next} could not be recorded (it may exist already). Reload and check the versions.",
                        statusCode: StatusCodes.Status409Conflict);
                }

                var saved = await store.ReplaceAsync(BehaviourVersioning.Completed(record, version, now), etag, ct);
                return Results.Ok(new TrainActionResponse
                {
                    Ok = true,
                    Mode = "complete",
                    RunId = candidate!.RunId,
                    Output = $"{record.Title} v{next} is Complete: {version.BrainName} ({candidate.PolicySha256[..12]}) is in the shared brain store." +
                             (saved == UniteBehaviourWrite.Ok ? "" : "\nWARNING: the version is recorded but the behaviour's status could not be updated; reload.") +
                             "\n\n" + published.Output,
                });
            })
            .WithName("CompleteGlobalBehaviour")
            .RequireSameOrigin();

        behaviours.MapPost("/{id}/improve", async (string id, BehaviourImproveRequest request, UniteBehaviourStore store,
                TimeProvider clock, CancellationToken ct) =>
            {
                var (found, record, etag) = await store.GetAsync(id, ct);
                if (found == UniteBehaviourWrite.Missing)
                    return Results.Problem($"There is no behaviour '{id}'.", statusCode: StatusCodes.Status404NotFound);
                if (record is null)
                    return Unavailable();

                var (improved, problem) = BehaviourVersioning.Improve(record, request.Requirements, clock.GetUtcNow());
                if (improved is null)
                    return Results.Problem(problem, statusCode: StatusCodes.Status409Conflict);

                return await store.ReplaceAsync(improved, etag, ct) switch
                {
                    UniteBehaviourWrite.Ok => Results.Ok(new TrainActionResponse
                    {
                        Ok = true,
                        Mode = "improve",
                        Output = $"{record.Title} is In progress again for v{BehaviourVersioning.NextVersion(improved)}. Training starts from v{record.LatestVersion}, which stays exportable until the new version is Complete.",
                    }),
                    UniteBehaviourWrite.Conflict => Results.Problem($"{record.Title} changed meanwhile. Reload and try again.", statusCode: StatusCodes.Status409Conflict),
                    _ => Unavailable(),
                };
            })
            .WithName("ImproveGlobalBehaviour")
            .RequireSameOrigin();

        // ── Watch (slice 5): a candidate's brain for the live player, straight from its run (or shared brain store fallback) ──
        behaviours.MapGet("/{id}/candidates/{sha}/{kind}", async (string id, string sha, string kind, UniteBehaviourStore store,
                GcpTrainingService cloud, BehaviourLaptopTrainer laptop, UniteBrainStore brains, CancellationToken ct) =>
            {
                if (kind is not ("onnx" or "sidecar") || sha.Length != 64 || !sha.All(char.IsAsciiHexDigitLower))
                    return Results.NotFound();
                if ((await store.ListCandidatesAsync(id, ct))?.FirstOrDefault(c => c.PolicySha256 == sha) is not { } candidate)
                    return Results.NotFound();

                var file = kind == "onnx" ? "policy.onnx" : "policy.json";
                var bytes = candidate.Target == TrainingTargets.Cloud
                    ? await cloud.ReadRunBytesAsync(candidate.RunId, file, ct)
                    : laptop.ReadRunBytes(candidate.RunId, file);
                if (bytes is null)
                {
                    // Best effort: a host without brain-store access (403, no credential) falls through to the
                    // "watch it from the laptop" answer below instead of a 500.
                    try
                    {
                        var (_, record, _) = await store.GetAsync(id, ct);
                        var creature = record is { Creature.Length: > 0 } ? record.Creature : UniteBehaviourCatalog.R1;
                        bytes = await brains.GetAsync($"{creature}/{sha}/{file}", ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        bytes = null;
                    }
                }
                if (bytes is null)
                {
                    return Results.Problem(candidate.Target == TrainingTargets.Laptop
                        ? "This result is on the laptop: watch it from the app running there."
                        : "The result's files could not be read from the bucket.", statusCode: StatusCodes.Status404NotFound);
                }

                // The same guarantee as the store: the bytes the player runs are the brain that was checked.
                if (kind == "onnx" && !UniteBrainStore.HashMatches(bytes, sha))
                    return Results.Problem("The brain file does not match its hash.", statusCode: StatusCodes.Status409Conflict);
                return kind == "onnx"
                    ? Results.File(bytes, "application/octet-stream")
                    : Results.Bytes(bytes, "application/json");
            })
            .WithName("GetGlobalBehaviourCandidateFile");

        // Training progress (one grid for every behaviour run): the newest runs, refreshed like the drawer does, each with
        // its train_log.csv read where it is (laptop folder or bucket). Logs are read in parallel; an unreadable one
        // leaves that row without numbers.
        app.MapGet("/api/global/training/progress", async (UniteBehaviourStore store, GcpTrainingService cloud,
                BehaviourLaptopTrainer laptop, TimeProvider clock, CancellationToken ct) =>
            {
                // Without the table the page still answers (no runs, and why), like Results: Progress is a read-only view.
                var records = await store.ListAsync(ct);
                if (records is null)
                {
                    return Results.Ok(new BehaviourProgressDto
                    {
                        Generated = clock.GetUtcNow(),
                        Note = "The behaviour table cannot be reached right now, so no runs can be listed. Try again in a minute.",
                    });
                }

                var runs = new List<(UniteBehaviourRecord Behaviour, UniteBehaviourSession Session)>();
                foreach (var record in records.Where(r => !r.Retired))
                {
                    var stored = await store.ListSessionsAsync(record.Id, ct) ?? [];
                    runs.AddRange((await RefreshAsync(stored, store, cloud, laptop, clock, ct)).Select(s => (record, s)));
                }

                var newest = runs.OrderByDescending(r => r.Session.StartedAt).Take(MaxProgressRows).ToList();
                var logs = await Task.WhenAll(newest.Select(r => r.Session.Target == TrainingTargets.Cloud
                    ? cloud.ReadRunFileAsync(r.Session.RunId, "train_log.csv", ct)
                    : Task.FromResult(laptop.ReadRunFile(r.Session.RunId, "train_log.csv"))));

                // a laptop run's launch.txt holds its own --iters (GPU 102, CPU 3910); a cloud run uses the default schedule
                var rows = newest.Select((r, i) => BehaviourProgress.Build(r.Behaviour, r.Session, logs[i],
                    r.Session.Target == TrainingTargets.Cloud ? null : laptop.ReadRunFile(r.Session.RunId, "launch.txt"))).ToList();
                return Results.Ok(new BehaviourProgressDto
                {
                    Generated = clock.GetUtcNow(),
                    Runs = rows,
                    Note = (laptop.IsAvailable, cloud.Mode) switch
                    {
                        (false, _) when rows.Any(r => r.Target == TrainingTargets.Laptop) =>
                            "Laptop runs show numbers only when this app runs on the laptop (localhost).",
                        (_, "unconfigured") when rows.Any(r => r.Target == TrainingTargets.Cloud) =>
                            "Google Cloud is not configured on this host, so cloud runs show no numbers.",
                        _ => null,
                    },
                });
            })
            .WithTags("Global")
            .WithName("GetGlobalTrainingProgress")
            .RequireAuthorization();

        // One record of training: a run started from the command line (unite_pipeline.py, gcp_queue.py) records itself
        // here, so Step 4 lists it while it trains. Loopback only (this PC, no sign-in there); 404 for anyone else.
        app.MapPost("/api/global/training/runs", async (TrainingRunRegisterRequest request, IValidator<TrainingRunRegisterRequest> validator,
                TrainingRunRegistry registry, CancellationToken ct) =>
            {
                var validation = await validator.ValidateAsync(request, ct);
                if (!validation.IsValid)
                    return Results.ValidationProblem(validation.ToDictionary());

                var (result, problem) = await registry.RegisterAsync(request, ct);
                if (problem is not null)
                    return Results.Problem(problem, statusCode: StatusCodes.Status404NotFound);
                return result is null ? Unavailable() : Results.Ok(result);
            })
            .WithTags("Global")
            .WithName("RegisterGlobalTrainingRun")
            .RequireAuthorization()
            .RequireLoopback()
            .RequireSameOrigin()
            .ProducesValidationProblem();

        // Adopt: every UNITE run on this PC without a session gets one (laptop run folders, cloud runs launched with
        // gcp_queue.py), so runs trained before registration existed show on Steps 4 and 5. Idempotent.
        app.MapPost("/api/global/training/adopt", async (TrainingRunRegistry registry, CancellationToken ct) =>
                await registry.AdoptAsync(ct) is { } result ? Results.Ok(result) : Unavailable())
            .WithTags("Global")
            .WithName("AdoptGlobalTrainingRuns")
            .RequireAuthorization()
            .RequireLoopback()
            .RequireSameOrigin();

        // Results (Step 5 · View finished behaviour; Step 6 · Export lists its Complete rows): every finished brain across the behaviours, newest first. Sessions are re-checked and finished
        // runs ingested as on the drawer's read, so a run that finished since shows up here without opening Train.
        app.MapGet("/api/global/results", async (UniteBehaviourStore store, GcpTrainingService cloud, BehaviourLaptopTrainer laptop,
                BehaviourPublisher publisher, BrainRepoExporter exporter, TimeProvider clock, IWebHostEnvironment env,
                GlobalDataStore data, CancellationToken ct) =>
            {
                var dto = new BehaviourResultsDto
                {
                    Generated = clock.GetUtcNow(),
                    CurrentUniteVersion = data.LoadUnite().Contract.Label,
                    CanComplete = publisher.IsAvailable,
                    CanExport = exporter.IsAvailable,
                    Targets = [.. exporter.Targets.Select(t => new BrainExportTargetDto
                    {
                        Repo = t.Repo, Folder = t.Folder, HasAcceptScript = !string.IsNullOrEmpty(t.AcceptScript),
                        EngineTestCreatures = string.IsNullOrEmpty(t.AcceptScript) ? [] : t.AcceptCreatures?.ToList(),
                    })],
                };
                var records = await store.ListAsync(ct);
                if (records is null)
                {
                    dto.Note = "The behaviour table cannot be reached right now, so no results can be listed. Try again in a minute.";
                    return Results.Ok(dto);
                }

                var index = exporter.ReadIndex();
                var found = new List<(BehaviourResultDto Row, UniteBehaviourSession? Session)>();
                foreach (var record in records.Where(r => !r.Retired))
                {
                    var sessions = await RefreshAsync(await store.ListSessionsAsync(record.Id, ct) ?? [], store, cloud, laptop, clock, ct);
                    var candidates = await IngestAsync(record, sessions, await store.ListCandidatesAsync(record.Id, ct) ?? [],
                        store, cloud, laptop, clock, env, ct);
                    var versions = await store.ListVersionsAsync(record.Id, ct) ?? [];
                    found.AddRange(BehaviourResults.Rows(record, sessions, candidates, versions, index.Select(b => b.Name), index.Select(b => b.PolicySha256)));
                }

                var newest = found.OrderByDescending(r => r.Row.FinishedAt).Take(MaxResultRows).ToList();
                var logs = await Task.WhenAll(newest.Select(r => r.Row.Result.Target == TrainingTargets.Cloud
                    ? cloud.ReadRunFileAsync(r.Row.Result.RunId, "train_log.csv", ct)
                    : Task.FromResult(laptop.ReadRunFile(r.Row.Result.RunId, "train_log.csv"))));
                var evals = await Task.WhenAll(newest.Select(r => r.Row.Result.Target == TrainingTargets.Cloud
                    ? cloud.ReadRunFileAsync(r.Row.Result.RunId, "eval.json", ct)
                    : Task.FromResult(laptop.ReadRunFile(r.Row.Result.RunId, "eval.json"))));
                for (var i = 0; i < newest.Count; i++)
                {
                    BehaviourResults.AddTraining(newest[i].Row, newest[i].Session, logs[i]);
                    BehaviourResults.AddAccuracy(newest[i].Row, evals[i]);
                }

                dto.Results = [.. newest.Select(r => r.Row)];
                if (logs.Any(l => l is null) && dto.Results.Count > 0)
                    dto.Note = "Some runs show no curve: their log is on the laptop (seen from Azure) or in a bucket this host cannot read.";
                return Results.Ok(dto);
            })
            .WithTags("Global")
            .WithName("GetGlobalResults")
            .RequireAuthorization();

        // Export to repo (Step 6): a brain from the shared brain store into a UNITE consumer repo beside this one, with
        // UNITE's own brains.py fetch (hash and sidecar re-checked). The repo is a name from BrainExportTargets, never a path.
        app.MapPost("/api/global/brains/{name}/export-to-repo", async (string name, BrainExportRequest request,
                BrainRepoExporter exporter, CancellationToken ct) =>
            {
                var targets = exporter.Targets;
                if (BrainExportTargets.Find(request.Repo, targets) is not { } target)
                {
                    return Results.Problem(
                        $"'{request.Repo}' is not a repo Export to repo can write to. Choose one of: {string.Join(", ", targets.Select(t => t.Repo))}.",
                        statusCode: StatusCodes.Status400BadRequest);
                }

                var index = exporter.ReadIndex();
                if (BrainStoreIndex.ExportProblem(index, name) is { } problem)
                    return Results.Problem(problem, statusCode: StatusCodes.Status409Conflict);
                if (!exporter.IsAvailable)
                    return Results.Problem(BrainRepoExporter.NotOnPc, statusCode: StatusCodes.Status409Conflict);

                var brain = BrainStoreIndex.Find(index, name)!;
                return Results.Ok(await exporter.ExportAsync(brain, target, request.AdoptCreature, request.RunAccept, request.IncludeUe5Presets, ct));
            })
            .WithTags("Global")
            .WithName("ExportGlobalBrainToRepo")
            .RequireAuthorization()
            .RequireSameOrigin();

        // The last acceptance check of a brain for one app (Step 6): accept_app.py's verdict, and its filmed rollout. PC only;
        // the brain and repo are looked up in the store index and the target list, never used as paths. No check yet is
        // 204, not 404: picking a repo on Step 6 asks every time, and that is not an error.
        app.MapGet("/api/global/brains/{name}/acceptance", (string name, string? repo, BrainRepoExporter exporter) =>
                exporter.ReadAcceptance(name, repo ?? "") is { } verdict ? Results.Ok(verdict) : Results.NoContent())
            .WithTags("Global")
            .WithName("GetGlobalBrainAcceptance")
            .RequireAuthorization();

        // Re-check every brain (Step 5): grade the stored brains again when the pass rules changed (recheck_brains.py, PC only).
        app.MapGet("/api/global/recheck", (BrainRechecker rechecker) => Results.Ok(rechecker.Read()))
            .WithTags("Global")
            .WithName("GetGlobalBrainRecheck")
            .RequireAuthorization();

        app.MapPost("/api/global/recheck", (BrainRechecker rechecker) => Results.Ok(rechecker.Start()))
            .WithTags("Global")
            .WithName("StartGlobalBrainRecheck")
            .RequireAuthorization()
            .RequireSameOrigin();

        app.MapGet("/api/global/brains/{name}/acceptance/clip", (string name, string? repo, BrainRepoExporter exporter) =>
                exporter.AcceptanceClip(name, repo ?? "") is { } clip ? Results.File(clip, "image/gif") : Results.NotFound())
            .WithTags("Global")
            .WithName("GetGlobalBrainAcceptanceClip")
            .RequireAuthorization();

        return app;
    }

    /// <summary>The Results page shows this many of the newest finished brains (each one is a log read).</summary>
    private const int MaxResultRows = 40;

    /// <summary>The progress grid shows this many of the newest runs (each one is a log read).</summary>
    private const int MaxProgressRows = 30;

    /// <summary>
    /// Re-checks every running session (bucket and VM list, or the laptop run folder) and saves the ones that moved.
    /// A probe that cannot answer (GCP unconfigured, the laptop's run seen from Azure) leaves the session as it was.
    /// </summary>
    private static async Task<List<UniteBehaviourSession>> RefreshAsync(List<UniteBehaviourSession> sessions,
        UniteBehaviourStore store, GcpTrainingService cloud, BehaviourLaptopTrainer laptop, TimeProvider clock, CancellationToken ct)
    {
        var result = new List<UniteBehaviourSession>(sessions.Count);
        foreach (var session in sessions)
        {
            // A stopped laptop run is re-read too (only files): exported by hand (unite_train.py --export-from), it finishes.
            var stoppedOnLaptop = session.Target == TrainingTargets.Laptop && session.State is SessionStates.Stopped or SessionStates.Failed;
            if (session.State != SessionStates.Running && !stoppedOnLaptop)
            {
                result.Add(session);
                continue;
            }

            var probe = session.Target == TrainingTargets.Cloud
                ? await cloud.ProbeRunAsync(session.RunId, ct)
                : laptop.Probe(session);
            // A changed note counts too: "Train until it passes" reports each round in it while the state stays Running.
            if (probe is null || (probe.State == session.State && probe.HasCheckpoint == session.HasCheckpoint
                    && (probe.Note is null || probe.Note == session.Note)))
            {
                result.Add(session);
                continue;
            }

            var moved = session with
            {
                State = probe.State,
                HasCheckpoint = probe.HasCheckpoint,
                Note = probe.Note,
                EndedAt = probe.State == SessionStates.Running ? null : probe.At ?? clock.GetUtcNow(),
            };
            await store.SaveSessionAsync(moved, ct);
            result.Add(moved);
        }

        return result;
    }

    /// <summary>
    /// Turns every finished session without a candidate into one (slice 4): reads the run's sidecar, card and
    /// 10-environment results where the run is (bucket or laptop folder) and checks them against the contract of the
    /// behaviour's own creature (<c>creatures/&lt;creature&gt;/contract.json</c>).
    /// A run whose files cannot be read yet (GCP unconfigured here, the laptop seen from Azure) is tried again next read.
    /// </summary>
    private static async Task<List<BehaviourCandidateDto>> IngestAsync(UniteBehaviourRecord record, List<UniteBehaviourSession> sessions,
        List<BehaviourCandidateDto> candidates, UniteBehaviourStore store, GcpTrainingService cloud, BehaviourLaptopTrainer laptop,
        TimeProvider clock, IWebHostEnvironment env, CancellationToken ct)
    {
        // New finished runs, plus the laptop runs already ingested: their files are on this disk, so a brain evaluated again
        // (unite_eval.py --stamp-card, a changed pass rule) shows its verdict now, not the one stored when it finished
        // (2026-12-05: a worm brain that never moved stayed "10/10" and Step 3 kept offering it as the best to start from).
        var pending = sessions.Where(s => s.State == SessionStates.Finished
            && (candidates.All(c => c.RunId != s.RunId) || (s.Target == TrainingTargets.Laptop && laptop.IsAvailable))).ToList();
        if (pending.Count == 0)
            return candidates;

        var root = GlobalUniteGalleryEndpoints.CreaturesRoot(env.ContentRootPath);
        var creature = record.Creature.Length > 0 ? record.Creature : UniteBehaviourCatalog.R1;
        var contractPath = root is null || !BehaviourIds.IsValid(creature) ? null : Path.Combine(root, creature, "contract.json");
        var envelopePath = root is null ? null : Path.Combine(Path.GetDirectoryName(root.TrimEnd('/', '\\'))!, "training-envelope.json");
        var envelopeVersion = CandidateEvaluator.ReadEnvelopeVersion(
            envelopePath is not null && File.Exists(envelopePath) ? await File.ReadAllTextAsync(envelopePath, ct) : null);
        if (CandidateEvaluator.ReadContract(contractPath is not null && File.Exists(contractPath) ? await File.ReadAllTextAsync(contractPath, ct) : null,
                envelopeVersion) is not { } contract)
            return candidates;

        var result = new List<BehaviourCandidateDto>(candidates);
        foreach (var session in pending)
        {
            async Task<string?> Read(string file) => session.Target == TrainingTargets.Cloud
                ? await cloud.ReadRunFileAsync(session.RunId, file, ct)
                : laptop.ReadRunFile(session.RunId, file);

            var candidate = CandidateEvaluator.Evaluate(session, session.EndedAt ?? clock.GetUtcNow(),
                await Read("policy.json"), await Read("policy.training.json"), await Read("eval.json"), contract, creature);
            if (candidate is null)
                continue;

            var known = result.FindIndex(c => c.RunId == session.RunId);
            if (known >= 0)
            {
                // Same brain, same verdict: nothing to write. A different brain in the folder is not this candidate.
                if (result[known].PolicySha256 != candidate.PolicySha256 || CandidateEvaluator.SameVerdict(result[known], candidate))
                    continue;
                candidate.ProducedAt = result[known].ProducedAt;
                result[known] = candidate;
            }
            else
            {
                result.Add(candidate);
            }

            await store.SaveCandidateAsync(record.Id, candidate, ct);
        }

        return [.. result.OrderByDescending(c => c.ProducedAt)];
    }

    /// <summary>
    /// The finished brains a new run of <paramref name="record"/> could start from: its own candidates, those of every
    /// other behaviour of the same model, and (when <paramref name="bodyType"/> is a shared archetype) those of other
    /// models sharing the same UNITE archetype socket.
    /// </summary>
    private static async Task<List<BehaviourTrainingPlan.SeedBrain>> SeedBrainsAsync(UniteBehaviourRecord record,
        List<BehaviourCandidateDto> ownCandidates, List<UniteBehaviourSession> ownSessions, UniteBehaviourStore store,
        GlobalDataStore data, IWebHostEnvironment env, string? bodyType, CancellationToken ct)
    {
        var brains = ownCandidates.Select(c => new BehaviourTrainingPlan.SeedBrain(record, c, ownSessions.FirstOrDefault(s => s.RunId == c.RunId), bodyType)).ToList();
        var creature = record.Creature.Length > 0 ? record.Creature : UniteBehaviourCatalog.R1;
        var allowArchetype = !string.IsNullOrEmpty(bodyType) && !string.Equals(bodyType, "free", StringComparison.OrdinalIgnoreCase);
        foreach (var other in await store.ListAsync(ct) ?? [])
        {
            if (other.Id == record.Id || other.Retired)
                continue;
            var otherCreature = other.Creature.Length > 0 ? other.Creature : UniteBehaviourCatalog.R1;
            var otherType = otherCreature == creature ? bodyType : BodyType(otherCreature, data, env);
            if (otherCreature != creature && (!allowArchetype || !string.Equals(otherType, bodyType, StringComparison.OrdinalIgnoreCase)))
                continue;
            var candidates = await store.ListCandidatesAsync(other.Id, ct) ?? [];
            if (candidates.Count == 0)
                continue;
            var sessions = await store.ListSessionsAsync(other.Id, ct) ?? [];
            brains.AddRange(candidates.Select(c => new BehaviourTrainingPlan.SeedBrain(other, c, sessions.FirstOrDefault(s => s.RunId == c.RunId), otherType)));
        }

        return brains;
    }

    private static string SeedLabel(BehaviourSeedDto seed) =>
        (seed.Version is { } v ? $"v{v} ({seed.RunId})" : seed.RunId) + $" ({seed.BehaviourTitle}, {seed.Skill}" +
        (seed.CornersHeld is { } held && seed.Corners is { } of ? $", {held}/{of} environments)" : ")");

    /// <summary>A creature UNITE knows: the R1, one in the catalogue (unite.json), or one with a contract.json in the creatures folder.</summary>
    /// <summary>
    /// A model's body type (its contract.json <c>kind</c>: humanoid, quadruped, worm), from the crawl's catalogue or
    /// the creatures folder; null when neither knows it.
    /// </summary>
    private static string? BodyType(string creature, GlobalDataStore data, IWebHostEnvironment env)
    {
        var id = string.IsNullOrEmpty(creature) ? UniteBehaviourCatalog.R1 : creature;
        if (data.LoadUnite().Creatures.FirstOrDefault(c => c.Id == id) is { Kind.Length: > 0 } known)
            return known.Kind;
        if (!BehaviourIds.IsValid(id) || GlobalUniteGalleryEndpoints.CreaturesRoot(env.ContentRootPath) is not { } root)
            return null;
        var contract = Path.Combine(root, id, "contract.json");
        if (!File.Exists(contract))
            return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(contract));
            return doc.RootElement.TryGetProperty("kind", out var kind) && kind.ValueKind == System.Text.Json.JsonValueKind.String ? kind.GetString() : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static async Task<List<UniteSkillDto>> LoadDynamicSkillsAsync(UniteBehaviourStore store, CancellationToken ct) =>
        (await store.ListSkillsAsync(ct) ?? []).Select(s => s.ToSkillDto()).ToList();

    /// <summary>
    /// A 400 when a known skill does not suit the model's body type. A brand-new skill not yet in the catalog or
    /// generated store is allowed so it can be saved and then generated by AI.
    /// </summary>
    private static IResult? SkillMismatch(string skill, string? bodyType, IEnumerable<UniteSkillDto>? dynamicSkills = null) =>
        BehaviourSkills.NeedsCode(skill, dynamicSkills) || BehaviourSkills.Fits(skill, bodyType, dynamicSkills)
            ? null
            : Results.ValidationProblem(new Dictionary<string, string[]>
            {
                [nameof(UniteBehaviourEditRequest.Skill)] = [$"'{skill}' ({BehaviourSkills.Label(skill, dynamicSkills)}) is not a skill for a {bodyType}."],
            });

    private static bool IsKnownCreature(string creature, GlobalDataStore data, IWebHostEnvironment env)
    {
        if (creature == UniteBehaviourCatalog.R1 || data.LoadUnite().Creatures.Any(c => c.Id == creature))
            return true;
        return BehaviourIds.IsValid(creature)
            && GlobalUniteGalleryEndpoints.CreaturesRoot(env.ContentRootPath) is { } root
            && File.Exists(Path.Combine(root, creature, "contract.json"));
    }

    private static UniteBehaviourDto Project(UniteBehaviourRecord record, GlobalDataStore data, IEnumerable<UniteSkillDto>? dynamicSkills = null) =>
        UniteBehaviourCatalog.Project([record], data.LoadBrains().Skills, dynamicSkills).Single();

    private static IResult Unavailable() =>
        Results.Problem("The behaviour table cannot be reached right now, so nothing was saved. Try again in a minute.",
            statusCode: StatusCodes.Status503ServiceUnavailable);

    /// <summary>
    /// Refuses launching a Google Cloud VM when a newly imported/edited creature has uncommitted local changes in
    /// <c>docs/unite/creatures/&lt;id&gt;/</c> (cloud VMs clone git and would fail without those files).
    /// </summary>
    private static string? UncommittedCreatureProblem(string repoRoot, string creature)
    {
        if (!BehaviourIds.IsValid(creature))
            return null;
        var relPath = $"docs/unite/creatures/{creature}";
        if (!Directory.Exists(Path.Combine(repoRoot, "docs", "unite", "creatures", creature)))
            return null;
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("git")
            {
                WorkingDirectory = repoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("status");
            psi.ArgumentList.Add("--porcelain");
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(relPath);
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null)
                return null;
            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(5000);
            if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(output))
            {
                return $"Model '{creature}' has uncommitted local changes in {relPath}/. " +
                       "Commit and push it first before training on Google Cloud (cloud VMs clone the git repo), or train on This laptop instead.";
            }
        }
        catch (Exception)
        {
            // Best-effort preflight: never block cloud training if git is absent.
        }
        return null;
    }
}
