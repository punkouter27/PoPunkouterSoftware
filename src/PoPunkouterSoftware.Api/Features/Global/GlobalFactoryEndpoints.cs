using System.Text.Json.Nodes;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// <c>GET /api/global/factory</c>: what the UNITE training factory is doing now and did recently (owner 2026-12-14), and the
/// owner's order, pause, answers and requests. The site never edits status.json; the factory reads the owner's files on its
/// next cycle. Meshes and behaviours are added on UNITE Home (<see cref="FactoryCharacters"/> hands a new model over).
/// </summary>
internal static class GlobalFactoryEndpoints
{
    internal static WebApplication MapGlobalFactoryEndpoints(this WebApplication app)
    {
        // A missing or bad status file is an empty state (HasRun = false), never an error.
        // On the owner's PC, reads local status.json and mirrors changes to Azure Blob Storage; on Azure, reads that mirror.
        app.MapGet("/api/global/factory", async (LocalTrainingService local, UniteFactoryCloudStore cloud, BenchmarkService benchmarks,
                FactoryCheckRunner checks, UniteBehaviourStore store, UniteRunArchive runArchive, TimeProvider clock,
                IWebHostEnvironment env, CancellationToken ct) =>
            {
                if (local.RepoRoot is { } root)
                {
                    var status = FactoryStatusReader.ReadFile(root);
                    await PruneStaleBehavioursAsync(status, store, root, cloud, clock.GetUtcNow(), ct);
                    await OverlayCloudColabProgressAsync(status, runArchive, clock.GetUtcNow(), ct);
                    status.ComputeBackends = benchmarks.GetComputeBackends();
                    status.ColabUsage = benchmarks.GetColabUsage();
                    status.CloudCredits = CloudCreditsReader.Read(env.ContentRootPath, root);
                    if (cloud.IsEnabled)
                    {
                        if (status.HasRun)
                            _ = cloud.PublishIfChangedAsync(root, CancellationToken.None);
                        _ = cloud.SyncFromCloudIfDueAsync(root, CancellationToken.None, () => checks.CheckSoon());
                    }
                    return Results.Ok(status);
                }

                var cloudStatus = await BuildCloudStatusAsync(cloud, benchmarks, ct, contentRoot: env.ContentRootPath);
                await PruneStaleBehavioursAsync(cloudStatus, store, null, cloud, clock.GetUtcNow(), ct);
                await OverlayCloudColabProgressAsync(cloudStatus, runArchive, clock.GetUtcNow(), ct);
                return Results.Ok(cloudStatus);
            })
            .WithTags("Global")
            .WithName("GetGlobalFactory")
            .RequireAuthorization();

        // The owner's order for the work list. Writes priorities.json (locally or via Azure Blob Storage).
        app.MapPost("/api/global/factory/priorities", async (FactoryPrioritiesRequest body, LocalTrainingService local,
                UniteFactoryCloudStore cloud, BenchmarkService benchmarks, FactoryCheckRunner checks,
                TimeProvider clock, CancellationToken ct) =>
            {
                var now = clock.GetUtcNow();
                if (local.RepoRoot is not { } root)
                {
                    if (!cloud.IsEnabled)
                        return Problem("The order can only be saved when the site runs on your PC.", StatusCodes.Status409Conflict);
                    var current = await BuildCloudStatusAsync(cloud, benchmarks, ct);
                    var (_, labels) = await cloud.ReadPrioritiesAsync(ct);
                    var knownCloud = current.Queue.Select(q => q.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
                    var problemsCloud = FactoryPriorities.Validate(body?.Order, knownCloud);
                    if (problemsCloud.Count > 0)
                        return Results.ValidationProblem(new Dictionary<string, string[]> { ["order"] = [.. problemsCloud.Take(10)] });
                    var (ok, savedCloud, err) = await cloud.SavePrioritiesAsync(body!.Order, now, labels, ct);
                    if (!ok)
                        return Problem(err ?? "Could not save the order.", StatusCodes.Status503ServiceUnavailable);
                    return Results.Ok(savedCloud ?? new FactoryPrioritiesDto());
                }

                var known = FactoryStatusReader.ReadFile(root).Queue.Select(q => q.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
                var problems = FactoryPriorities.Validate(body?.Order, known);
                if (problems.Count > 0)
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["order"] = [.. problems.Take(10)] });
                var saved = FactoryPriorities.Save(root, body!.Order, now) ?? new FactoryPrioritiesDto();
                if (cloud.IsEnabled)
                    _ = cloud.PublishPrioritiesAsync(root, now, CancellationToken.None);
                checks.CheckSoon(); // the start times follow the new order
                return Results.Ok(saved);
            })
            .WithTags("Global")
            .WithName("SaveGlobalFactoryPriorities")
            .RequireAuthorization()
            .RequireSameOrigin()
            .ProducesValidationProblem();

        // Owner 2026-12-15: everything from the website, no command line. Pause/resume, auto-create, answers, compute pool, and "check now".
        app.MapPost("/api/global/factory/pause", async (FactoryPauseRequest body, LocalTrainingService local,
                UniteFactoryCloudStore cloud, FactoryCheckRunner checks, BenchmarkService benchmarks,
                TimeProvider clock, CancellationToken ct) =>
            {
                var now = clock.GetUtcNow();
                if (local.RepoRoot is not { } root)
                {
                    if (!cloud.IsEnabled)
                        return Problem("Factory switches require Azure Blob Storage or running the site on your PC.", StatusCodes.Status409Conflict);
                    var (ok, updatedNode, err) = await cloud.UpdateControlsAsync(node =>
                    {
                        if (body?.Paused is { } p)
                            FactoryControls.ApplyPaused(node, p, now);
                        if (body?.AutoCreate is { } ac)
                            FactoryControls.ApplyAutoCreate(node, ac, now);
                    }, ct);
                    if (!ok)
                        return Problem(err ?? "Could not save factory switches.", StatusCodes.Status503ServiceUnavailable);
                    return Results.Ok(await BuildCloudStatusAsync(cloud, benchmarks, ct, updatedNode));
                }

                if (body is { Paused: false, AutoCreate: true })
                {
                    FactoryControls.StartGo(root, now);
                }
                else
                {
                    if (body?.Paused is { } paused)
                        FactoryControls.SetPaused(root, paused, now);
                    if (body?.AutoCreate is { } autoCreate)
                        FactoryControls.SetAutoCreate(root, autoCreate, now);
                }
                if (body?.Paused == false)
                    _ = checks.Start();
                if (cloud.IsEnabled)
                    _ = cloud.PublishControlsAsync(root, CancellationToken.None);
                var status = FactoryStatusReader.ReadFile(root);
                status.ComputeBackends = benchmarks.GetComputeBackends();
                status.ColabUsage = benchmarks.GetColabUsage();
                return Results.Ok(status);
            })
            .WithTags("Global")
            .WithName("PauseGlobalFactory")
            .RequireAuthorization()
            .RequireSameOrigin();

        app.MapPost("/api/global/factory/stop-all", async (LocalTrainingService local, UniteFactoryCloudStore cloud,
                BehaviourLaptopTrainer laptop, GcpTrainingService gcp, BenchmarkService benchmarks,
                FactoryCheckRunner checks, TimeProvider clock, CancellationToken ct) =>
            {
                var now = clock.GetUtcNow();
                if (local.RepoRoot is not { } root)
                {
                    if (!cloud.IsEnabled)
                        return Problem("Stopping everything requires Azure Blob Storage or running the site on your PC.", StatusCodes.Status409Conflict);
                    var (ok, updatedNode, err) = await cloud.UpdateControlsAsync(node =>
                    {
                        FactoryControls.ApplyPaused(node, true, now);
                        FactoryControls.ApplyAutoCreate(node, false, now);
                    }, ct);
                    if (!ok)
                        return Problem(err ?? "Could not save factory switches.", StatusCodes.Status503ServiceUnavailable);
                    var cloudStatus = await BuildCloudStatusAsync(cloud, benchmarks, ct, updatedNode);
                    foreach (var run in cloudStatus.Training)
                    {
                        if (string.IsNullOrWhiteSpace(run.RunId)
                            || string.Equals(run.Device, "colab_gpu", StringComparison.OrdinalIgnoreCase)
                            || run.Device?.StartsWith("laptop", StringComparison.OrdinalIgnoreCase) == true)
                        {
                            continue;
                        }
                        try { await gcp.RequestStopAsync(run.RunId, ct); } catch (Exception) { /* best effort */ }
                    }
                    return Results.Ok(cloudStatus);
                }

                FactoryControls.StopAll(root, now);
                if (cloud.IsEnabled)
                    _ = cloud.PublishControlsAsync(root, CancellationToken.None);
                checks.CancelRunning();

                if (laptop.ActiveRunId() is { } activeLaptopRun)
                    laptop.RequestStop(activeLaptopRun);

                var current = FactoryStatusReader.ReadFile(root);
                foreach (var run in current.Training)
                {
                    if (string.IsNullOrWhiteSpace(run.RunId))
                        continue;
                    if (run.RunId.StartsWith("factory_colab_", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(run.Device, "colab_gpu", StringComparison.OrdinalIgnoreCase))
                    {
                        benchmarks.TryStopColabRun(run.RunId);
                    }
                    else if (run.Device?.StartsWith("laptop", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        laptop.RequestStop(run.RunId);
                    }
                    else
                    {
                        try { await gcp.RequestStopAsync(run.RunId, ct); } catch (Exception) { /* best effort */ }
                    }
                }

                var status = FactoryStatusReader.ReadFile(root);
                status.Factory.CycleRunning = false;
                status.ComputeBackends = benchmarks.GetComputeBackends();
                status.ColabUsage = benchmarks.GetColabUsage();
                return Results.Ok(status);
            })
            .WithTags("Global")
            .WithName("StopAllGlobalFactory")
            .RequireAuthorization()
            .RequireSameOrigin();

        app.MapPost("/api/global/factory/devices", async (FactoryDevicesRequest body, LocalTrainingService local,
                UniteFactoryCloudStore cloud, BenchmarkService benchmarks, TimeProvider clock, CancellationToken ct) =>
            {
                var cleaned = (body?.Devices ?? [])
                    .Where(d => ComputeBackendIds.Ordered.Contains(d, StringComparer.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(d => Array.IndexOf(ComputeBackendIds.Ordered, d.ToLowerInvariant()))
                    .ToList();
                var now = clock.GetUtcNow();
                if (local.RepoRoot is not { } root)
                {
                    if (!cloud.IsEnabled)
                        return Problem("Compute options can only be changed when the site runs on your PC.", StatusCodes.Status409Conflict);
                    var (ok, updatedNode, err) = await cloud.UpdateControlsAsync(
                        node => FactoryControls.ApplyDevices(node, cleaned, now), ct);
                    if (!ok)
                        return Problem(err ?? "Could not save compute options.", StatusCodes.Status503ServiceUnavailable);
                    return Results.Ok(await BuildCloudStatusAsync(cloud, benchmarks, ct, updatedNode));
                }

                FactoryControls.SetDevices(root, cleaned, now);
                if (cloud.IsEnabled)
                    _ = cloud.PublishControlsAsync(root, CancellationToken.None);
                var status = FactoryStatusReader.ReadFile(root);
                status.ComputeBackends = benchmarks.GetComputeBackends();
                status.ColabUsage = benchmarks.GetColabUsage();
                return Results.Ok(status);
            })
            .WithTags("Global")
            .WithName("SetGlobalFactoryDevices")
            .RequireAuthorization()
            .RequireSameOrigin();

        app.MapPost("/api/global/factory/requests/{id}/answer", async (string id, FactoryAnswerRequest body, LocalTrainingService local,
                UniteFactoryCloudStore cloud, BenchmarkService benchmarks, TimeProvider clock, CancellationToken ct) =>
            {
                if (!FactoryCharacters.IsValidRequestId(id))
                    return Problem("That request id is not valid.", StatusCodes.Status400BadRequest);
                var answer = body?.Answer?.Trim() ?? "";
                if (answer.Length is 0 or > FactoryControls.MaxAnswer)
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["answer"] = [$"Write an answer of 1 to {FactoryControls.MaxAnswer} characters."] });
                var now = clock.GetUtcNow();
                if (local.RepoRoot is not { } root)
                {
                    if (!cloud.IsEnabled)
                        return Problem("Answers can only be sent when the site runs on your PC.", StatusCodes.Status409Conflict);
                    var cloudStatus = await cloud.ReadAsync(ct);
                    var askCloud = cloudStatus?.Requests.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
                    if (askCloud is null)
                        return Problem("No request with that id.", StatusCodes.Status404NotFound);
                    if (string.Equals(askCloud.Kind, "asset", StringComparison.Ordinal))
                        return Problem("That request needs a mesh: add it on UNITE Home (Add model).", StatusCodes.Status400BadRequest);
                    var (ok, updatedNode, err) = await cloud.UpdateControlsAsync(
                        node => FactoryControls.ApplyAnswer(node, id, answer, now), ct);
                    if (!ok)
                        return Problem(err ?? "Could not save the answer.", StatusCodes.Status503ServiceUnavailable);
                    return Results.Ok(await BuildCloudStatusAsync(cloud, benchmarks, ct, updatedNode));
                }

                var ask = FactoryStatusReader.ReadFile(root).Requests.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
                if (ask is null)
                    return Problem("No request with that id.", StatusCodes.Status404NotFound);
                if (string.Equals(ask.Kind, "asset", StringComparison.Ordinal))
                    return Problem("That request needs a mesh: add it on UNITE Home (Add model).", StatusCodes.Status400BadRequest);
                FactoryControls.SetAnswer(root, id, answer, now);
                if (cloud.IsEnabled)
                    _ = cloud.PublishControlsAsync(root, CancellationToken.None);
                return Results.Ok(FactoryStatusReader.ReadFile(root));
            })
            .WithTags("Global")
            .WithName("AnswerGlobalFactoryRequest")
            .RequireAuthorization()
            .RequireSameOrigin()
            .ProducesValidationProblem();

        // Centralized requests live in scripts/global/unite_factory.json (and _factory/requests.json in Azure Blob Storage).
        app.MapPost("/api/global/factory/requests", async (FactoryAddRequestDto body, LocalTrainingService local,
                UniteFactoryCloudStore cloud, BenchmarkService benchmarks, TimeProvider clock, CancellationToken ct) =>
            {
                var now = clock.GetUtcNow();
                if (local.RepoRoot is not { } root)
                {
                    if (!cloud.IsEnabled)
                        return Problem("Requests can only be added when the site runs on your PC.", StatusCodes.Status409Conflict);
                    var existingStatus = await cloud.ReadAsync(ct);
                    var existingIds = existingStatus?.Requests.Select(r => r.Id).OfType<string>().ToHashSet(StringComparer.Ordinal)
                        ?? new HashSet<string>(StringComparer.Ordinal);
                    var (ok, _, validationErrors, updatedRequests, err) = await cloud.AddRequestAsync(body, existingIds, now, ct);
                    if (validationErrors.Count > 0)
                        return Results.ValidationProblem(validationErrors);
                    if (!ok)
                        return Problem(err ?? "Could not save the request.", StatusCodes.Status503ServiceUnavailable);
                    return Results.Ok(await BuildCloudStatusAsync(cloud, benchmarks, ct, requestsOverride: updatedRequests));
                }

                var (_, errors) = FactoryCharter.AddRequest(root, body, now);
                if (errors.Count > 0)
                    return Results.ValidationProblem(errors);
                return Results.Ok(FactoryStatusReader.ReadFile(root));
            })
            .WithTags("Global")
            .WithName("AddGlobalFactoryRequest")
            .RequireAuthorization()
            .RequireSameOrigin()
            .ProducesValidationProblem();

        // Remove a request by id from unite_factory.json and/or Azure Blob Storage (_factory/requests.json).
        app.MapDelete("/api/global/factory/requests/{id}", async (string id, LocalTrainingService local,
                UniteFactoryCloudStore cloud, BenchmarkService benchmarks, CancellationToken ct) =>
            {
                if (!FactoryCharacters.IsValidRequestId(id))
                    return Problem("That request id is not valid.", StatusCodes.Status400BadRequest);
                if (local.RepoRoot is not { } root)
                {
                    if (!cloud.IsEnabled)
                        return Problem("Requests can only be deleted when the site runs on your PC or Azure Blob Storage is enabled.", StatusCodes.Status409Conflict);
                    var (ok, removed, remaining, err) = await cloud.RemoveRequestAsync(id, ct);
                    if (!ok)
                        return Problem(err ?? "Could not delete the request.", StatusCodes.Status503ServiceUnavailable);
                    if (!removed)
                        return Problem("No request with that id.", StatusCodes.Status404NotFound);
                    return Results.Ok(await BuildCloudStatusAsync(cloud, benchmarks, ct, requestsOverride: remaining));
                }

                var localRemoved = FactoryCharter.RemoveRequest(root, id);
                if (cloud.IsEnabled)
                    _ = cloud.RemoveRequestAsync(id, CancellationToken.None);
                if (!localRemoved)
                    return Problem("No request with that id.", StatusCodes.Status404NotFound);
                return Results.Ok(FactoryStatusReader.ReadFile(root));
            })
            .WithTags("Global")
            .WithName("DeleteGlobalFactoryRequest")
            .RequireAuthorization()
            .RequireSameOrigin();

        // One factory cycle now, like the scheduled task (or queues a check signal in Azure Blob Storage for the PC).
        app.MapPost("/api/global/factory/check", async (LocalTrainingService local, UniteFactoryCloudStore cloud,
                BenchmarkService benchmarks, FactoryCheckRunner checks, TimeProvider clock, CancellationToken ct) =>
            {
                if (local.RepoRoot is not { } root)
                {
                    if (!cloud.IsEnabled)
                        return Problem("A check can only run when the site runs on your PC.", StatusCodes.Status409Conflict);
                    var now = clock.GetUtcNow();
                    var (ok, err) = await cloud.RequestCheckAsync(now, ct);
                    if (!ok)
                        return Problem(err ?? "Could not request a factory check.", StatusCodes.Status503ServiceUnavailable);
                    return Results.Ok(await BuildCloudStatusAsync(cloud, benchmarks, ct, checkRequestedAtOverride: now));
                }

                var (_, problem, code) = checks.Start();
                if (problem is not null)
                    return Problem(problem, code);
                var status = FactoryStatusReader.ReadFile(root);
                status.Factory.CycleRunning = true;
                return Results.Ok(status);
            })
            .WithTags("Global")
            .WithName("CheckGlobalFactoryNow")
            .RequireAuthorization()
            .RequireSameOrigin();

        // Start or restart a stopped/failed behavior through the Software Factory (resets retries, puts at #1, triggers check).
        app.MapPost("/api/global/factory/restart", async (FactoryRestartRequest body, UniteBehaviourStore store,
                LocalTrainingService local, UniteFactoryCloudStore cloud, BenchmarkService benchmarks, FactoryCheckRunner checks, TimeProvider clock, CancellationToken ct) =>
            {
                if (local.RepoRoot is not { } root)
                    return Problem("Training can only be started or restarted when the site runs on your PC.", StatusCodes.Status409Conflict);
                var now = clock.GetUtcNow();
                var id = body?.BehaviourId?.Trim() ?? "";
                if (!BehaviourIds.IsValid(id))
                    return Problem("That behavior id is not valid.", StatusCodes.Status400BadRequest);
                var (found, record, etag) = await store.GetAsync(id, ct);
                if (found == UniteBehaviourWrite.Missing)
                    return Problem($"There is no behavior '{id}'.", StatusCodes.Status404NotFound);
                if (record is null)
                    return Problem("Could not reach the behavior store.", StatusCodes.Status503ServiceUnavailable);
                if (record.Status == BehaviourStatuses.Complete)
                    return Problem($"'{record.Title}' is already Complete.", StatusCodes.Status409Conflict);
                if (!record.Queued)
                {
                    var queued = await store.ReplaceAsync(record with { Queued = true, UpdatedAt = now }, etag, ct);
                    if (queued != UniteBehaviourWrite.Ok)
                        return Problem("Could not update the behavior queue state. Try again.", StatusCodes.Status503ServiceUnavailable);
                }

                var creature = UniteCreatures.OrDefault(record.Creature);
                FactoryStatusReader.ResetBehaviourAttempts(root, creature, record.Skill);
                var existing = FactoryStatusReader.ReadFile(root).Queue.FirstOrDefault(q =>
                    string.Equals(q.Behaviour, record.Id, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(q.Id, $"behaviour:{record.Id}", StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(q.Creature, creature, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(q.Skill, record.Skill, StringComparison.OrdinalIgnoreCase)));
                var canonicalId = existing?.Id is { Length: > 0 } qid && FactoryPriorities.IsValidId(qid)
                    ? qid
                    : $"behaviour:{record.Id}";
                var aliases = new List<string>
                {
                    $"behaviour:{record.Id}",
                    $"character:{creature}-{record.Skill}",
                    $"behaviour:{creature}_{record.Skill}",
                };
                if (existing is not null)
                    aliases.AddRange(FactoryStatusReader.QueueAliases(existing));
                FactoryPriorities.EnqueueFront(root, canonicalId, now, record.Title, aliases);
                if (body?.LaunchNow == true)
                {
                    if (FactoryControls.Read(root).Paused)
                    {
                        FactoryControls.SetPaused(root, false, now);
                        if (cloud.IsEnabled)
                            _ = cloud.PublishControlsAsync(root, CancellationToken.None);
                    }
                    var (_, startProblem, _) = checks.Start();
                    if (startProblem is not null)
                        checks.CheckSoon();
                }
                else
                {
                    checks.CheckSoon();
                }

                var status = FactoryStatusReader.ReadFile(root);
                status.ComputeBackends = benchmarks.GetComputeBackends();
                status.ColabUsage = benchmarks.GetColabUsage();
                return Results.Ok(status);
            })
            .WithTags("Global")
            .WithName("RestartGlobalFactoryBehaviour")
            .RequireAuthorization()
            .RequireSameOrigin();

        app.MapPost("/api/global/factory/register-scheduler", async (LocalTrainingService local, CancellationToken ct) =>
            {
                if (local.RepoRoot is not { } root)
                    return Problem("Registering the factory scheduler requires running on your PC.", StatusCodes.Status409Conflict);
                if (!OperatingSystem.IsWindows())
                    return Problem("Windows Scheduled Tasks are only supported on Windows.", StatusCodes.Status409Conflict);
                var py = UniteToolRunner.FindLocalRobottrainPython(root) ?? "python";
                var script = Path.Combine(root, "scripts", "global", "unite_factory.py");
                var res = await ProcessRunner.RunAsync(py, [script, "register"], workingDirectory: root, timeout: TimeSpan.FromSeconds(15), ct: ct);
                GlobalBehaviourEndpoints.InvalidateLocalHostPreflightCache();
                var text = string.IsNullOrWhiteSpace(res.Stdout) ? res.Stderr : res.Stdout;
                return Results.Ok(new TrainActionResponse
                {
                    Ok = res.Succeeded,
                    Mode = "preflight",
                    Output = string.IsNullOrWhiteSpace(text)
                        ? (res.Succeeded ? "Registered 'PoPunkouterSoftware UNITE factory' scheduled task." : "Could not register scheduled task.")
                        : text.Trim(),
                });
            })
            .WithTags("Global")
            .WithName("RegisterGlobalFactoryScheduler")
            .RequireAuthorization()
            .RequireSameOrigin();

        app.MapPost("/api/global/factory/disable-ac-sleep", async (LocalTrainingService local, CancellationToken ct) =>
            {
                if (local.RepoRoot is null)
                    return Problem("Changing Windows power settings requires running on your PC.", StatusCodes.Status409Conflict);
                if (!OperatingSystem.IsWindows())
                    return Problem("AC sleep guard is only supported on Windows.", StatusCodes.Status409Conflict);
                var res = await ProcessRunner.RunAsync("powercfg", ["/change", "standby-timeout-ac", "0"], timeout: TimeSpan.FromSeconds(10), ct: ct);
                GlobalBehaviourEndpoints.InvalidateLocalHostPreflightCache();
                var text = string.IsNullOrWhiteSpace(res.Stdout) ? res.Stderr : res.Stdout;
                return Results.Ok(new TrainActionResponse
                {
                    Ok = res.Succeeded,
                    Mode = "preflight",
                    Output = string.IsNullOrWhiteSpace(text)
                        ? (res.Succeeded ? "Disabled Windows AC sleep (set standby-timeout-ac to Never)." : "Could not update AC sleep setting.")
                        : text.Trim(),
                });
            })
            .WithTags("Global")
            .WithName("DisableGlobalFactoryAcSleep")
            .RequireAuthorization()
            .RequireSameOrigin();

        app.MapPost("/api/global/factory/prepare-batch", async (FactoryBatchRequest? body, GlobalDataStore data,
                UniteBehaviourStore store, BehaviourLaptopTrainer laptop, LocalTrainingService local,
                UniteFactoryCloudStore cloud, BenchmarkService benchmarks, FactoryCheckRunner checks,
                TimeProvider clock, CancellationToken ct) =>
            {
                if (local.RepoRoot is not { } root)
                    return Problem("Preparing a training batch requires running on your PC.", StatusCodes.Status409Conflict);

                var targetHours = Math.Clamp(body?.Hours ?? 10, 1, 24);
                var now = clock.GetUtcNow();
                var existingRecords = await store.ListAsync(ct);
                if (existingRecords is null)
                    return Problem("Could not reach the behaviour store.", StatusCodes.Status503ServiceUnavailable);

                var dynamicSkills = (await store.ListSkillsAsync(ct) ?? []).Select(s => s.ToSkillDto()).ToList();
                var creatureKinds = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                foreach (var c in data.LoadUnite().Creatures)
                {
                    if (BehaviourIds.IsValid(c.Id))
                        creatureKinds.TryAdd(c.Id, string.IsNullOrWhiteSpace(c.Kind) ? null : c.Kind);
                }
                var creaturesRoot = UnitePaths.CreaturesRoot(Path.Combine(root, "src", "PoPunkouterSoftware.Api"));
                if (creaturesRoot is not null && Directory.Exists(creaturesRoot))
                {
                    foreach (var dir in Directory.EnumerateDirectories(creaturesRoot))
                    {
                        var id = Path.GetFileName(dir);
                        var contract = Path.Combine(dir, "contract.json");
                        if (!BehaviourIds.IsValid(id) || !File.Exists(contract))
                            continue;
                        string? kind = null;
                        try
                        {
                            using var doc = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(contract, ct));
                            if (doc.RootElement.TryGetProperty("kind", out var kEl) && kEl.ValueKind == System.Text.Json.JsonValueKind.String)
                                kind = kEl.GetString();
                        }
                        catch (System.Text.Json.JsonException)
                        {
                            // Keep null kind.
                        }
                        creatureKinds[id] = kind;
                    }
                }

                var nonRetired = existingRecords.Where(r => !r.Retired).ToList();
                var existingPairs = nonRetired
                    .Select(r => (Creature: UniteCreatures.OrDefault(r.Creature), Skill: r.Skill))
                    .ToHashSet();
                var takenIds = nonRetired.Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var runnable = nonRetired
                    .Where(r => r.Status != BehaviourStatuses.Complete && !BehaviourSkills.NeedsCode(r.Skill, dynamicSkills))
                    .ToList();

                const int maxBatchBehaviours = 5;
                static int SkillOrder(string skill) => skill switch
                {
                    "stand" => 0,
                    "walk" or "walk_slow" or "footwork" or "crawl" or "crawl_patrol" or "trot" or "run" or "scuttle" => 1,
                    "hold_centre" => 3,
                    _ => 2,
                };

                string[] candidateSkills = ["stand", "walk", "walk_slow", "footwork", "hold_centre"];
                var targetCreature = runnable
                    .OrderByDescending(r => laptop.UsesGpu(r.Skill, dynamicSkills))
                    .ThenBy(r => SkillOrder(r.Skill))
                    .ThenByDescending(r => r.Importance)
                    .ThenBy(r => UniteCreatures.OrDefault(r.Creature), StringComparer.Ordinal)
                    .Select(r => UniteCreatures.OrDefault(r.Creature))
                    .FirstOrDefault()
                    ?? creatureKinds
                        .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                        .Where(kv => candidateSkills.Any(s => BehaviourSkills.Find(s, dynamicSkills) is not null && BehaviourSkills.Fits(s, kv.Value, dynamicSkills)))
                        .Select(kv => kv.Key)
                        .FirstOrDefault();

                if (targetCreature is not null)
                    runnable = runnable.Where(r => string.Equals(UniteCreatures.OrDefault(r.Creature), targetCreature, StringComparison.OrdinalIgnoreCase)).ToList();

                double ItemHours(UniteBehaviourRecord r) =>
                    TrainingSchedule.EstimateRunHours(laptop.UsesGpu(r.Skill, dynamicSkills), quick: false, r.Skill, minTrainingHours: r.MinTrainingHours) + 0.15;

                var estimatedHours = runnable.Sum(ItemHours);
                if (targetCreature is not null)
                {
                    var kind = creatureKinds.GetValueOrDefault(targetCreature);
                    foreach (var skill in candidateSkills)
                    {
                        if (runnable.Count >= maxBatchBehaviours || estimatedHours >= targetHours)
                            break;
                        var skillMeta = BehaviourSkills.Find(skill, dynamicSkills);
                        if (skillMeta is null)
                            continue;
                        if (existingPairs.Contains((targetCreature, skill)) || !BehaviourSkills.Fits(skill, kind, dynamicSkills))
                            continue;
                        var bid = BehaviourSkills.MakeId(targetCreature, skill);
                        if (takenIds.Contains(bid))
                            continue;
                        var title = skill.Replace('_', ' ');
                        if (title.Length > 0)
                            title = char.ToUpperInvariant(title[0]) + title[1..];
                        var record = new UniteBehaviourRecord
                        {
                            Id = bid,
                            Title = title,
                            Creature = targetCreature,
                            Skill = skill,
                            Description = "Added by Prepare batch.",
                            Importance = 5,
                            Status = BehaviourStatuses.NotTrained,
                            Requirements = skillMeta.Label,
                            Queued = true,
                            UpdatedAt = now,
                        };
                        var write = await store.AddAsync(record, ct);
                        if (write != UniteBehaviourWrite.Ok)
                            continue;
                        takenIds.Add(bid);
                        existingPairs.Add((targetCreature, skill));
                        runnable.Add(record);
                        estimatedHours += ItemHours(record);
                    }
                }

                var ordered = runnable
                    .OrderByDescending(r => laptop.UsesGpu(r.Skill, dynamicSkills))
                    .ThenBy(r => SkillOrder(r.Skill))
                    .ThenByDescending(r => r.Importance)
                    .ThenBy(r => r.Creature, StringComparer.Ordinal)
                    .ThenBy(r => r.Skill, StringComparer.Ordinal)
                    .Take(maxBatchBehaviours)
                    .ToList();

                foreach (var r in ordered)
                {
                    if (!r.Queued)
                    {
                        var (foundExisting, current, etag) = await store.GetAsync(r.Id, ct);
                        if (foundExisting == UniteBehaviourWrite.Ok && current is not null && !current.Queued)
                            await store.ReplaceAsync(current with { Queued = true, UpdatedAt = now }, etag, ct);
                    }
                    FactoryStatusReader.ResetBehaviourAttempts(root, UniteCreatures.OrDefault(r.Creature), r.Skill);
                }

                var orderedIds = ordered.Select(r => $"behaviour:{r.Id}").ToList();
                var labels = ordered.ToDictionary(
                    r => $"behaviour:{r.Id}",
                    r => $"{UniteCreatures.OrDefault(r.Creature)}: {r.Title}",
                    StringComparer.Ordinal);
                FactoryPriorities.Save(root, orderedIds, now, labels);
                FactoryControls.SetPaused(root, true, now);
                FactoryControls.SetAutoCreate(root, false, now);
                if (cloud.IsEnabled)
                {
                    _ = cloud.PublishControlsAsync(root, CancellationToken.None);
                    _ = cloud.PublishPrioritiesAsync(root, now, CancellationToken.None);
                }
                checks.CheckSoon();

                var status = FactoryStatusReader.ReadFile(root);
                status.ComputeBackends = benchmarks.GetComputeBackends();
                status.ColabUsage = benchmarks.GetColabUsage();
                return Results.Ok(status);
            })
            .WithTags("Global")
            .WithName("PrepareGlobalFactoryBatch")
            .RequireAuthorization()
            .RequireSameOrigin();
        return app;
    }

    private static async Task<FactoryStatusDto> BuildCloudStatusAsync(
        UniteFactoryCloudStore cloud,
        BenchmarkService benchmarks,
        CancellationToken ct,
        JsonObject? controlsOverride = null,
        JsonArray? requestsOverride = null,
        DateTimeOffset? checkRequestedAtOverride = null,
        string? contentRoot = null)
    {
        var statusTask = cloud.ReadAsync(ct);
        var controlsTask = controlsOverride is not null ? Task.FromResult<JsonObject?>(controlsOverride) : cloud.ReadControlsAsync(ct);
        var prioritiesTask = cloud.ReadPrioritiesAsync(ct);
        var requestsTask = requestsOverride is not null ? Task.FromResult<JsonArray?>(requestsOverride) : cloud.ReadRequestsAsync(ct);
        var checkTask = checkRequestedAtOverride is not null ? Task.FromResult<DateTimeOffset?>(checkRequestedAtOverride) : cloud.ReadCheckRequestAsync(ct);
        await Task.WhenAll(statusTask, controlsTask, prioritiesTask, requestsTask, checkTask);

        var remote = (await statusTask) ?? FactoryStatusReader.ReadFile(null);
        var controlsNode = await controlsTask;
        var (priorities, labels) = await prioritiesTask;
        var cloudRequests = await requestsTask;
        var checkRequestedAt = await checkTask;
        FactoryStatusReader.ApplyCloudOverlay(remote, controlsNode, priorities, labels, cloudRequests, checkRequestedAt);
        remote.ComputeBackends = benchmarks.GetComputeBackends(
            enabledDevicesOverride: controlsNode is null ? null : FactoryControls.Parse(controlsNode).Devices);
        remote.ColabUsage = benchmarks.GetColabUsage();
        remote.CloudCredits = CloudCreditsReader.Read(contentRoot);
        return remote;
    }

    private static async Task PruneStaleBehavioursAsync(
        FactoryStatusDto status,
        UniteBehaviourStore store,
        string? repoRoot,
        UniteFactoryCloudStore cloud,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var records = await store.ListAsync(ct);
        if (records is null)
            return;

        var liveIds = records.Where(r => !r.Retired).Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var activeBehaviours = status.Training
            .Select(t => t.Behaviour)
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        bool IsStale(string? id)
        {
            if (string.IsNullOrWhiteSpace(id) || !id.StartsWith("behaviour:", StringComparison.OrdinalIgnoreCase))
                return false;
            var behId = id["behaviour:".Length..];
            return !liveIds.Contains(behId) && !activeBehaviours.Contains(behId);
        }

        status.Queue.RemoveAll(q => IsStale(q.Id) || (!string.IsNullOrWhiteSpace(q.Behaviour) && !liveIds.Contains(q.Behaviour) && !activeBehaviours.Contains(q.Behaviour)));

        if (status.Priorities is { Order.Count: > 0 } priorities && priorities.Order.Any(IsStale))
        {
            var cleaned = priorities.Order.Where(id => !IsStale(id)).ToList();
            priorities.Order = cleaned;
            priorities.UpdatedAt = now;
            if (repoRoot is not null)
            {
                FactoryPriorities.Save(repoRoot, cleaned, now);
                if (cloud.IsEnabled)
                    _ = cloud.PublishPrioritiesAsync(repoRoot, now, CancellationToken.None);
            }
            else if (cloud.IsEnabled)
            {
                _ = cloud.SavePrioritiesAsync(cleaned, now, null, CancellationToken.None);
            }
        }
    }

    private static async Task OverlayCloudColabProgressAsync(
        FactoryStatusDto status,
        UniteRunArchive runArchive,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!runArchive.IsEnabled || status.Training.Count == 0)
            return;

        var colabRuns = status.Training
            .Where(t => string.Equals(t.Device, ComputeBackendIds.ColabGpu, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(t.RunId))
            .ToList();
        if (colabRuns.Count == 0)
            return;

        var ttl = TimeSpan.FromSeconds(10);
        var finishedRuns = new System.Collections.Concurrent.ConcurrentBag<(
            FactoryTrainingDto Run,
            Dictionary<string, bool>? Corners,
            DateTimeOffset? EndedAt,
            int? ExitCode)>();

        await Task.WhenAll(colabRuns.Select(async t =>
        {
            var bytes = await runArchive.ReadAsync(t.RunId!, "colab_status.json", ct, maxAge: ttl);
            if (bytes is null || bytes.Length == 0)
                return;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(bytes);
                var root = doc.RootElement;
                if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
                    return;

                var cloudStatus = root.TryGetProperty("status", out var sEl) && sEl.ValueKind == System.Text.Json.JsonValueKind.String
                    ? sEl.GetString() : null;
                if (cloudStatus is not null
                    && (string.Equals(cloudStatus, "finished", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(cloudStatus, "failed", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(cloudStatus, "stopped", StringComparison.OrdinalIgnoreCase)))
                {
                    DateTimeOffset? endedAt = null;
                    if (root.TryGetProperty("ended_at", out var eEl) && eEl.ValueKind == System.Text.Json.JsonValueKind.String
                        && DateTimeOffset.TryParse(eEl.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                            out var parsedEnd))
                    {
                        endedAt = parsedEnd;
                    }
                    int? exitCode = root.TryGetProperty("exit_code", out var ecEl) && ecEl.TryGetInt32(out var ec) ? ec : null;
                    Dictionary<string, bool>? corners = null;
                    var evalBytes = await runArchive.ReadAsync(t.RunId!, "eval.json", ct, maxAge: ttl);
                    if (evalBytes is { Length: > 0 })
                    {
                        try
                        {
                            using var evalDoc = System.Text.Json.JsonDocument.Parse(evalBytes);
                            if (evalDoc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object)
                            {
                                var parsed = new Dictionary<string, bool>(StringComparer.Ordinal);
                                foreach (var prop in evalDoc.RootElement.EnumerateObject())
                                {
                                    if (prop.Value.ValueKind == System.Text.Json.JsonValueKind.Object
                                        && prop.Value.TryGetProperty("pass", out var pEl)
                                        && (pEl.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
                                    {
                                        parsed[prop.Name] = pEl.GetBoolean();
                                    }
                                }
                                if (parsed.Count > 0)
                                    corners = parsed;
                            }
                        }
                        catch (System.Text.Json.JsonException)
                        {
                            // Ignore transient malformed eval blob.
                        }
                    }

                    finishedRuns.Add((t, corners, endedAt, exitCode));
                    return;
                }

                var cloudIter = root.TryGetProperty("iter", out var iEl) && iEl.TryGetInt64(out var iv) ? iv : (long?)null;
                var cloudIters = root.TryGetProperty("iters", out var itEl) && itEl.TryGetInt64(out var itv) ? itv : (long?)null;
                var cloudLine = root.TryGetProperty("last_line", out var lEl) && lEl.ValueKind == System.Text.Json.JsonValueKind.String
                    ? lEl.GetString() : null;

                if (cloudIter is { } ci && ci >= (t.Iter ?? 0))
                {
                    t.Iter = ci;
                    if (cloudIters is { } cis && cis > 0)
                        t.Iters = cis;
                    if (!string.IsNullOrWhiteSpace(cloudLine))
                        t.LastLine = cloudLine;
                    if (t.StartedAt is { } started)
                        t.ElapsedS = Math.Max(0, (now - started).TotalSeconds);
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // Ignore transient malformed status blob.
            }
        }));

        if (finishedRuns.IsEmpty)
            return;

        foreach (var (run, corners, endedAt, _) in finishedRuns)
        {
            status.Training.Remove(run);
            foreach (var q in status.Queue)
            {
                var matches = (!string.IsNullOrWhiteSpace(run.Behaviour) && !string.IsNullOrWhiteSpace(q.Behaviour)
                        && string.Equals(q.Behaviour, run.Behaviour, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrWhiteSpace(run.Creature) && !string.IsNullOrWhiteSpace(run.Skill)
                        && string.Equals(q.Creature, run.Creature, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(q.Skill, run.Skill, StringComparison.OrdinalIgnoreCase));
                if (!matches)
                    continue;
                if (string.Equals(q.Status, "training", StringComparison.OrdinalIgnoreCase))
                    q.Status = "queued";
                if (corners is { Count: > 0 })
                    q.Corners = corners;
            }

            if (corners is { Count: > 0 }
                && !status.Results.Any(r => string.Equals(r.RunId, run.RunId, StringComparison.OrdinalIgnoreCase)))
            {
                var passed = corners.Count(kv => kv.Value);
                var total = corners.Count;
                var failing = corners.Where(kv => !kv.Value)
                    .Select(kv => kv.Key)
                    .OrderBy(k => k, StringComparer.Ordinal)
                    .ToList();
                status.Results.Insert(0, new FactoryResultDto
                {
                    RunId = run.RunId,
                    Behaviour = run.Behaviour,
                    Skill = run.Skill,
                    FinishedAt = endedAt ?? now,
                    CornersPassed = passed,
                    CornersTotal = total,
                    Failing = failing,
                    Verdict = passed == total ? "promote" : "retry",
                    Summary = failing.Count == 0
                        ? $"{passed}/{total} conditions passed"
                        : $"{passed}/{total} conditions; failing {string.Join(", ", failing)}",
                });
            }
        }

        if (status.Training.Count == 0
            && string.Equals(status.Factory.Mode, "training", StringComparison.OrdinalIgnoreCase))
        {
            status.Factory.Mode = status.Factory.Paused ? "paused" : "idle";
        }
    }

    private static IResult Problem(string detail, int status) => Results.Problem(detail, statusCode: status);
}
