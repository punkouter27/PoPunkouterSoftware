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
    private static readonly string[] CoreCreatureFiles = ["contract.json", "creature.xml", "scene.xml", "role_map.json", "hardware.json", "skin.glb"];
    private static readonly string[] PackBrainFiles = ["policy.onnx", "policy.json", "policy.training.json", "eval.json"];
    private static readonly System.Text.Json.JsonSerializerOptions PackManifestJsonOptions = new() { WriteIndented = true };

    private static void MapResultsAndExportRoutes(WebApplication app, RouteGroupBuilder behaviours)
    {
        // ── Mark Complete and Improve (slice 6) ──

        behaviours.MapPost("/{id}/complete", async (string id, BehaviourCompleteRequest request, UniteBehaviourStore store,
                UniteInventoryService inventory, GlobalDataStore dataStore, BehaviourPublisher publisher, PlaygroundStore playground, LocalTrainingService local,
                UniteFactoryCloudStore factoryCloud, TimeProvider clock, FactoryCheckRunner checks, CancellationToken ct) =>
            {
                var (found, record, etag) = await store.GetAsync(id, ct);
                if (found == UniteBehaviourWrite.Missing)
                    return Results.Problem($"There is no behaviour '{id}'.", statusCode: StatusCodes.Status404NotFound);
                if (record is null)
                    return Unavailable();

                var candidate = (await store.ListCandidatesAsync(id, ct))?
                    .Where(c => c.PolicySha256 == request.PolicySha256)
                    .OrderByDescending(c => c.MeetsContract)
                    .ThenByDescending(c => c.ProducedAt)
                    .FirstOrDefault();
                if (BehaviourVersioning.CompleteProblem(record, candidate, request.AllowDraft) is { } problem)
                    return Results.Problem(problem, statusCode: StatusCodes.Status409Conflict);
                if (!publisher.IsAvailable)
                    return Results.Problem("Mark Complete needs the PC (this app on localhost) or the UNITE tools service with Google Cloud, and neither is set up here.",
                        statusCode: StatusCodes.Status409Conflict);

                var versions = await store.ListVersionsAsync(id, ct) ?? [];
                if (BehaviourAutoPublisher.IsStaleForAutoPublish(record, candidate!, versions))
                {
                    return Results.Problem(
                        $"{record.Title} has no new passing run since Improve opened (that brain was already published or trained earlier).",
                        statusCode: StatusCodes.Status409Conflict);
                }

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
                dataStore.InvalidateCache();
                inventory.Invalidate();
                if (factoryCloud.IsEnabled)
                    await factoryCloud.RemovePriorityBehaviourAsync(record.Id, record.Creature, record.Skill, now, ct);
                if (local.RepoRoot is { } root)
                    FactoryPriorities.RemoveBehaviour(root, record.Id, record.Creature, record.Skill, now);
                checks.CheckSoon(); // Complete leaves the queue

                // Copy to The Playground in the background so Mark Complete responds immediately after publishing.
                _ = Task.Run(async () =>
                {
                    try { await playground.ExportBrainAsync(version.BrainName, CancellationToken.None); }
                    catch (Exception) { /* best effort; user can still Add to Playground */ }
                }, CancellationToken.None);
                return Results.Ok(new TrainActionResponse
                {
                    Ok = true,
                    Mode = "complete",
                    RunId = candidate!.RunId,
                    BrainName = version.BrainName,
                    InPlayground = true,
                    Output = $"{record.Title} v{next} is Complete: {version.BrainName} ({TextFormat.ShortSha(candidate.PolicySha256)}) is in the shared brain store (syncing to The Playground in background)." +
                             (saved == UniteBehaviourWrite.Ok ? "" : "\nWARNING: the version is recorded but the behaviour's status could not be updated; reload.") +
                             "\n\n" + published.Output,
                });
            })
            .WithName("CompleteGlobalBehaviour")
            .RequireSameOrigin();

        behaviours.MapPost("/{id}/improve", async (string id, BehaviourImproveRequest request, UniteBehaviourStore store,
                UniteInventoryService inventory, UniteFactoryCloudStore factoryCloud, FactoryCheckRunner checks, TimeProvider clock, CancellationToken ct) =>
            {
                var (found, record, etag) = await store.GetAsync(id, ct);
                if (found == UniteBehaviourWrite.Missing)
                    return Results.Problem($"There is no behaviour '{id}'.", statusCode: StatusCodes.Status404NotFound);
                if (record is null)
                    return Unavailable();

                var now = clock.GetUtcNow();
                var (improved, problem) = BehaviourVersioning.Improve(record, request.Requirements, now);
                if (improved is null)
                    return Results.Problem(problem, statusCode: StatusCodes.Status409Conflict);

                var write = await store.ReplaceAsync(improved, etag, ct);
                if (write == UniteBehaviourWrite.Ok)
                {
                    var creature = UniteCreatures.OrDefault(improved.Creature);
                    if (factoryCloud.IsEnabled)
                    {
                        await factoryCloud.RecordAttemptResetAsync(creature, improved.Skill, now, ct);
                        await factoryCloud.EnqueuePriorityFrontAsync($"behaviour:{improved.Id}", $"{creature}: {improved.Title}", now, ct);
                        await factoryCloud.RequestCheckAsync(now, ct);
                    }
                    inventory.Invalidate();
                    checks.CheckSoon();
                }
                return write switch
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

        behaviours.MapPost("/{id}/cancel-improve", async (string id, UniteBehaviourStore store,
                UniteInventoryService inventory, GlobalDataStore dataStore, LocalTrainingService local,
                UniteFactoryCloudStore factoryCloud, TimeProvider clock, FactoryCheckRunner checks, CancellationToken ct) =>
            {
                var (found, record, etag) = await store.GetAsync(id, ct);
                if (found == UniteBehaviourWrite.Missing)
                    return Results.Problem($"There is no behaviour '{id}'.", statusCode: StatusCodes.Status404NotFound);
                if (record is null)
                    return Unavailable();

                var now = clock.GetUtcNow();
                var (restored, problem) = BehaviourVersioning.CancelImprove(record, now);
                if (restored is null)
                    return Results.Problem(problem, statusCode: StatusCodes.Status409Conflict);

                var write = await store.ReplaceAsync(restored, etag, ct);
                if (write == UniteBehaviourWrite.Ok)
                {
                    dataStore.InvalidateCache();
                    inventory.Invalidate();
                    if (factoryCloud.IsEnabled)
                        await factoryCloud.RemovePriorityBehaviourAsync(record.Id, record.Creature, record.Skill, now, ct);
                    if (local.RepoRoot is { } root)
                        FactoryPriorities.RemoveBehaviour(root, record.Id, record.Creature, record.Skill, now);
                    checks.CheckSoon();
                }

                return write switch
                {
                    UniteBehaviourWrite.Ok => Results.Ok(new TrainActionResponse
                    {
                        Ok = true,
                        Mode = "cancel-improve",
                        Output = $"{record.Title} Improve cycle cancelled; restored to Complete on v{restored.LatestVersion}.",
                    }),
                    UniteBehaviourWrite.Conflict => Results.Problem($"{record.Title} changed meanwhile. Reload and try again.", statusCode: StatusCodes.Status409Conflict),
                    _ => Unavailable(),
                };
            })
            .WithName("CancelImproveGlobalBehaviour")
            .RequireSameOrigin();

        behaviours.MapPost("/adopt-improve", async (BehaviourAdoptImproveRequest request, UniteBehaviourStore store,
                UniteInventoryService inventory, LocalTrainingService local, UniteFactoryCloudStore factoryCloud,
                FactoryCheckRunner checks, TimeProvider clock, CancellationToken ct) =>
            {
                var creature = UniteCreatures.OrDefault(request.Creature);
                var skill = (request.Skill ?? "").Trim().ToLowerInvariant();
                if (!BehaviourIds.IsValid(creature) || !BehaviourIds.IsValid(skill))
                    return Results.Problem("Provide a valid model id and skill name to adopt and improve.", statusCode: StatusCodes.Status400BadRequest);
                var brainName = string.IsNullOrWhiteSpace(request.BrainName) ? $"{creature}_{skill}_v1" : request.BrainName.Trim();
                var title = BehaviourInheritance.FormatSkillLabel(skill);
                var requirements = string.IsNullOrWhiteSpace(request.Requirements)
                    ? $"Improve {title} on {creature} while preserving contract compliance."
                    : request.Requirements.Trim();
                if (requirements.Length > UniteBehaviourEditRequestValidator.MaxRequirements)
                    return Results.Problem($"Keep the requirements to {UniteBehaviourEditRequestValidator.MaxRequirements} characters.", statusCode: StatusCodes.Status400BadRequest);

                var now = clock.GetUtcNow();
                var all = await store.ListAsync(ct);
                if (all is null)
                    return Unavailable();

                var existing = all.FirstOrDefault(b =>
                    !b.Retired
                    && string.Equals(UniteCreatures.OrDefault(b.Creature), creature, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(b.Skill, skill, StringComparison.OrdinalIgnoreCase));

                if (existing is not null)
                {
                    var (_, fresh, etag) = await store.GetAsync(existing.Id, ct);
                    if (fresh is null)
                        return Unavailable();
                    var updated = fresh.Status == BehaviourStatuses.Complete && fresh.LatestVersion is not null
                        ? BehaviourVersioning.Improve(fresh, requirements, now).Record
                        : fresh with { Status = BehaviourStatuses.InProgress, Requirements = requirements, Queued = true, UpdatedAt = now };
                    if (updated is null)
                        return Results.Problem($"Could not open next version for {fresh.Title}.", statusCode: StatusCodes.Status409Conflict);
                    updated = updated with { Queued = true };
                    var replaced = await store.ReplaceAsync(updated, etag, ct);
                    if (replaced != UniteBehaviourWrite.Ok)
                        return Unavailable();
                    if (factoryCloud.IsEnabled)
                    {
                        await factoryCloud.RecordAttemptResetAsync(creature, updated.Skill, now, ct);
                        await factoryCloud.EnqueuePriorityFrontAsync($"behaviour:{updated.Id}", $"{creature}: {updated.Title}", now, ct);
                    }
                    inventory.Invalidate();
                    checks.CheckSoon();
                    return Results.Ok(new TrainActionResponse
                    {
                        Ok = true,
                        Mode = "adopt-improve",
                        BrainName = updated.Id,
                        Output = $"{updated.Title} is now In progress for v{BehaviourVersioning.NextVersion(updated)} and queued for training. {brainName} stays frozen and exportable until the new version is Complete.",
                    });
                }

                var id = BehaviourSkills.MakeId(creature, skill);
                var record = new UniteBehaviourRecord
                {
                    Id = id,
                    Title = title,
                    Creature = creature,
                    Skill = skill,
                    Description = requirements,
                    Importance = 8,
                    Status = BehaviourStatuses.InProgress,
                    Requirements = requirements,
                    HardenExtraTime = true,
                    Queued = true,
                    LatestVersion = 1,
                    BasedOnVersion = 1,
                    UpdatedAt = now,
                };

                var added = await store.AddAsync(record, ct);
                if (added == UniteBehaviourWrite.Unavailable)
                    return Unavailable();
                if (added == UniteBehaviourWrite.Conflict)
                {
                    var (_, conflictRow, conflictEtag) = await store.GetAsync(id, ct);
                    if (conflictRow is null)
                        return Unavailable();
                    var revived = record with { Retired = false };
                    if (await store.ReplaceAsync(revived, conflictEtag, ct) != UniteBehaviourWrite.Ok)
                        return Unavailable();
                }

                var frozenV1 = new BehaviourVersionDto
                {
                    Version = 1,
                    PolicySha256 = (request.PolicySha256 ?? "").Trim(),
                    BrainName = brainName,
                    RunId = brainName,
                    Target = TrainingTargets.Cloud,
                    Requirements = $"Adopted published brain {brainName}",
                    ApprovedAt = now,
                    Result = new BehaviourCandidateDto
                    {
                        RunId = brainName,
                        PolicySha256 = (request.PolicySha256 ?? "").Trim(),
                        Target = TrainingTargets.Cloud,
                        MeetsContract = true,
                        Tier = "portable",
                        ProducedAt = now,
                    },
                };
                await store.AddVersionAsync(id, frozenV1, ct);

                if (factoryCloud.IsEnabled)
                {
                    await factoryCloud.RecordAttemptResetAsync(creature, skill, now, ct);
                    await factoryCloud.EnqueuePriorityFrontAsync($"behaviour:{id}", $"{creature}: {title}", now, ct);
                }
                if (local.RepoRoot is { } root)
                    FactoryPriorities.EnqueueFront(root, $"behaviour:{id}", now, $"{creature}: {title}");
                inventory.Invalidate();
                checks.CheckSoon();

                return Results.Ok(new TrainActionResponse
                {
                    Ok = true,
                    Mode = "adopt-improve",
                    BrainName = id,
                    Output = $"Adopted {brainName} as v1 and opened {title} v2 in progress (queued for training). {brainName} stays frozen and exportable until v2 is Complete.",
                });
            })
            .WithName("AdoptAndImproveBrain")
            .RequireSameOrigin();

        // ── Watch (slice 5): a candidate's brain for the live player, straight from its run (archive or brain store fallback) ──
        behaviours.MapGet("/{id}/candidates/{sha}/{kind}", async (string id, string sha, string kind, UniteBehaviourStore store,
                GcpTrainingService cloud, BehaviourLaptopTrainer laptop, UniteRunArchive runArchive, UniteBrainStore brains, CancellationToken ct) =>
            {
                if (kind is not ("onnx" or "sidecar") || sha.Length != 64 || !sha.All(char.IsAsciiHexDigitLower))
                    return Results.NotFound();
                if ((await store.ListCandidatesAsync(id, ct))?.FirstOrDefault(c => c.PolicySha256 == sha) is not { } candidate)
                    return Results.NotFound();

                var file = kind == "onnx" ? "policy.onnx" : "policy.json";
                var bytes = candidate.Target == TrainingTargets.Cloud
                    ? await cloud.ReadRunBytesAsync(candidate.RunId, file, ct)
                    : await laptop.ReadRunBytesAsync(candidate.RunId, file, ct);
                if (bytes is null && runArchive.IsEnabled && BehaviourRunAdoption.IsRunId(candidate.RunId))
                {
                    try
                    {
                        bytes = await runArchive.ReadAsync(candidate.RunId, file, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        bytes = null;
                    }
                }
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
                    : laptop.ReadRunFileAsync(r.Session.RunId, "train_log.csv", ct)));

                // a laptop run's launch.txt holds its own --iters (GPU 102, CPU 3910); a cloud run uses the default schedule
                var launches = await Task.WhenAll(newest.Select(r => r.Session.Target == TrainingTargets.Cloud
                    ? Task.FromResult<string?>(null)
                    : laptop.ReadRunFileAsync(r.Session.RunId, "launch.txt", ct)));
                var rows = newest.Select((r, i) => BehaviourProgress.Build(r.Behaviour, r.Session, logs[i], launches[i])).ToList();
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
                BehaviourPublisher publisher, BrainRepoExporter exporter, UniteCloudCreatures cloudModels, BehaviourAutoPublisher autoPublisher,
                TimeProvider clock, IWebHostEnvironment env, GlobalDataStore data, CancellationToken ct) =>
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
                        AllowedCreatures = t.AllowedCreatures?.ToList(),
                    })],
                };
                var records = await store.ListAsync(ct);
                if (records is null)
                {
                    dto.Note = "The behaviour table cannot be reached right now, so no results can be listed. Try again in a minute.";
                    return Results.Ok(dto);
                }

                var index = exporter.ReadIndex();
                var indexNames = index.Select(b => b.Name).ToList();
                var indexShas = index.Select(b => b.PolicySha256).ToList();
                var activeRecords = records.Where(r => !r.Retired).ToList();
                using var resultsGate = new SemaphoreSlim(8, 8);
                var perBehaviour = await Task.WhenAll(activeRecords.Select(async record =>
                {
                    await resultsGate.WaitAsync(ct);
                    try
                    {
                        var sessionsTask = store.ListSessionsAsync(record.Id, ct);
                        var candidatesTask = store.ListCandidatesAsync(record.Id, ct);
                        var versionsTask = store.ListVersionsAsync(record.Id, ct);
                        await Task.WhenAll(sessionsTask, candidatesTask, versionsTask);

                        var sessions = await RefreshAsync(sessionsTask.Result ?? [], store, cloud, laptop, clock, ct);
                        var candidates = await IngestAsync(record, sessions, candidatesTask.Result ?? [],
                            store, cloud, laptop, clock, env, ct, cloudModels, autoPublisher);
                        return BehaviourResults.Rows(record, sessions, candidates, versionsTask.Result ?? [], indexNames, indexShas).ToList();
                    }
                    finally
                    {
                        resultsGate.Release();
                    }
                }));
                var found = perBehaviour.SelectMany(rows => rows).ToList();

                var newest = found.OrderByDescending(r => r.Row.FinishedAt).Take(MaxResultRows).ToList();
                var logs = await Task.WhenAll(newest.Select(r => r.Row.Result.Target == TrainingTargets.Cloud
                    ? cloud.ReadRunFileAsync(r.Row.Result.RunId, "train_log.csv", ct)
                    : laptop.ReadRunFileAsync(r.Row.Result.RunId, "train_log.csv", ct)));
                var evals = await Task.WhenAll(newest.Select(r => r.Row.Result.Target == TrainingTargets.Cloud
                    ? cloud.ReadRunFileAsync(r.Row.Result.RunId, "eval.json", ct)
                    : laptop.ReadRunFileAsync(r.Row.Result.RunId, "eval.json", ct)));
                for (var i = 0; i < newest.Count; i++)
                {
                    BehaviourResults.AddTraining(newest[i].Row, newest[i].Session, logs[i]);
                    BehaviourResults.AddAccuracy(newest[i].Row, evals[i]);
                }

                // Populate ReportPath from committed run reports index.json when a version didn't record one directly.
                var reportIndexPath = Path.Combine(env.ContentRootPath, "App_Data", "global", "reports", "runs", "index.json");
                if (File.Exists(reportIndexPath))
                {
                    try
                    {
                        await using var rStream = File.OpenRead(reportIndexPath);
                        var reportList = await System.Text.Json.JsonSerializer.DeserializeAsync(
                            rStream, GlobalJsonContext.Default.UniteRunReportListDto, ct);
                        var reports = reportList?.Reports ?? [];
                        if (reports.Count > 0)
                        {
                            foreach (var entry in newest)
                            {
                                var row = entry.Row;
                                if (!string.IsNullOrWhiteSpace(row.ReportPath))
                                    continue;
                                var runId = row.Result.RunId;
                                var match = reports.FirstOrDefault(r =>
                                        !string.IsNullOrWhiteSpace(runId)
                                        && string.Equals(r.Brain, runId, StringComparison.OrdinalIgnoreCase))
                                    ?? reports.FirstOrDefault(r =>
                                        string.Equals(r.Creature, row.Creature, StringComparison.OrdinalIgnoreCase)
                                        && string.Equals(r.Skill, row.Skill, StringComparison.OrdinalIgnoreCase));
                                if (match is not null && !string.IsNullOrWhiteSpace(match.Slug))
                                    row.ReportPath = $"/api/global/reports/runs/{Uri.EscapeDataString(match.Slug)}";
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
                    {
                        // Non-fatal: results still render without report links.
                    }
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
                BrainRepoExporter exporter, UniteHistoryService history, GitHubDeployedAssetsCache ghDeployed, CancellationToken ct) =>
            {
                var targets = exporter.Targets;
                if (BrainExportTargets.Find(request.Repo, targets) is not { } target)
                {
                    return Results.Problem(
                        $"'{request.Repo}' is not an app Copy to apps can write to. Choose one of: {string.Join(", ", targets.Select(t => t.Repo))}.",
                        statusCode: StatusCodes.Status400BadRequest);
                }

                var index = exporter.ReadIndex();
                if (BrainStoreIndex.ExportProblem(index, name) is { } problem)
                    return Results.Problem(problem, statusCode: StatusCodes.Status409Conflict);
                if (!exporter.IsAvailable)
                    return Results.Problem(BrainRepoExporter.NotOnPc, statusCode: StatusCodes.Status409Conflict);

                var brain = BrainStoreIndex.Find(index, name)!;
                if (BrainExportTargets.CreatureNotAllowedReason(target, brain.Creature) is { } disallowed)
                    return Results.Problem(disallowed, statusCode: StatusCodes.Status400BadRequest);
                var exported = await exporter.ExportAsync(brain, target, request.AdoptCreature, request.RunAccept, request.IncludeUe5Presets, ct);
                if (exported.Ok)
                    ghDeployed.Invalidate();
                await history.RecordAsync(HistoryKinds.Export, $"repo:{target.Repo}:{brain.Name}", $"Copied {brain.Name} to {target.Repo}", ct,
                    outcome: exported.Ok ? HistoryOutcomes.Ok : HistoryOutcomes.Failed, creature: brain.Creature,
                    details: [$"Brain: {brain.Name} ({brain.Status})", $"Repo: {target.Repo}", $"SHA-256: {brain.PolicySha256}",
                        request.RunAccept ? "Acceptance check: requested" : ""]);
                return Results.Ok(exported);
            })
            .WithTags("Global")
            .WithName("ExportGlobalBrainToRepo")
            .RequireAuthorization()
            .RequireSameOrigin();

        // Copy model pack directly to a registered UNITE app's GitHub repo (clone, adopt, fetch brains, deploy model, commit & push).
        app.MapPost("/api/global/models/{modelId}/copy-pack", async (string modelId, ModelPackExportRequest request,
                BrainRepoExporter exporter, UniteHistoryService history, GitHubDeployedAssetsCache ghDeployed,
                UniteInventoryService inventory, GlobalDataStore dataStore, CancellationToken ct) =>
            {
                var targets = exporter.Targets;
                if (BrainExportTargets.Find(request.Repo, targets) is not { } target)
                {
                    return Results.Problem(
                        $"'{request.Repo}' is not a registered UNITE app repo. Choose one of: {string.Join(", ", targets.Select(t => t.Repo))}.",
                        statusCode: StatusCodes.Status400BadRequest);
                }
                if (BrainExportTargets.CreatureNotAllowedReason(target, modelId) is { } disallowed)
                    return Results.Problem(disallowed, statusCode: StatusCodes.Status400BadRequest);
                if (request.Brains.Count == 0)
                    return Results.Problem("Select at least one brain to copy in the pack.", statusCode: StatusCodes.Status400BadRequest);
                if (!exporter.IsAvailable)
                    return Results.Problem(BrainRepoExporter.NotOnPc, statusCode: StatusCodes.Status409Conflict);

                var index = exporter.ReadIndex();
                var brains = new List<BrainStoreIndex.Entry>(request.Brains.Count);
                foreach (var name in request.Brains.Distinct(StringComparer.Ordinal))
                {
                    if (BrainStoreIndex.ExportProblem(index, name) is { } problem)
                        return Results.Problem(problem, statusCode: StatusCodes.Status409Conflict);
                    brains.Add(BrainStoreIndex.Find(index, name)!);
                }

                var exported = await exporter.CopyPackToGitHubAsync(modelId, brains, target, request.RunAccept, request.IncludeUe5Presets, request.DryRun, ct);
                if (exported.Ok && !request.DryRun)
                {
                    ghDeployed.Invalidate();
                    inventory.Invalidate();
                    dataStore.InvalidateCache();
                }
                var shas = string.Join(", ", brains.Select(b => b.PolicySha256).Where(s => !string.IsNullOrWhiteSpace(s)));
                await history.RecordAsync(HistoryKinds.Export, $"pack:{target.Repo}:{modelId}",
                    request.DryRun
                        ? $"Dry-run verified {modelId} pack ({brains.Count} brain(s)) for {target.Repo}"
                        : $"Pushed {modelId} pack ({brains.Count} brain(s)) to GitHub ({target.Repo})", ct,
                    outcome: exported.Ok ? HistoryOutcomes.Ok : HistoryOutcomes.Failed, creature: modelId,
                    details: [$"Model: {modelId}", $"Repo: {target.Repo}", $"Brains: {string.Join(", ", brains.Select(b => b.Name))}",
                        shas.Length > 0 ? $"SHA-256: {shas}" : "",
                        request.DryRun ? "Mode: dry-run (no commit/push)" : ""]);
                return Results.Ok(exported);
            })
            .WithTags("Global")
            .WithName("CopyModelPackToGitHub")
            .RequireAuthorization()
            .RequireSameOrigin();

        // Async version of copy-pack: returns 202 immediately and clients poll /copy-pack/jobs/{jobId} so Azure App Service
        // never hits gateway timeouts (502) while ca-unite-tools cold-starts, clones, fetches brains, and pushes.
        app.MapPost("/api/global/models/{modelId}/copy-pack/start", (string modelId, ModelPackExportRequest request,
                BrainRepoExporter exporter, UniteHistoryService history, GitHubDeployedAssetsCache ghDeployed,
                UniteInventoryService inventory, GlobalDataStore dataStore) =>
            {
                var targets = exporter.Targets;
                if (BrainExportTargets.Find(request.Repo, targets) is not { } target)
                {
                    return Results.Problem(
                        $"'{request.Repo}' is not a registered UNITE app repo. Choose one of: {string.Join(", ", targets.Select(t => t.Repo))}.",
                        statusCode: StatusCodes.Status400BadRequest);
                }
                if (BrainExportTargets.CreatureNotAllowedReason(target, modelId) is { } disallowed)
                    return Results.Problem(disallowed, statusCode: StatusCodes.Status400BadRequest);
                if (request.Brains.Count == 0)
                    return Results.Problem("Select at least one brain to copy in the pack.", statusCode: StatusCodes.Status400BadRequest);
                if (!exporter.IsAvailable)
                    return Results.Problem(BrainRepoExporter.NotOnPc, statusCode: StatusCodes.Status409Conflict);

                var index = exporter.ReadIndex();
                var brains = new List<BrainStoreIndex.Entry>(request.Brains.Count);
                foreach (var name in request.Brains.Distinct(StringComparer.Ordinal))
                {
                    if (BrainStoreIndex.ExportProblem(index, name) is { } problem)
                        return Results.Problem(problem, statusCode: StatusCodes.Status409Conflict);
                    brains.Add(BrainStoreIndex.Find(index, name)!);
                }

                var shas = string.Join(", ", brains.Select(b => b.PolicySha256).Where(s => !string.IsNullOrWhiteSpace(s)));
                var job = exporter.StartCopyPackJob(modelId, brains, target, request.RunAccept, request.IncludeUe5Presets, request.DryRun,
                    async exported =>
                    {
                        if (exported.Ok && !request.DryRun)
                        {
                            ghDeployed.Invalidate();
                            inventory.Invalidate();
                            dataStore.InvalidateCache();
                        }
                        await history.RecordAsync(HistoryKinds.Export, $"pack:{target.Repo}:{modelId}",
                            request.DryRun
                                ? $"Dry-run verified {modelId} pack ({brains.Count} brain(s)) for {target.Repo}"
                                : $"Pushed {modelId} pack ({brains.Count} brain(s)) to GitHub ({target.Repo})", CancellationToken.None,
                            outcome: exported.Ok ? HistoryOutcomes.Ok : HistoryOutcomes.Failed, creature: modelId,
                            details: [$"Model: {modelId}", $"Repo: {target.Repo}", $"Brains: {string.Join(", ", brains.Select(b => b.Name))}",
                                shas.Length > 0 ? $"SHA-256: {shas}" : "",
                                request.DryRun ? "Mode: dry-run (no commit/push)" : ""]);
                    });
                return Results.Accepted($"/api/global/models/copy-pack/jobs/{job.JobId}", job);
            })
            .WithTags("Global")
            .WithName("StartCopyModelPackToGitHub")
            .RequireAuthorization()
            .RequireSameOrigin();

        app.MapGet("/api/global/models/copy-pack/jobs/{jobId}", async (string jobId, string? remoteId,
                BrainRepoExporter exporter, GitHubDeployedAssetsCache ghDeployed,
                UniteInventoryService inventory, GlobalDataStore dataStore, CancellationToken ct) =>
            {
                var job = await exporter.GetCopyPackJobAsync(jobId, remoteId, ct);
                if (job is null)
                    return Results.NotFound();
                if (job.State == ModelImportStates.Done && job.Result is { Ok: true })
                {
                    ghDeployed.Invalidate();
                    inventory.Invalidate();
                    dataStore.InvalidateCache();
                }
                return Results.Ok(job);
            })
            .WithTags("Global")
            .WithName("GetCopyModelPackJob")
            .RequireAuthorization();

        // The last acceptance check of a brain for one app (Step 6): accept_app.py's verdict, and its filmed rollout. PC only;
        // the brain and repo are looked up in the store index and the target list, never used as paths. No check yet is
        // 204, not 404: picking a repo on Step 6 asks every time, and that is not an error.
        app.MapGet("/api/global/brains/{name}/acceptance", (string name, string? repo, BrainRepoExporter exporter) =>
                exporter.ReadAcceptance(name, repo ?? "") is { } verdict ? Results.Ok(verdict) : Results.NoContent())
            .WithTags("Global")
            .WithName("GetGlobalBrainAcceptance")
            .RequireAuthorization();

        app.MapGet("/api/global/brains/{name}/acceptance/clip", (string name, string? repo, BrainRepoExporter exporter) =>
                exporter.AcceptanceClip(name, repo ?? "") is { } clip ? Results.File(clip, "image/gif") : Results.NotFound())
            .WithTags("Global")
            .WithName("GetGlobalBrainAcceptanceClip")
            .RequireAuthorization();

        // Delete one non-deployed published brain, or all non-deployed brains without a local model.
        app.MapDelete("/api/global/brains/orphans", async (TrainingWiper wiper, CancellationToken ct) =>
                ToResult(await wiper.DeleteOrphanBrainsAsync(ct)))
            .WithTags("Global")
            .WithName("DeleteOrphanGlobalBrains")
            .RequireAuthorization()
            .RequireSameOrigin();

        // Portable offline UNITE pack download (.zip): works from Azure or local PC without needing direct repo access.
        app.MapGet("/api/global/models/{modelId}/download-pack", async (string modelId, string? brains,
                BrainRepoExporter exporter, UniteBrainStore brainStore, UniteCloudCreatures cloudModels,
                UniteHistoryService history, IWebHostEnvironment env, CancellationToken ct) =>
            {
                if (!BehaviourIds.IsValid(modelId))
                    return Results.Problem($"'{modelId}' is not a valid UNITE model id.", statusCode: StatusCodes.Status400BadRequest);

                var index = exporter.ReadIndex();
                var requestedNames = string.IsNullOrWhiteSpace(brains)
                    ? []
                    : brains.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Distinct(StringComparer.Ordinal)
                        .ToList();

                var selectedBrains = (requestedNames.Count > 0
                        ? requestedNames.Select(n => BrainStoreIndex.Find(index, n)).Where(e => e is not null).Cast<BrainStoreIndex.Entry>()
                        : index.Where(e => string.Equals(e.Creature, modelId, StringComparison.OrdinalIgnoreCase)))
                    .Where(e => string.Equals(e.Creature, modelId, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                await using var ms = new MemoryStream();
                var addedFiles = 0;
                using (var archive = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
                {
                    // 1. Creature package files (local repo first, then cloud creature store).
                    var creatureRoot = UnitePaths.CreaturesRoot(env.ContentRootPath);
                    var creatureDir = creatureRoot is null ? null : Path.Combine(creatureRoot, modelId);
                    if (creatureDir is not null && Directory.Exists(creatureDir))
                    {
                        foreach (var rel in CoreCreatureFiles)
                        {
                            var full = Path.Combine(creatureDir, rel);
                            if (!File.Exists(full))
                                continue;
                            var entry = archive.CreateEntry($"creature/{modelId}/{rel}", System.IO.Compression.CompressionLevel.Optimal);
                            await using var entryStream = entry.Open();
                            await using var fileStream = File.OpenRead(full);
                            await fileStream.CopyToAsync(entryStream, ct);
                            addedFiles++;
                        }
                    }
                    else if (cloudModels.IsEnabled)
                    {
                        foreach (var rel in CoreCreatureFiles)
                        {
                            var bytes = await cloudModels.GetFileAsync(modelId, "files", rel, ct);
                            if (bytes is null)
                                continue;
                            var entry = archive.CreateEntry($"creature/{modelId}/{rel}", System.IO.Compression.CompressionLevel.Optimal);
                            await using var entryStream = entry.Open();
                            await entryStream.WriteAsync(bytes, ct);
                            addedFiles++;
                        }
                    }

                    // 2. Selected brains (ONNX + sidecar + card from shared blob store).
                    var packagedBrains = new List<string>();
                    foreach (var brain in selectedBrains)
                    {
                        var sha = brain.PolicySha256;
                        if (string.IsNullOrWhiteSpace(sha))
                            continue;
                        var anyForBrain = false;
                        foreach (var file in PackBrainFiles)
                        {
                            var blobName = $"{modelId}/{sha}/{file}";
                            byte[]? bytes = null;
                            try
                            {
                                bytes = await brainStore.GetAsync(blobName, ct);
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                bytes = null;
                            }
                            if (bytes is null)
                                continue;
                            var entry = archive.CreateEntry($"brains/{brain.Name}/{file}", System.IO.Compression.CompressionLevel.Optimal);
                            await using var entryStream = entry.Open();
                            await entryStream.WriteAsync(bytes, ct);
                            addedFiles++;
                            anyForBrain = true;
                        }
                        if (anyForBrain)
                            packagedBrains.Add(brain.Name);
                    }

                    // 3. Always include a plain-text README / manifest inside the archive.
                    var manifestText = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        modelId,
                        exportedAtUtc = DateTimeOffset.UtcNow,
                        brainsRequested = selectedBrains.Select(b => b.Name).ToArray(),
                        brainsBundled = packagedBrains,
                        note = "Place creature/<modelId>/ into unite/creatures/ and brains/<name>/ into unite/brains/ of any UNITE v4 consumer app.",
                    }, PackManifestJsonOptions);
                    var manifestEntry = archive.CreateEntry("unite-pack-manifest.json", System.IO.Compression.CompressionLevel.Optimal);
                    await using (var writer = new StreamWriter(manifestEntry.Open()))
                        await writer.WriteAsync(manifestText);
                }

                if (addedFiles == 0 && selectedBrains.Count == 0)
                    return Results.Problem($"No downloadable creature or brain files were found for '{modelId}'.", statusCode: StatusCodes.Status404NotFound);

                await history.RecordAsync(HistoryKinds.Export, $"zip:{modelId}",
                    $"Downloaded {modelId} UNITE zip pack ({selectedBrains.Count} brain(s))", ct,
                    creature: modelId,
                    details: [$"Model: {modelId}", $"Brains: {string.Join(", ", selectedBrains.Select(b => b.Name))}", $"Files bundled: {addedFiles}"]);

                return Results.File(ms.ToArray(), "application/zip", $"{modelId}-unite-pack.zip");
            })
            .WithTags("Global")
            .WithName("DownloadModelPackZip")
            .RequireAuthorization();

        app.MapDelete("/api/global/brains/{key}", async (string key, bool? force, TrainingWiper wiper,
                UniteInventoryService inventory, GlobalDataStore dataStore, CancellationToken ct) =>
            {
                var outcome = await wiper.DeletePublishedBrainAsync(key, force: force == true, ct);
                if (outcome.Result is not null)
                {
                    dataStore.InvalidateCache();
                    inventory.Invalidate();
                }
                return ToResult(outcome);
            })
            .WithTags("Global")
            .WithName("DeleteGlobalBrain")
            .RequireAuthorization()
            .RequireSameOrigin();

    }
}
