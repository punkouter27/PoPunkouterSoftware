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
    private const string AzureOnlyFactoryMessage =
        "Software Factory is managed only on the live Azure site (https://app-popunkoutersoftware2.azurewebsites.net/global/factory) so localhost never interferes with Azure.";

    internal static WebApplication MapGlobalFactoryEndpoints(this WebApplication app)
    {
        // A missing or bad status file is an empty state (HasRun = false), never an error.
        // Localhost never pushes local state to Azure Blob or spawns background factory checks; both hosts read Azure's cloud state when enabled.
        app.MapGet("/api/global/factory", async (LocalTrainingService local, UniteFactoryCloudStore cloud, ComputeBackendService compute,
                UniteBehaviourStore store, UniteRunArchive runArchive, TimeProvider clock,
                IWebHostEnvironment env, CancellationToken ct) =>
            {
                if (cloud.IsEnabled)
                {
                    var cloudStatus = await BuildCloudStatusAsync(cloud, compute, ct, contentRoot: env.ContentRootPath);
                    await PruneStaleBehavioursAsync(cloudStatus, store, null, cloud, clock.GetUtcNow(), ct);
                    await OverlayCloudColabProgressAsync(cloudStatus, runArchive, clock.GetUtcNow(), ct);
                    return Results.Ok(cloudStatus);
                }

                if (local.RepoRoot is { } root)
                {
                    var status = FactoryStatusReader.ReadFile(root);
                    await OverlayCloudColabProgressAsync(status, runArchive, clock.GetUtcNow(), ct);
                    status.ComputeBackends = compute.GetComputeBackends();
                    status.ColabUsage = compute.GetColabUsage();
                    status.CloudCredits = CloudCreditsReader.Read(env.ContentRootPath, root);
                    return Results.Ok(status);
                }

                return Results.Ok(FactoryStatusReader.ReadFile(null));
            })
            .WithTags("Global")
            .WithName("GetGlobalFactory")
            .RequireAuthorization();

        // The owner's order for the work list. Azure-only: localhost never writes or syncs factory priorities.
        app.MapPost("/api/global/factory/priorities", async (FactoryPrioritiesRequest body, LocalTrainingService local,
                UniteFactoryCloudStore cloud, ComputeBackendService compute, TimeProvider clock, CancellationToken ct) =>
            {
                if (local.RepoRoot is not null)
                    return Problem(AzureOnlyFactoryMessage, StatusCodes.Status409Conflict);
                if (!cloud.IsEnabled)
                    return Problem("Azure Blob Storage is not enabled on this host.", StatusCodes.Status409Conflict);

                var now = clock.GetUtcNow();
                var current = await BuildCloudStatusAsync(cloud, compute, ct);
                var (_, labels) = await cloud.ReadPrioritiesAsync(ct);
                var knownCloud = current.Queue.Select(q => q.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
                var problemsCloud = FactoryPriorities.Validate(body?.Order, knownCloud);
                if (problemsCloud.Count > 0)
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["order"] = [.. problemsCloud.Take(10)] });
                var (ok, savedCloud, err) = await cloud.SavePrioritiesAsync(body!.Order, now, labels, ct);
                if (!ok)
                    return Problem(err ?? "Could not save the order.", StatusCodes.Status503ServiceUnavailable);
                return Results.Ok(savedCloud ?? new FactoryPrioritiesDto());
            })
            .WithTags("Global")
            .WithName("SaveGlobalFactoryPriorities")
            .RequireAuthorization()
            .RequireSameOrigin()
            .ProducesValidationProblem();

        // Pause/resume and auto-create switches. Azure-only so localhost never overrides the live factory.
        app.MapPost("/api/global/factory/pause", async (FactoryPauseRequest body, LocalTrainingService local,
                UniteFactoryCloudStore cloud, ComputeBackendService compute, TimeProvider clock, CancellationToken ct) =>
            {
                if (local.RepoRoot is not null)
                    return Problem(AzureOnlyFactoryMessage, StatusCodes.Status409Conflict);
                if (!cloud.IsEnabled)
                    return Problem("Factory switches require Azure Blob Storage.", StatusCodes.Status409Conflict);

                var now = clock.GetUtcNow();
                var (ok, updatedNode, err) = await cloud.UpdateControlsAsync(node =>
                {
                    if (body?.Paused is { } p)
                        FactoryControls.ApplyPaused(node, p, now);
                    if (body?.AutoCreate is { } ac)
                        FactoryControls.ApplyAutoCreate(node, ac, now);
                }, ct);
                if (!ok)
                    return Problem(err ?? "Could not save factory switches.", StatusCodes.Status503ServiceUnavailable);
                return Results.Ok(await BuildCloudStatusAsync(cloud, compute, ct, updatedNode));
            })
            .WithTags("Global")
            .WithName("PauseGlobalFactory")
            .RequireAuthorization()
            .RequireSameOrigin();

        app.MapPost("/api/global/factory/stop-all", async (LocalTrainingService local, UniteFactoryCloudStore cloud,
                GcpTrainingService gcp, ComputeBackendService compute, TimeProvider clock, CancellationToken ct) =>
            {
                if (local.RepoRoot is not null)
                    return Problem(AzureOnlyFactoryMessage, StatusCodes.Status409Conflict);
                if (!cloud.IsEnabled)
                    return Problem("Stopping everything requires Azure Blob Storage.", StatusCodes.Status409Conflict);

                var now = clock.GetUtcNow();
                var (ok, updatedNode, err) = await cloud.UpdateControlsAsync(node =>
                {
                    FactoryControls.ApplyPaused(node, true, now);
                    FactoryControls.ApplyAutoCreate(node, false, now);
                }, ct);
                if (!ok)
                    return Problem(err ?? "Could not save factory switches.", StatusCodes.Status503ServiceUnavailable);
                var cloudStatus = await BuildCloudStatusAsync(cloud, compute, ct, updatedNode);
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
            })
            .WithTags("Global")
            .WithName("StopAllGlobalFactory")
            .RequireAuthorization()
            .RequireSameOrigin();

        app.MapPost("/api/global/factory/devices", async (FactoryDevicesRequest body, LocalTrainingService local,
                UniteFactoryCloudStore cloud, ComputeBackendService compute, TimeProvider clock, CancellationToken ct) =>
            {
                if (local.RepoRoot is not null)
                    return Problem(AzureOnlyFactoryMessage, StatusCodes.Status409Conflict);
                if (!cloud.IsEnabled)
                    return Problem("Compute options require Azure Blob Storage.", StatusCodes.Status409Conflict);

                // Azure never enables physical laptop CPU/GPU backends.
                var cleaned = (body?.Devices ?? [])
                    .Where(d => ComputeBackendIds.CloudOnly.Contains(d, StringComparer.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(d => Array.IndexOf(ComputeBackendIds.CloudOnly, d.ToLowerInvariant()))
                    .ToList();
                var now = clock.GetUtcNow();
                var (ok, updatedNode, err) = await cloud.UpdateControlsAsync(
                    node => FactoryControls.ApplyDevices(node, cleaned, now), ct);
                if (!ok)
                    return Problem(err ?? "Could not save compute options.", StatusCodes.Status503ServiceUnavailable);
                return Results.Ok(await BuildCloudStatusAsync(cloud, compute, ct, updatedNode));
            })
            .WithTags("Global")
            .WithName("SetGlobalFactoryDevices")
            .RequireAuthorization()
            .RequireSameOrigin();

        app.MapPost("/api/global/factory/requests/{id}/answer", async (string id, FactoryAnswerRequest body, LocalTrainingService local,
                UniteFactoryCloudStore cloud, ComputeBackendService compute, TimeProvider clock, CancellationToken ct) =>
            {
                if (local.RepoRoot is not null)
                    return Problem(AzureOnlyFactoryMessage, StatusCodes.Status409Conflict);
                if (!FactoryCharacters.IsValidRequestId(id))
                    return Problem("That request id is not valid.", StatusCodes.Status400BadRequest);
                var answer = body?.Answer?.Trim() ?? "";
                if (answer.Length is 0 or > FactoryControls.MaxAnswer)
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["answer"] = [$"Write an answer of 1 to {FactoryControls.MaxAnswer} characters."] });
                if (!cloud.IsEnabled)
                    return Problem("Answers require Azure Blob Storage.", StatusCodes.Status409Conflict);

                var now = clock.GetUtcNow();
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
                return Results.Ok(await BuildCloudStatusAsync(cloud, compute, ct, updatedNode));
            })
            .WithTags("Global")
            .WithName("AnswerGlobalFactoryRequest")
            .RequireAuthorization()
            .RequireSameOrigin()
            .ProducesValidationProblem();

        // Centralized requests live in Azure Blob Storage (_factory/requests.json).
        app.MapPost("/api/global/factory/requests", async (FactoryAddRequestDto body, LocalTrainingService local,
                UniteFactoryCloudStore cloud, ComputeBackendService compute, TimeProvider clock, CancellationToken ct) =>
            {
                if (local.RepoRoot is not null)
                    return Problem(AzureOnlyFactoryMessage, StatusCodes.Status409Conflict);
                if (!cloud.IsEnabled)
                    return Problem("Requests require Azure Blob Storage.", StatusCodes.Status409Conflict);

                var now = clock.GetUtcNow();
                var existingStatus = await cloud.ReadAsync(ct);
                var existingIds = existingStatus?.Requests.Select(r => r.Id).OfType<string>().ToHashSet(StringComparer.Ordinal)
                    ?? new HashSet<string>(StringComparer.Ordinal);
                var (ok, _, validationErrors, updatedRequests, err) = await cloud.AddRequestAsync(body, existingIds, now, ct);
                if (validationErrors.Count > 0)
                    return Results.ValidationProblem(validationErrors);
                if (!ok)
                    return Problem(err ?? "Could not save the request.", StatusCodes.Status503ServiceUnavailable);
                return Results.Ok(await BuildCloudStatusAsync(cloud, compute, ct, requestsOverride: updatedRequests));
            })
            .WithTags("Global")
            .WithName("AddGlobalFactoryRequest")
            .RequireAuthorization()
            .RequireSameOrigin()
            .ProducesValidationProblem();

        // Remove a request by id from Azure Blob Storage (_factory/requests.json).
        app.MapDelete("/api/global/factory/requests/{id}", async (string id, LocalTrainingService local,
                UniteFactoryCloudStore cloud, ComputeBackendService compute, CancellationToken ct) =>
            {
                if (local.RepoRoot is not null)
                    return Problem(AzureOnlyFactoryMessage, StatusCodes.Status409Conflict);
                if (!FactoryCharacters.IsValidRequestId(id))
                    return Problem("That request id is not valid.", StatusCodes.Status400BadRequest);
                if (!cloud.IsEnabled)
                    return Problem("Requests require Azure Blob Storage.", StatusCodes.Status409Conflict);
                var (ok, removed, remaining, err) = await cloud.RemoveRequestAsync(id, ct);
                if (!ok)
                    return Problem(err ?? "Could not delete the request.", StatusCodes.Status503ServiceUnavailable);
                if (!removed)
                    return Problem("No request with that id.", StatusCodes.Status404NotFound);
                return Results.Ok(await BuildCloudStatusAsync(cloud, compute, ct, requestsOverride: remaining));
            })
            .WithTags("Global")
            .WithName("DeleteGlobalFactoryRequest")
            .RequireAuthorization()
            .RequireSameOrigin();

        // Queue a check signal in Azure Blob Storage. Azure-only so localhost never spawns local cycles.
        app.MapPost("/api/global/factory/check", async (LocalTrainingService local, UniteFactoryCloudStore cloud,
                ComputeBackendService compute, TimeProvider clock, CancellationToken ct) =>
            {
                if (local.RepoRoot is not null)
                    return Problem(AzureOnlyFactoryMessage, StatusCodes.Status409Conflict);
                if (!cloud.IsEnabled)
                    return Problem("Azure Blob Storage is not enabled on this host.", StatusCodes.Status409Conflict);
                var now = clock.GetUtcNow();
                var (ok, err) = await cloud.RequestCheckAsync(now, ct);
                if (!ok)
                    return Problem(err ?? "Could not request a factory check.", StatusCodes.Status503ServiceUnavailable);
                return Results.Ok(await BuildCloudStatusAsync(cloud, compute, ct, checkRequestedAtOverride: now));
            })
            .WithTags("Global")
            .WithName("CheckGlobalFactoryNow")
            .RequireAuthorization()
            .RequireSameOrigin();

        // Start or restart a stopped/failed behavior through the Software Factory (Azure-only).
        app.MapPost("/api/global/factory/restart", async (FactoryRestartRequest body, UniteBehaviourStore store,
                LocalTrainingService local, UniteFactoryCloudStore cloud, ComputeBackendService compute, TimeProvider clock, CancellationToken ct) =>
            {
                if (local.RepoRoot is not null)
                    return Problem(AzureOnlyFactoryMessage, StatusCodes.Status409Conflict);
                if (!cloud.IsEnabled)
                    return Problem("Azure Blob Storage is not enabled on this host.", StatusCodes.Status409Conflict);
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

                var canonicalId = $"behaviour:{record.Id}";
                var (existingPriorities, existingLabels) = await cloud.ReadPrioritiesAsync(ct);
                var nextOrder = new List<string> { canonicalId };
                if (existingPriorities?.Order is { Count: > 0 } prev)
                {
                    nextOrder.AddRange(prev.Where(x => !string.Equals(x, canonicalId, StringComparison.OrdinalIgnoreCase)));
                }
                var nextLabels = new Dictionary<string, string>(existingLabels, StringComparer.Ordinal)
                {
                    [canonicalId] = $"{UniteCreatures.OrDefault(record.Creature)}: {record.Title}",
                };
                await cloud.RecordAttemptResetAsync(UniteCreatures.OrDefault(record.Creature), record.Skill, now, ct);
                await cloud.SavePrioritiesAsync(nextOrder, now, nextLabels, ct);
                if (body?.LaunchNow == true)
                {
                    await cloud.UpdateControlsAsync(node => FactoryControls.ApplyPaused(node, false, now), ct);
                }
                await cloud.RequestCheckAsync(now, ct);
                return Results.Ok(await BuildCloudStatusAsync(cloud, compute, ct, checkRequestedAtOverride: now));
            })
            .WithTags("Global")
            .WithName("RestartGlobalFactoryBehaviour")
            .RequireAuthorization()
            .RequireSameOrigin();

        app.MapPost("/api/global/factory/register-scheduler", () =>
                Problem(AzureOnlyFactoryMessage, StatusCodes.Status409Conflict))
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

        app.MapPost("/api/global/factory/prepare-batch", () =>
                Problem(AzureOnlyFactoryMessage, StatusCodes.Status409Conflict))
            .WithTags("Global")
            .WithName("PrepareGlobalFactoryBatch")
            .RequireAuthorization()
            .RequireSameOrigin();
        return app;
    }

    private static async Task<FactoryStatusDto> BuildCloudStatusAsync(
        UniteFactoryCloudStore cloud,
        ComputeBackendService compute,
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
        var resetsTask = cloud.ReadAttemptResetsAsync(ct);
        await Task.WhenAll(statusTask, controlsTask, prioritiesTask, requestsTask, checkTask, resetsTask);

        var remote = (await statusTask) ?? FactoryStatusReader.ReadFile(null);
        var controlsNode = await controlsTask;
        var (priorities, labels) = await prioritiesTask;
        var cloudRequests = await requestsTask;
        var deletedRequestIds = await cloud.ReadDeletedRequestIdsAsync(ct);
        var checkRequestedAt = await checkTask;
        var attemptResets = await resetsTask;
        FactoryStatusReader.ApplyCloudOverlay(remote, controlsNode, priorities, labels, cloudRequests, checkRequestedAt, attemptResets, deletedRequestIds);

        // Azure-managed factory is cloud-only: strip laptop CPU/GPU from controls, compute chips, and idle lanes.
        var savedDevices = controlsNode is null ? null : FactoryControls.Parse(controlsNode).Devices;
        IReadOnlyList<string> cloudDevices = savedDevices is null
            ? ComputeBackendIds.CloudOnly
            : [.. savedDevices.Where(d => !ComputeBackendIds.IsLocal(d))];
        remote.ComputeBackends = compute.GetComputeBackends(enabledDevicesOverride: cloudDevices)
            .Where(b => !ComputeBackendIds.IsLocal(b.Id))
            .ToList();
        remote.Factory.Lanes.RemoveAll(l => ComputeBackendIds.IsLocal(l.Id) && l.BusyUntil is null);
        remote.ColabUsage = compute.GetColabUsage();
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

        var liveById = records
            .Where(r => !r.Retired)
            .ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);
        var liveIds = liveById.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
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

        // Enrich cloud-synthesized priority queue rows with creature/skill from the live behaviour store,
        // and revive gave_up rows that were explicitly reopened via Improve/Retrain in UniteBehaviours Table Storage.
        foreach (var q in status.Queue)
        {
            if (!string.IsNullOrWhiteSpace(q.Behaviour) && liveById.TryGetValue(q.Behaviour, out var rec))
            {
                if (string.IsNullOrWhiteSpace(q.Creature))
                    q.Creature = UniteCreatures.OrDefault(rec.Creature);
                if (string.IsNullOrWhiteSpace(q.Skill))
                    q.Skill = rec.Skill;
                if (string.IsNullOrWhiteSpace(q.Title))
                    q.Title = rec.Title;
                if (string.Equals(q.Status, "gave_up", StringComparison.OrdinalIgnoreCase)
                    && rec.Status == BehaviourStatuses.InProgress
                    && rec.LatestVersion is > 0
                    && rec.Queued
                    && !status.Results.Any(r =>
                        string.Equals(r.Behaviour, rec.Id, StringComparison.OrdinalIgnoreCase)
                        && r.FinishedAt is { } fin && fin >= rec.UpdatedAt))
                {
                    q.Status = "queued";
                    q.Attempts = 0;
                }
            }
        }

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
