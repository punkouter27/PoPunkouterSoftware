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
    internal static WebApplication MapGlobalBehaviourEndpoints(this WebApplication app)
    {
        app.MapGet("/api/global/host", async (IWebHostEnvironment env, LocalTrainingService local,
                BehaviourLaptopTrainer laptop, GcpTrainingService cloud, BehaviourPublisher publisher,
                BrainRepoExporter exporter, BehaviourSkillGenerator generator, ModelImporter importer, TrainingWiper wiper,
                AiTriageService ai, UniteBehaviourStore store, CancellationToken ct) =>
            {
                var isLocal = env.IsDevelopment() && local.RepoRoot is not null;
                var preflight = isLocal
                    ? await BuildLocalPreflightAsync(local.RepoRoot!, laptop, ai, store, ct)
                    : [];
                return Results.Ok(new GlobalHostCapabilitiesDto
                {
                    IsLocalPc = isLocal,
                    EnvironmentLabel = isLocal ? "Local PC" : "Azure",
                    CanImportModels = importer.PrimitiveUnavailable is null,
                    ImportUnavailableReason = importer.PrimitiveUnavailable,
                    CanDeleteModels = wiper.ModelDeleteUnavailable is null,
                    DeleteModelsUnavailableReason = wiper.ModelDeleteUnavailable,
                    CanDeleteCloudModels = wiper.CloudModelDeleteUnavailable is null,
                    CloudModels = wiper.CloudModelIds(),
                    DeployedModels = wiper.DeployedModelIds(),
                    CanTrainLaptop = laptop.IsAvailable,
                    HasLaptopGpu = laptop.HasGpu,
                    IsArm64 = laptop.IsArm64,
                    LaptopTrainingNote = laptop.PlatformNote,
                    CanTrainCloud = cloud.Mode != "unconfigured",
                    CloudMode = cloud.Mode,
                    CanPublish = publisher.IsAvailable,
                    CanExportToRepos = exporter.IsAvailable,
                    CanGenerateSkills = generator.IsAvailable,
                    Preflight = preflight,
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
                // Seed only a table that was never seeded: one emptied by Delete behaviour or Delete ALL stays empty.
                if (records is { Count: 0 } && !await store.WasSeededAsync(ct))
                {
                    var seed = UniteBehaviourCatalog.Seed(crawl.Skills, clock.GetUtcNow());
                    saved = await store.AddMissingAsync(seed, ct);
                    if (saved)
                        await store.MarkSeededAsync(ct);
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
                GlobalDataStore data, UniteBehaviourStore store, UniteInventoryService inventory, TimeProvider clock, IWebHostEnvironment env, FactoryCheckRunner checks,
                CancellationToken ct) =>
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
                        [nameof(UniteBehaviourEditRequest.Creature)] = [$"'{creature}' is not a UNITE model. Pick one on UNITE Home."],
                    });
                }

                var dynamicSkills = await LoadDynamicSkillsAsync(store, ct);
                if (SkillMismatch(request.Skill, BodyType(creature, data, env), dynamicSkills) is { } mismatch)
                    return mismatch;

                var existingBehaviours = await store.ListAsync(ct);
                if (existingBehaviours is null)
                    return Unavailable();
                var creatureCount = existingBehaviours.Count(b =>
                    !b.Retired && string.Equals(UniteCreatures.OrDefault(b.Creature), creature, StringComparison.OrdinalIgnoreCase));
                if (creatureCount >= UniteLimits.MaxBehaviorsPerModel)
                {
                    return Results.Problem(
                        $"'{creature}' already has the maximum of {UniteLimits.MaxBehaviorsPerModel} behaviors. Delete one before adding another.",
                        statusCode: StatusCodes.Status409Conflict);
                }

                var record = UniteBehaviourCatalog.Create(request, clock.GetUtcNow());
                var added = await store.AddAsync(record, ct);
                if (added == UniteBehaviourWrite.Ok)
                {
                    inventory.Invalidate();
                    if (record.Queued)
                        checks.CheckSoon();
                }
                return added switch
                {
                    UniteBehaviourWrite.Ok => Results.Created($"/api/global/behaviours/{record.Id}", Project(record, data, dynamicSkills)),
                    UniteBehaviourWrite.Conflict => Results.Problem($"A behaviour with the id '{record.Id}' already exists.", statusCode: StatusCodes.Status409Conflict),
                    _ => Unavailable(),
                };
            })
            .WithName("CreateGlobalBehaviour")
            .RequireSameOrigin()
            .ProducesValidationProblem();

        behaviours.MapPost("/rl-matrix", async (CreateRlMatrixRequest request, GlobalDataStore data, UniteBehaviourStore store,
                UniteInventoryService inventory, UniteFactoryCloudStore factoryCloud, TimeProvider clock, IWebHostEnvironment env,
                FactoryCheckRunner checks, CancellationToken ct) =>
            {
                var creature = UniteCreatures.OrDefault(request.Creature?.Trim());
                if (!IsKnownCreature(creature, data, env))
                {
                    return Results.Problem($"'{creature}' is not a UNITE model. Pick one on UNITE Home.",
                        statusCode: StatusCodes.Status400BadRequest);
                }

                var dynamicSkills = await LoadDynamicSkillsAsync(store, ct);
                var bodyType = BodyType(creature, data, env);
                var requestedSkill = request.Skill?.Trim().ToLowerInvariant();
                var skill = !string.IsNullOrWhiteSpace(requestedSkill)
                    ? requestedSkill
                    : UniteRlMatrix.DefaultSkillForBodyType(bodyType, dynamicSkills);
                if (!BehaviourIds.IsValid(skill))
                    return Results.Problem("Pick a valid skill id for the 8-way RL Matrix.", statusCode: StatusCodes.Status400BadRequest);
                if (BehaviourSkills.NeedsCode(skill, dynamicSkills))
                {
                    return Results.Problem($"Skill '{skill}' has no trainer reward yet. Pick a built-in or already-generated skill for the 8-way RL Matrix.",
                        statusCode: StatusCodes.Status409Conflict);
                }
                if (SkillMismatch(skill, bodyType, dynamicSkills) is { } mismatch)
                    return mismatch;

                var existingBehaviours = await store.ListAsync(ct);
                if (existingBehaviours is null)
                    return Unavailable();
                var existingById = existingBehaviours
                    .Where(b => !b.Retired)
                    .ToDictionary(b => b.Id, StringComparer.OrdinalIgnoreCase);

                var baseTitle = !string.IsNullOrWhiteSpace(request.BaseTitle)
                    ? request.BaseTitle.Trim()
                    : BehaviourInheritance.FormatSkillLabel(skill);
                var requirements = !string.IsNullOrWhiteSpace(request.Requirements)
                    ? request.Requirements.Trim()
                    : BehaviourSkills.Label(skill, dynamicSkills);
                if (requirements.Length > UniteBehaviourEditRequestValidator.MaxRequirements)
                    requirements = requirements[..UniteBehaviourEditRequestValidator.MaxRequirements];
                var parentSkill = BehaviourInheritance.NormaliseParent(request.ParentSkill);
                if (parentSkill is null)
                {
                    var autoParent = BehaviourInheritance.ResolveDirectParent(skill);
                    var hasPublishedParent = !string.IsNullOrWhiteSpace(autoParent) && (
                        existingById.Values.Any(b =>
                            string.Equals(UniteCreatures.OrDefault(b.Creature), creature, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(b.Skill, autoParent, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(b.Status, BehaviourStatuses.Complete, StringComparison.OrdinalIgnoreCase))
                        || data.LoadBrains().Skills.Any(s =>
                            string.Equals(UniteCreatures.OrDefault(s.Creature), creature, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(s.Skill, autoParent, StringComparison.OrdinalIgnoreCase)
                            && (s.StoreBrains > 0 || s.Best?.InStore == true)));
                    parentSkill = hasPublishedParent ? autoParent : BehaviourInheritance.ScratchParent;
                }

                var planned = UniteRlMatrix.Combos
                    .Select(combo => (Combo: combo, Id: UniteRlMatrix.MakeBehaviourId(creature, baseTitle, combo.Slug)))
                    .ToList();
                var toCreate = planned.Count(p => !existingById.ContainsKey(p.Id));
                var creatureCount = existingById.Values.Count(b =>
                    string.Equals(UniteCreatures.OrDefault(b.Creature), creature, StringComparison.OrdinalIgnoreCase));
                if (creatureCount + toCreate > UniteLimits.MaxBehaviorsPerModel)
                {
                    var freeSlots = Math.Max(0, UniteLimits.MaxBehaviorsPerModel - creatureCount);
                    return Results.Problem(
                        $"'{creature}' has {creatureCount}/{UniteLimits.MaxBehaviorsPerModel} behaviors ({freeSlots} free slot{(freeSlots == 1 ? "" : "s")}); need {toCreate} free slots to create the 8-way RL Matrix. Delete a few behaviors first.",
                        statusCode: StatusCodes.Status409Conflict);
                }

                var now = clock.GetUtcNow();
                var created = 0;
                var skipped = 0;
                var records = new List<UniteBehaviourRecord>(8);
                foreach (var (combo, id) in planned)
                {
                    if (existingById.TryGetValue(id, out var already))
                    {
                        skipped++;
                        records.Add(already);
                        continue;
                    }

                    var title = UniteRlMatrix.MakeTitle(baseTitle, combo);
                    var record = UniteBehaviourCatalog.Create(new UniteBehaviourEditRequest
                    {
                        Id = id,
                        Creature = creature,
                        Skill = skill,
                        Title = title,
                        Description = $"8-way RL comparison matrix ({combo.Tag}): SuperMimic={(combo.UseSuperMimic ? "ON" : "OFF")}, LoRA={(combo.UseLoRaPeft ? "ON" : "OFF")}, AMP={(combo.UseAmpStyle ? "ON" : "OFF")}.",
                        Requirements = requirements,
                        Importance = 6,
                        MinTrainingHours = request.MinTrainingHours,
                        ParentSkill = parentSkill,
                        HardenExtraTime = false,
                        UseSuperMimic = combo.UseSuperMimic,
                        UseLoRaPeft = combo.UseLoRaPeft,
                        UseAmpStyle = combo.UseAmpStyle,
                        Queued = request.Queued,
                    }, now);

                    var added = await store.AddAsync(record, ct);
                    if (added == UniteBehaviourWrite.Unavailable)
                        return Unavailable();
                    if (added == UniteBehaviourWrite.Conflict)
                    {
                        skipped++;
                        var (_, existingRec, _) = await store.GetAsync(id, ct);
                        if (existingRec is not null)
                            records.Add(existingRec);
                        continue;
                    }

                    created++;
                    records.Add(record);
                }

                if (created > 0)
                {
                    inventory.Invalidate();
                    if (request.Queued)
                    {
                        if (factoryCloud.IsEnabled)
                        {
                            foreach (var rec in records)
                                await factoryCloud.RecordAttemptResetAsync(creature, rec.Skill, now, ct);
                            await factoryCloud.RequestCheckAsync(now, ct);
                        }
                        checks.CheckSoon();
                    }
                }

                var projected = UniteBehaviourCatalog.Project(records, data.LoadBrains().Skills, dynamicSkills);
                var modelLabel = string.Equals(creature, UniteCreatures.R1, StringComparison.OrdinalIgnoreCase)
                    ? "Unitree R1"
                    : BehaviourInheritance.FormatSkillLabel(creature);
                var msg = created > 0
                    ? $"Created {created} of 8 RL Matrix behaviors for {modelLabel} · {baseTitle}" +
                      (skipped > 0 ? $" ({skipped} already existed)" : "") +
                      (request.Queued ? " and queued them for training." : ".")
                    : $"All 8 RL Matrix behaviors for {modelLabel} · {baseTitle} already exist.";
                return Results.Ok(new CreateRlMatrixResponse
                {
                    Ok = true,
                    Message = msg,
                    Creature = creature,
                    Skill = skill,
                    CreatedCount = created,
                    SkippedCount = skipped,
                    Behaviours = projected,
                });
            })
            .WithName("CreateGlobalBehaviourRlMatrix")
            .RequireSameOrigin();

        behaviours.MapPut("/{id}", async (string id, UniteBehaviourEditRequest request, IValidator<UniteBehaviourEditRequest> validator,
                GlobalDataStore data, UniteBehaviourStore store, UniteInventoryService inventory, TimeProvider clock, IWebHostEnvironment env, FactoryCheckRunner checks,
                CancellationToken ct) =>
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

                var replaced = await store.ReplaceAsync(edited, etag, ct);
                if (replaced == UniteBehaviourWrite.Ok)
                {
                    inventory.Invalidate();
                    checks.CheckSoon();
                }
                return replaced switch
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

        // Delete behaviour (Step 2 Edit drawer; owner, 2026-12-08): the behaviour, its runs, candidates and versions and
        // each run's files, never while it trains. Published brains stay in the brain store. See TrainingWiper.
        behaviours.MapDelete("/{id}", async (string id, bool? force, TrainingWiper wiper, UniteInventoryService inventory,
                GlobalDataStore dataStore, FactoryCheckRunner checks, CancellationToken ct) =>
            {
                var outcome = await wiper.DeleteBehaviourAsync(id, force: force == true, ct: ct);
                if (outcome.Result is not null)
                {
                    dataStore.InvalidateCache();
                    inventory.Invalidate();
                    checks.CheckSoon();
                }
                return ToResult(outcome);
            })
            .WithName("RemoveGlobalBehaviour")
            .RequireSameOrigin();

        behaviours.MapDelete("/", async (TrainingWiper wiper, UniteInventoryService inventory, FactoryCheckRunner checks,
                CancellationToken ct) =>
            {
                checks.CancelRunning();
                var outcome = await wiper.DeleteAllBehavioursAsync(ct);
                if (outcome.Result is not null)
                    inventory.Invalidate();
                return ToResult(outcome);
            })
            .WithName("RemoveAllGlobalBehaviours")
            .RequireSameOrigin();

        // Delete ALL training and models (Step 1; owner, 2026-12-08): every behaviour and run, and on the PC every model
        // but the R1. The body must carry the typed phrase (WipeAllRequest), so a stray request deletes nothing.
        app.MapPost("/api/global/wipe-all", async (WipeAllRequest request, IValidator<WipeAllRequest> validator,
                TrainingWiper wiper, CancellationToken ct) =>
            {
                var validation = await validator.ValidateAsync(request, ct);
                if (!validation.IsValid)
                    return Results.ValidationProblem(validation.ToDictionary());
                return ToResult(await wiper.WipeAllAsync(ct));
            })
            .WithTags("Global")
            .WithName("WipeAllGlobalTraining")
            .RequireAuthorization()
            .RequireSameOrigin()
            .ProducesValidationProblem();

        // ── AI skill generation (Step 2 / Step 3): turn a plain-English behaviour into a validated reward plug-in ──
        behaviours.MapPost("/{id}/generate-skill", async (string id, GenerateSkillRequest request, GlobalDataStore data,
                UniteBehaviourStore store, BehaviourSkillGenerator generator, GcpTrainingService cloud,
                BehaviourLaptopTrainer laptop, TimeProvider clock, IWebHostEnvironment env, FactoryCheckRunner checks, CancellationToken ct) =>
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
                if (record.Queued)
                    checks.CheckSoon(); // its reward exists now: the factory can queue it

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

        behaviours.MapPut("/{id}/skill-code", async (string id, UpdateSkillCodeRequest request, GlobalDataStore data,
                UniteBehaviourStore store, BehaviourSkillGenerator generator, GcpTrainingService cloud,
                BehaviourLaptopTrainer laptop, TimeProvider clock, FactoryCheckRunner checks, CancellationToken ct) =>
            {
                var (found, record, _) = await store.GetAsync(id, ct);
                if (found == UniteBehaviourWrite.Missing)
                    return Results.Problem($"There is no behaviour '{id}'.", statusCode: StatusCodes.Status404NotFound);
                if (record is null)
                    return Unavailable();
                if (!BehaviourSkills.NeedsCode(record.Skill))
                    return Results.Problem($"'{record.Skill}' is a built-in catalog skill and cannot be edited here.", statusCode: StatusCodes.Status409Conflict);

                var sessions = await RefreshAsync(await store.ListSessionsAsync(id, ct) ?? [], store, cloud, laptop, clock, ct);
                if (sessions.Any(s => s.State == SessionStates.Running))
                    return Results.Problem("Stop the running training session before editing this behaviour's reward code.", statusCode: StatusCodes.Status409Conflict);

                var (_, existingSkill) = await store.GetSkillAsync(record.Skill, ct);
                if (existingSkill is null)
                    return Results.Problem($"No generated reward code exists yet for '{record.Skill}'. Generate it first.", statusCode: StatusCodes.Status404NotFound);

                var (validated, message) = await generator.ValidateEditedCodeAsync(record, existingSkill, request?.Code ?? "", ct);
                if (validated is null)
                {
                    return Results.Ok(new GenerateSkillResponse
                    {
                        Ok = false,
                        Message = message ?? "Validation failed.",
                    });
                }

                var write = await store.SaveSkillAsync(validated, ct);
                if (write != UniteBehaviourWrite.Ok)
                    return Unavailable();
                checks.CheckSoon();

                var skillDto = validated.ToSkillDto();
                return Results.Ok(new GenerateSkillResponse
                {
                    Ok = true,
                    Message = message,
                    Skill = validated.ToSummaryDto(),
                    Behaviour = Project(record, data, [skillDto]),
                });
            })
            .WithName("UpdateBehaviourSkillCode")
            .RequireSameOrigin();

        MapTrainingRoutes(app, behaviours);
        MapResultsAndExportRoutes(app, behaviours);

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
    internal static async Task<List<UniteBehaviourSession>> RefreshAsync(List<UniteBehaviourSession> sessions,
        UniteBehaviourStore store, GcpTrainingService cloud, BehaviourLaptopTrainer laptop, TimeProvider clock, CancellationToken ct)
    {
        if (sessions.Count == 0)
            return [];

        var refreshed = await Task.WhenAll(sessions.Select(async session =>
        {
            // A stopped laptop run or a locally pulled cloud run is re-read too (only files): e.g. exported by hand
            // or artifacts pulled after a Spot/VM check marked it failed.
            var stoppedOnLaptop = session.Target == TrainingTargets.Laptop && session.State is SessionStates.Stopped or SessionStates.Failed;
            var pulledOnPc = session.Target == TrainingTargets.Cloud && session.State is SessionStates.Stopped or SessionStates.Failed
                && cloud.PulledRunDir(session.RunId) is not null;
            var colabRetry = session.Target == TrainingTargets.Cloud && session.State is SessionStates.Stopped or SessionStates.Failed
                && session.RunId.StartsWith("factory_colab_", StringComparison.OrdinalIgnoreCase);
            if (session.State != SessionStates.Running && !stoppedOnLaptop && !pulledOnPc && !colabRetry)
                return session;

            var probe = session.Target == TrainingTargets.Cloud
                ? await cloud.ProbeRunAsync(session.RunId, ct)
                : laptop.Probe(session);
            // A changed note counts too: "Train until it passes" reports each round in it while the state stays Running.
            if (probe is null || (probe.State == session.State && probe.HasCheckpoint == session.HasCheckpoint
                    && (probe.Note is null || probe.Note == session.Note)))
                return session;

            var moved = session with
            {
                State = probe.State,
                HasCheckpoint = probe.HasCheckpoint,
                Note = probe.Note,
                EndedAt = probe.State == SessionStates.Running ? null : probe.At ?? clock.GetUtcNow(),
            };
            await store.SaveSessionAsync(moved, ct);
            if (moved.Target == TrainingTargets.Laptop && moved.State != SessionStates.Running)
                laptop.Archive(moved.RunId);
            return moved;
        }));

        return [.. refreshed];
    }

    /// <summary>
    /// Turns every finished session without a candidate into one (slice 4): reads the run's sidecar, card and
    /// 10-environment results where the run is (bucket or laptop folder) and checks them against the contract of the
    /// behaviour's own creature (<c>creatures/&lt;creature&gt;/contract.json</c>).
    /// A run whose files cannot be read yet (GCP unconfigured here, the laptop seen from Azure) is tried again next read.
    /// </summary>
    internal static async Task<List<BehaviourCandidateDto>> IngestAsync(UniteBehaviourRecord record, List<UniteBehaviourSession> sessions,
        List<BehaviourCandidateDto> candidates, UniteBehaviourStore store, GcpTrainingService cloud, BehaviourLaptopTrainer laptop,
        TimeProvider clock, IWebHostEnvironment env, CancellationToken ct, UniteCloudCreatures? cloudModels = null,
        BehaviourAutoPublisher? autoPublisher = null)
    {
        // New finished runs, plus the laptop runs already ingested: their files are on this disk, so a brain evaluated again
        // (unite_eval.py --stamp-card, a changed pass rule) shows its verdict now, not the one stored when it finished
        // (2026-12-05: a brain that never moved stayed "10/10" and Step 3 kept offering it as the best to start from).
        var pending = sessions.Where(s => s.State == SessionStates.Finished
            && (candidates.All(c => c.RunId != s.RunId)
                || (s.Target == TrainingTargets.Laptop && laptop.IsAvailable)
                || (s.Target == TrainingTargets.Cloud && cloud.PulledRunDir(s.RunId) is not null))).ToList();
        if (pending.Count == 0)
            return candidates;

        var root = UnitePaths.CreaturesRoot(env.ContentRootPath);
        var creature = UniteCreatures.OrDefault(record.Creature);
        var contractPath = root is null || !BehaviourIds.IsValid(creature) ? null : Path.Combine(root, creature, "contract.json");
        var envelopePath = root is null ? null : Path.Combine(Path.GetDirectoryName(root.TrimEnd('/', '\\'))!, "training-envelope.json");
        var envelopeVersion = CandidateEvaluator.ReadEnvelopeVersion(
            envelopePath is not null && File.Exists(envelopePath) ? await File.ReadAllTextAsync(envelopePath, ct) : null);
        string? contractJson = contractPath is not null && File.Exists(contractPath)
            ? await File.ReadAllTextAsync(contractPath, ct)
            : null;
        if (contractJson is null && cloudModels is not null && BehaviourIds.IsValid(creature)
            && await cloudModels.GetFileAsync(creature, "files", "contract.json", ct) is { } cloudBytes)
        {
            contractJson = System.Text.Encoding.UTF8.GetString(cloudBytes);
        }
        if (CandidateEvaluator.ReadContract(contractJson, envelopeVersion) is not { } contract)
            return candidates;

        var result = new List<BehaviourCandidateDto>(candidates);
        foreach (var session in pending)
        {
            async Task<string?> Read(string file) => session.Target == TrainingTargets.Cloud
                ? await cloud.ReadRunFileAsync(session.RunId, file, ct)
                : await laptop.ReadRunFileAsync(session.RunId, file, ct);
            if (session.Target == TrainingTargets.Laptop)
                laptop.Archive(session.RunId);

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
                // Candidate rows are keyed by PolicySha256: never let an older or failing run overwrite a passing/newer one.
                var sameSha = result.FirstOrDefault(c => c.PolicySha256 == candidate.PolicySha256);
                if (sameSha is not null && ((sameSha.MeetsContract && !candidate.MeetsContract)
                    || (sameSha.MeetsContract == candidate.MeetsContract && sameSha.ProducedAt >= candidate.ProducedAt)))
                {
                    continue;
                }
                result.Add(candidate);
            }

            await store.SaveCandidateAsync(record.Id, candidate, ct);
            if (candidate.MeetsContract && record.Status != BehaviourStatuses.Complete && !record.Retired)
                autoPublisher?.TryAutoPublishInBackground(record.Id, candidate.PolicySha256);
        }

        var ordered = result.OrderByDescending(c => c.ProducedAt).ToList();
        if (autoPublisher is not null && record.Status != BehaviourStatuses.Complete && !record.Retired)
        {
            var versions = await store.ListVersionsAsync(record.Id, ct) ?? [];
            var passing = ordered.FirstOrDefault(c =>
                c.MeetsContract
                && !string.IsNullOrWhiteSpace(c.PolicySha256)
                && !BehaviourAutoPublisher.IsStaleForAutoPublish(record, c, versions));
            if (passing is not null)
                autoPublisher.TryAutoPublishInBackground(record.Id, passing.PolicySha256);
        }
        return ordered;
    }

    /// <summary>
    /// The finished brains a new run of <paramref name="record"/> could start from: its own candidates and those of
    /// every other behaviour of the same creature contract (unite_train.py rejects cross-creature warm starts).
    /// </summary>
    private static async Task<List<BehaviourTrainingPlan.SeedBrain>> SeedBrainsAsync(UniteBehaviourRecord record,
        List<BehaviourCandidateDto> ownCandidates, List<UniteBehaviourSession> ownSessions, UniteBehaviourStore store,
        string? bodyType, CancellationToken ct)
    {
        var brains = ownCandidates.Select(c => new BehaviourTrainingPlan.SeedBrain(record, c, ownSessions.FirstOrDefault(s => s.RunId == c.RunId), bodyType)).ToList();
        var creature = UniteCreatures.OrDefault(record.Creature);
        foreach (var other in await store.ListAsync(ct) ?? [])
        {
            if (other.Id == record.Id || other.Retired)
                continue;
            var otherCreature = UniteCreatures.OrDefault(other.Creature);
            if (otherCreature != creature)
                continue;
            var candidates = await store.ListCandidatesAsync(other.Id, ct) ?? [];
            if (candidates.Count == 0)
                continue;
            var sessions = await store.ListSessionsAsync(other.Id, ct) ?? [];
            brains.AddRange(candidates.Select(c => new BehaviourTrainingPlan.SeedBrain(other, c, sessions.FirstOrDefault(s => s.RunId == c.RunId), bodyType)));
        }

        return brains;
    }

    private static string SeedLabel(BehaviourSeedDto seed) =>
        (seed.Version is { } v ? $"v{v} ({seed.RunId})" : seed.RunId) + $" ({seed.BehaviourTitle}, {seed.Skill}" +
        (seed.CornersHeld is { } held && seed.Corners is { } of ? $", {held}/{of} environments)" : ")");

    /// <summary>A creature UNITE knows: the R1, one in the catalogue (unite.json), or one with a contract.json in the creatures folder.</summary>
    /// <summary>
    /// A model's body type (its contract.json <c>kind</c>: humanoid for the R1), from the crawl's catalogue or
    /// the creatures folder; null when neither knows it.
    /// </summary>
    private static string? BodyType(string creature, GlobalDataStore data, IWebHostEnvironment env)
    {
        var id = string.IsNullOrEmpty(creature) ? UniteBehaviourCatalog.R1 : creature;
        if (data.LoadUnite().Creatures.FirstOrDefault(c => c.Id == id) is { Kind.Length: > 0 } known)
            return known.Kind;
        if (!BehaviourIds.IsValid(id) || UnitePaths.CreaturesRoot(env.ContentRootPath) is not { } root)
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
            && UnitePaths.CreaturesRoot(env.ContentRootPath) is { } root
            && File.Exists(Path.Combine(root, creature, "contract.json"));
    }

    private static UniteBehaviourDto Project(UniteBehaviourRecord record, GlobalDataStore data, IEnumerable<UniteSkillDto>? dynamicSkills = null) =>
        UniteBehaviourCatalog.Project([record], data.LoadBrains().Skills, dynamicSkills).Single();

    /// <summary>A delete's outcome as a response: 200 with what went (and what stayed), or the refusal as a problem.</summary>
    internal static IResult ToResult(TrainingWiper.Outcome outcome) =>
        outcome.Result is { } result ? Results.Ok(result) : Results.Problem(outcome.Problem, statusCode: outcome.Status);

    private static readonly Lock PreflightCacheLock = new();
    private static List<GlobalPreflightItemDto>? _preflightCache;
    private static DateTimeOffset _preflightCacheAt;
    private static readonly TimeSpan PreflightCacheTtl = TimeSpan.FromSeconds(60);

    /// <summary>Clears the cached local preflight checks so 1-click fixes show immediately on the next read.</summary>
    internal static void InvalidateLocalHostPreflightCache()
    {
        lock (PreflightCacheLock)
        {
            _preflightCache = null;
            _preflightCacheAt = DateTimeOffset.MinValue;
        }
    }

    /// <summary>Fast local environment checks surfaced by the global preflight strip when running on this PC.</summary>
    private static async Task<List<GlobalPreflightItemDto>> BuildLocalPreflightAsync(
        string repoRoot, BehaviourLaptopTrainer laptop, AiTriageService ai, UniteBehaviourStore store, CancellationToken ct)
    {
        lock (PreflightCacheLock)
        {
            if (_preflightCache is not null && DateTimeOffset.UtcNow - _preflightCacheAt < PreflightCacheTtl)
                return _preflightCache;
        }

        var items = new List<GlobalPreflightItemDto>(6);

        var localPy = UniteToolRunner.FindLocalRobottrainPython(repoRoot);
        if (localPy is not null)
        {
            items.Add(new GlobalPreflightItemDto { Name = "Python / MuJoCo", Ok = true, Detail = "robottrain venv ready." });
        }
        else
        {
            var hasUv = (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Any(dir => File.Exists(Path.Combine(dir.Trim(), OperatingSystem.IsWindows() ? "uv.exe" : "uv")));
            items.Add(new GlobalPreflightItemDto
            {
                Name = "Python / MuJoCo",
                Ok = hasUv,
                Detail = hasUv
                    ? "uv is installed (local robottrain venv not pre-built yet)."
                    : "Neither the robottrain venv nor uv was found on PATH.",
                FixCommand = hasUv ? null : "winget install --id=astral-sh.uv -e",
            });
        }

        items.Add(new GlobalPreflightItemDto
        {
            Name = "NVIDIA GPU",
            Ok = laptop.HasGpu,
            Detail = laptop.HasGpu
                ? "NVIDIA GPU detected (MuJoCo Warp ready)."
                : laptop.PlatformNote ?? "No NVIDIA GPU detected; local training runs on CPU (slower).",
        });

        var (aiReady, aiReason) = await ai.CheckAuthReadyAsync(ct);
        items.Add(new GlobalPreflightItemDto
        {
            Name = "Azure AI",
            Ok = aiReady,
            Detail = aiReady ? "Azure AI credentials ready." : aiReason ?? "Azure AI unavailable.",
            FixCommand = !aiReady && ai.IsEnabled
                ? "AZURE_CORE_ENABLE_BROKER_ON_WINDOWS=false az login --tenant \"28e2074a-9756-49cb-9bde-314aba4d2bbe\""
                : null,
        });

        var tableOk = false;
        using var tableCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        tableCts.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            tableOk = await store.ListAsync(tableCts.Token) is not null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            tableOk = false;
        }
        items.Add(new GlobalPreflightItemDto
        {
            Name = "Behaviour Table",
            Ok = tableOk,
            Detail = tableOk
                ? "Connected to Azure Table Storage."
                : "Could not reach the UNITE behaviour table (check Azure sign-in or network).",
            FixCommand = tableOk
                ? null
                : "AZURE_CORE_ENABLE_BROKER_ON_WINDOWS=false az login --tenant \"28e2074a-9756-49cb-9bde-314aba4d2bbe\"",
        });

        if (OperatingSystem.IsWindows())
        {
            var acSleepDisabled = false;
            try
            {
                var pwr = await ProcessRunner.RunAsync(
                    "powercfg",
                    ["/q", "SCHEME_CURRENT", "SUB_SLEEP", "STANDBYIDLE"],
                    timeout: TimeSpan.FromSeconds(3),
                    ct: ct);
                if (pwr.Succeeded)
                {
                    var match = System.Text.RegularExpressions.Regex.Match(
                        pwr.Stdout,
                        @"Current AC Power Setting Index:\s*0x([0-9a-fA-F]+)",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (match.Success
                        && int.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var seconds))
                    {
                        acSleepDisabled = seconds == 0;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or OperationCanceledException)
            {
                acSleepDisabled = false;
            }
            items.Add(new GlobalPreflightItemDto
            {
                Name = "AC Sleep Guard",
                Ok = acSleepDisabled,
                Detail = acSleepDisabled
                    ? "Windows AC sleep is set to Never."
                    : "Windows is set to sleep on AC power, which interrupts multi-hour overnight training.",
                FixCommand = acSleepDisabled ? null : "powercfg /change standby-timeout-ac 0",
                ActionEndpoint = acSleepDisabled ? null : "/api/global/factory/disable-ac-sleep",
                ActionLabel = acSleepDisabled ? null : "Disable AC sleep",
            });
        }

        lock (PreflightCacheLock)
        {
            _preflightCache = items;
            _preflightCacheAt = DateTimeOffset.UtcNow;
        }
        return items;
    }

    private static IResult Unavailable() =>
        Results.Problem("The behaviour table cannot be reached right now, so nothing was saved. Try again in a minute.",
            statusCode: StatusCodes.Status503ServiceUnavailable);

    /// <summary>
    /// Refuses launching a Google Cloud VM when a newly imported/edited creature has uncommitted local changes in
    /// <c>unite/creatures/&lt;id&gt;/</c> (cloud VMs clone git and would fail without those files).
    /// </summary>
    private static async Task<string?> UncommittedCreatureProblemAsync(string repoRoot, string creature, CancellationToken ct)
    {
        if (!BehaviourIds.IsValid(creature))
            return null;
        var relPath = $"unite/creatures/{creature}";
        if (!Directory.Exists(UnitePaths.CreatureDir(repoRoot, creature)))
            return null;
        try
        {
            var result = await ProcessRunner.RunAsync(
                "git",
                ["status", "--porcelain", "--", relPath],
                workingDirectory: repoRoot,
                timeout: TimeSpan.FromSeconds(5),
                ct: ct);
            if (result.Succeeded && !string.IsNullOrWhiteSpace(result.Stdout))
            {
                return $"Model '{creature}' has uncommitted local changes in {relPath}/. " +
                       "Commit and push it first before training on Google Cloud (cloud VMs clone the git repo), or train on This laptop instead.";
            }
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            // Best-effort preflight: never block cloud training if git is absent.
        }
        return null;
    }
}
