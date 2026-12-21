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
        app.MapGet("/api/global/factory", async (LocalTrainingService local, UniteFactoryCloudStore cloud, BenchmarkService benchmarks, FactoryCheckRunner checks, CancellationToken ct) =>
            {
                if (local.RepoRoot is { } root)
                {
                    var status = FactoryStatusReader.ReadFile(root);
                    status.ComputeBackends = benchmarks.GetComputeBackends();
                    status.ColabUsage = benchmarks.GetColabUsage();
                    if (cloud.IsEnabled)
                    {
                        if (status.HasRun)
                            _ = cloud.PublishIfChangedAsync(root, CancellationToken.None);
                        _ = cloud.SyncFromCloudIfDueAsync(root, CancellationToken.None, () => checks.CheckSoon());
                    }
                    return Results.Ok(status);
                }

                return Results.Ok(await BuildCloudStatusAsync(cloud, benchmarks, ct));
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

                if (body?.Paused is { } paused)
                    FactoryControls.SetPaused(root, paused, now);
                if (body?.AutoCreate is { } autoCreate)
                    FactoryControls.SetAutoCreate(root, autoCreate, now);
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
                LocalTrainingService local, BenchmarkService benchmarks, FactoryCheckRunner checks, TimeProvider clock, CancellationToken ct) =>
            {
                if (local.RepoRoot is not { } root)
                    return Problem("Training can only be started or restarted when the site runs on your PC.", StatusCodes.Status409Conflict);
                var id = body?.BehaviourId?.Trim() ?? "";
                if (!BehaviourIds.IsValid(id))
                    return Problem("That behavior id is not valid.", StatusCodes.Status400BadRequest);
                var (found, record, _) = await store.GetAsync(id, ct);
                if (found == UniteBehaviourWrite.Missing)
                    return Problem($"There is no behavior '{id}'.", StatusCodes.Status404NotFound);
                if (record is null)
                    return Problem("Could not reach the behavior store.", StatusCodes.Status503ServiceUnavailable);
                if (record.Status == BehaviourStatuses.Complete)
                    return Problem($"'{record.Title}' is already Complete.", StatusCodes.Status409Conflict);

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
                FactoryPriorities.EnqueueFront(root, canonicalId, clock.GetUtcNow(), record.Title, aliases);
                checks.CheckSoon();

                var status = FactoryStatusReader.ReadFile(root);
                status.ComputeBackends = benchmarks.GetComputeBackends();
                status.ColabUsage = benchmarks.GetColabUsage();
                return Results.Ok(status);
            })
            .WithTags("Global")
            .WithName("RestartGlobalFactoryBehaviour")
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
        DateTimeOffset? checkRequestedAtOverride = null)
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
        return remote;
    }

    private static IResult Problem(string detail, int status) => Results.Problem(detail, statusCode: status);
}
