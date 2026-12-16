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
        app.MapPost("/api/global/factory/priorities", (FactoryPrioritiesRequest body, LocalTrainingService local, TimeProvider clock) =>
            {
                if (local.RepoRoot is not { } root)
                    return Problem("The order can only be saved when the site runs on your PC.", StatusCodes.Status409Conflict);
                var known = FactoryStatusReader.ReadFile(root).Queue.Select(q => q.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
                var problems = FactoryPriorities.Validate(body?.Order, known);
                if (problems.Count > 0)
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["order"] = [.. problems.Take(10)] });
                return Results.Ok(FactoryPriorities.Save(root, body!.Order, clock.GetUtcNow()) ?? new FactoryPrioritiesDto());
            })
            .WithTags("Global")
            .WithName("SaveGlobalFactoryPriorities")
            .RequireAuthorization()
            .RequireSameOrigin()
            .ProducesValidationProblem();

        // Owner 2026-12-15: everything from the website, no command line. Pause/resume, answers, compute pool, and "check now".
        app.MapPost("/api/global/factory/pause", (FactoryPauseRequest body, LocalTrainingService local, BenchmarkService benchmarks, TimeProvider clock) =>
            {
                if (local.RepoRoot is not { } root)
                    return Problem("The factory can only be paused when the site runs on your PC.", StatusCodes.Status409Conflict);
                FactoryControls.SetPaused(root, body?.Paused ?? false, clock.GetUtcNow());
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

        // Owner 2026-12-15: what each charter app is about and needs, read from its GitHub repo by the site's AI.
        // The factory ranks its queue by it (charter app_scan). GET is the last saved scan; POST scans again (unchanged repos reused).
        app.MapGet("/api/global/factory/app-scan", (AppRepoScanner scanner) => Results.Ok(scanner.Read()))
            .WithTags("Global")
            .WithName("GetGlobalFactoryAppScan")
            .RequireAuthorization();

        app.MapPost("/api/global/factory/app-scan", async (bool? force, AppRepoScanner scanner, LocalTrainingService local, CancellationToken ct) =>
            {
                if (local.RepoRoot is null)
                    return Problem("Apps can only be scanned when the site runs on your PC.", StatusCodes.Status409Conflict);
                if (!scanner.IsAvailable)
                    return Problem("The site's AI is off (FeatureFlags:EnableAiSummary is false).", StatusCodes.Status409Conflict);
                return await scanner.ScanAsync(force ?? false, ct) is { } scan
                    ? Results.Ok(scan)
                    : Problem("A scan is already running. Try again when it finishes.", StatusCodes.Status409Conflict);
            })
            .WithTags("Global")
            .WithName("ScanGlobalFactoryApps")
            .RequireAuthorization()
            .RequireSameOrigin();

        // One factory cycle now, like the scheduled task: the same script and the Python it last ran with.
        app.MapPost("/api/global/factory/check", (LocalTrainingService local, TimeProvider clock, ILoggerFactory logs) =>
            {
                if (local.RepoRoot is not { } root)
                    return Problem("A check can only run when the site runs on your PC.", StatusCodes.Status409Conflict);
                if (FactoryControls.IsCycleRunning(root, clock.GetUtcNow()))
                    return Problem("A check is already running. The page updates when it finishes.", StatusCodes.Status409Conflict);
                var script = Path.Combine(root, "scripts", "global", "unite_factory.py");
                if (!File.Exists(script))
                    return Problem("The factory script is missing from this PC's repo.", StatusCodes.Status409Conflict);
                var start = new System.Diagnostics.ProcessStartInfo(FactoryControls.PythonPath(root) ?? "python")
                {
                    WorkingDirectory = root,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                start.ArgumentList.Add(script);
                start.ArgumentList.Add("cycle");
                var logger = logs.CreateLogger("GlobalFactory");
                try
                {
                    var proc = System.Diagnostics.Process.Start(start);
                    if (proc is not null)
                    {
                        var logPath = Path.Combine(root, "scripts", "global", ".local", "unite_factory", "last_check.log");
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                using (proc)
                                {
                                    var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                                    var stderrTask = proc.StandardError.ReadToEndAsync();
                                    await proc.WaitForExitAsync();
                                    var combined = (await stdoutTask) + (await stderrTask);
                                    Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
                                    await File.WriteAllTextAsync(logPath, combined);
                                    if (proc.ExitCode != 0)
                                        logger.LogWarning("Factory check exited {ExitCode}: {Output}", proc.ExitCode, combined.Length > 400 ? combined[^400..] : combined);
                                }
                            }
                            catch (Exception ex) when (ex is IOException or InvalidOperationException)
                            {
                                logger.LogWarning(ex, "Could not capture factory check output");
                            }
                        });
                    }
                }
                catch (System.ComponentModel.Win32Exception ex)
                {
                    logger.LogWarning(ex, "Could not start a factory check");
                    return Problem("Python could not be started for the check: " + ex.Message, StatusCodes.Status500InternalServerError);
                }
                var status = FactoryStatusReader.ReadFile(root);
                status.Factory.CycleRunning = true;
                return Results.Ok(status);
            })
            .WithTags("Global")
            .WithName("CheckGlobalFactoryNow")
            .RequireAuthorization()
            .RequireSameOrigin();
        return app;
    }

    private static IResult Problem(string detail, int status) => Results.Problem(detail, statusCode: status);
}
