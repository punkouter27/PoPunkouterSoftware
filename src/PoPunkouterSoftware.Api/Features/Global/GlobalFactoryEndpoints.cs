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
        app.MapGet("/api/global/factory", async (LocalTrainingService local, UniteFactoryCloudStore cloud, BenchmarkService benchmarks, CancellationToken ct) =>
            {
                if (local.RepoRoot is { } root)
                {
                    var status = FactoryStatusReader.ReadFile(root);
                    status.ComputeBackends = benchmarks.GetComputeBackends();
                    status.ColabUsage = benchmarks.GetColabUsage();
                    if (status.HasRun && cloud.IsEnabled)
                        _ = cloud.PublishIfChangedAsync(root, CancellationToken.None);
                    return Results.Ok(status);
                }

                var remote = await cloud.ReadAsync(ct) ?? FactoryStatusReader.ReadFile(null);
                remote.ComputeBackends = benchmarks.GetComputeBackends();
                remote.ColabUsage = benchmarks.GetColabUsage();
                return Results.Ok(remote);
            })
            .WithTags("Global")
            .WithName("GetGlobalFactory")
            .RequireAuthorization();

        // The owner's order for the work list. Writes only priorities.json; the factory reads it on its next cycle.
        app.MapPost("/api/global/factory/priorities", (FactoryPrioritiesRequest body, LocalTrainingService local, FactoryCheckRunner checks,
                TimeProvider clock) =>
            {
                if (local.RepoRoot is not { } root)
                    return Problem("The order can only be saved when the site runs on your PC.", StatusCodes.Status409Conflict);
                var known = FactoryStatusReader.ReadFile(root).Queue.Select(q => q.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
                var problems = FactoryPriorities.Validate(body?.Order, known);
                if (problems.Count > 0)
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["order"] = [.. problems.Take(10)] });
                var saved = FactoryPriorities.Save(root, body!.Order, clock.GetUtcNow()) ?? new FactoryPrioritiesDto();
                checks.CheckSoon(); // the start times follow the new order
                return Results.Ok(saved);
            })
            .WithTags("Global")
            .WithName("SaveGlobalFactoryPriorities")
            .RequireAuthorization()
            .RequireSameOrigin()
            .ProducesValidationProblem();

        // Owner 2026-12-15: everything from the website, no command line. Pause/resume, auto-create, answers, compute pool, and "check now".
        app.MapPost("/api/global/factory/pause", (FactoryPauseRequest body, LocalTrainingService local, FactoryCheckRunner checks, BenchmarkService benchmarks, TimeProvider clock) =>
            {
                if (local.RepoRoot is not { } root)
                    return Problem("Factory switches can only be changed when the site runs on your PC.", StatusCodes.Status409Conflict);
                var now = clock.GetUtcNow();
                if (body?.Paused is { } paused)
                    FactoryControls.SetPaused(root, paused, now);
                if (body?.AutoCreate is { } autoCreate)
                    FactoryControls.SetAutoCreate(root, autoCreate, now);
                if (body?.Paused == false)
                    _ = checks.Start();
                var status = FactoryStatusReader.ReadFile(root);
                status.ComputeBackends = benchmarks.GetComputeBackends();
                status.ColabUsage = benchmarks.GetColabUsage();
                return Results.Ok(status);
            })
            .WithTags("Global")
            .WithName("PauseGlobalFactory")
            .RequireAuthorization()
            .RequireSameOrigin();

        app.MapPost("/api/global/factory/devices", (FactoryDevicesRequest body, LocalTrainingService local, BenchmarkService benchmarks, TimeProvider clock) =>
            {
                if (local.RepoRoot is not { } root)
                    return Problem("Compute options can only be changed when the site runs on your PC.", StatusCodes.Status409Conflict);
                var cleaned = (body?.Devices ?? [])
                    .Where(d => ComputeBackendIds.Ordered.Contains(d, StringComparer.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(d => Array.IndexOf(ComputeBackendIds.Ordered, d.ToLowerInvariant()))
                    .ToList();
                FactoryControls.SetDevices(root, cleaned, clock.GetUtcNow());
                var status = FactoryStatusReader.ReadFile(root);
                status.ComputeBackends = benchmarks.GetComputeBackends();
                status.ColabUsage = benchmarks.GetColabUsage();
                return Results.Ok(status);
            })
            .WithTags("Global")
            .WithName("SetGlobalFactoryDevices")
            .RequireAuthorization()
            .RequireSameOrigin();

        app.MapPost("/api/global/factory/requests/{id}/answer", (string id, FactoryAnswerRequest body, LocalTrainingService local, TimeProvider clock) =>
            {
                if (!FactoryCharacters.IsValidRequestId(id))
                    return Problem("That request id is not valid.", StatusCodes.Status400BadRequest);
                if (local.RepoRoot is not { } root)
                    return Problem("Answers can only be sent when the site runs on your PC.", StatusCodes.Status409Conflict);
                var answer = body?.Answer?.Trim() ?? "";
                if (answer.Length is 0 or > FactoryControls.MaxAnswer)
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["answer"] = [$"Write an answer of 1 to {FactoryControls.MaxAnswer} characters."] });
                var ask = FactoryStatusReader.ReadFile(root).Requests.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
                if (ask is null)
                    return Problem("No request with that id.", StatusCodes.Status404NotFound);
                if (string.Equals(ask.Kind, "asset", StringComparison.Ordinal))
                    return Problem("That request needs a mesh: add it on UNITE Home (Add model).", StatusCodes.Status400BadRequest);
                FactoryControls.SetAnswer(root, id, answer, clock.GetUtcNow());
                return Results.Ok(FactoryStatusReader.ReadFile(root));
            })
            .WithTags("Global")
            .WithName("AnswerGlobalFactoryRequest")
            .RequireAuthorization()
            .RequireSameOrigin()
            .ProducesValidationProblem();

        // Centralized requests live in scripts/global/unite_factory.json (PoPunkouterSoftware).
        app.MapPost("/api/global/factory/requests", (FactoryAddRequestDto body, LocalTrainingService local, TimeProvider clock) =>
            {
                if (local.RepoRoot is not { } root)
                    return Problem("Requests can only be added when the site runs on your PC.", StatusCodes.Status409Conflict);
                var (_, errors) = FactoryCharter.AddRequest(root, body, clock.GetUtcNow());
                if (errors.Count > 0)
                    return Results.ValidationProblem(errors);
                return Results.Ok(FactoryStatusReader.ReadFile(root));
            })
            .WithTags("Global")
            .WithName("AddGlobalFactoryRequest")
            .RequireAuthorization()
            .RequireSameOrigin()
            .ProducesValidationProblem();

        // One factory cycle now, like the scheduled task: the same script and the Python it last ran with.
        app.MapPost("/api/global/factory/check", (LocalTrainingService local, FactoryCheckRunner checks) =>
            {
                if (local.RepoRoot is not { } root)
                    return Problem("A check can only run when the site runs on your PC.", StatusCodes.Status409Conflict);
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

    private static IResult Problem(string detail, int status) => Results.Problem(detail, statusCode: status);
}
