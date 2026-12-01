using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// The read contract behind the <c>/global</c> pages: the fleet, brains, lessons, ship board,
/// briefing, RL facts and the UNITE catalogue that used to be generated static HTML in GLOBAL.
/// </summary>
/// <remarks>
/// Every route requires authorization; loopback Development requests may read and start local
/// training without Microsoft sign-in. The snapshot describes
/// the owner's machine — local paths, uncommitted files, commit hashes — so it is private by
/// default, and the browser asks for it only on a signed-in page.
/// </remarks>
internal static class GlobalEndpoints
{
    /// <summary>
    /// The reports change only when the snapshot is rebuilt and pushed, so the browser may keep one for five
    /// minutes instead of re-downloading 330 KB on every visit; <c>private</c> keeps shared caches out.
    /// </summary>
    internal const string ReportCacheControl = "private, max-age=300";

    internal const string ReportContentSecurityPolicy =
        "default-src 'none'; " +
        "img-src data: https://raw.githubusercontent.com https://media.githubusercontent.com; " +
        "style-src 'unsafe-inline'; " +
        "script-src 'unsafe-inline'; " +
        "base-uri 'none'; " +
        "form-action 'none'; " +
        "frame-ancestors 'self'; " +
        "sandbox allow-scripts allow-popups allow-popups-to-escape-sandbox allow-top-navigation-by-user-activation";

    internal static WebApplication MapGlobalEndpoints(this WebApplication app)
    {
        var global = app.MapGroup("/api/global").WithTags("Global").RequireAuthorization();

        global.MapGet("/summary", (GlobalDataStore store) => Results.Ok(store.LoadSummary()))
            .WithName("GetGlobalSummary");

        global.MapGet("/home", (GlobalDataStore store) => Results.Ok(store.LoadHome()))
            .WithName("GetGlobalHome");

        global.MapGet("/fleet", (GlobalDataStore store) => Results.Ok(store.LoadFleetView()))
            .WithName("GetGlobalFleet");

        global.MapGet("/vault", (GlobalDataStore store) => Results.Ok(store.LoadVault()))
            .WithName("GetGlobalVault");

        global.MapGet("/brains", (GlobalDataStore store) => Results.Ok(store.LoadBrains()))
            .WithName("GetGlobalBrains");

        global.MapGet("/unite-adoption", (GlobalDataStore store) => Results.Ok(store.LoadAdoption()))
            .WithName("GetGlobalUniteAdoption");

        global.MapGet("/lessons", (GlobalDataStore store) =>
            {
                var lessons = store.LoadLessons();
                return Results.Ok(new GlobalLessonsFileDto { Count = lessons.Count, Lessons = lessons });
            })
            .WithName("GetGlobalLessons");

        global.MapGet("/readiness", (GlobalDataStore store) => Results.Ok(store.LoadReadiness()))
            .WithName("GetGlobalReadiness");

        global.MapGet("/briefing", (GlobalDataStore store) => Results.Ok(store.LoadBriefing()))
            .WithName("GetGlobalBriefing");

        global.MapGet("/rl", (GlobalDataStore store) => Results.Ok(store.LoadRl()))
            .WithName("GetGlobalRl");

        global.MapGet("/queue", (GlobalDataStore store, LocalTrainingService local, GcpTrainingService gcp) =>
            {
                var queue = store.LoadQueue();
                queue.LocalTrainingAvailable = local.IsAvailable;
                queue.CloudTrainingMode = gcp.Mode;
                queue.CloudProject = gcp.ProjectId;
                return Results.Ok(queue);
            })
            .WithName("GetGlobalQueue");

        global.MapGet("/training/status", async (LocalTrainingService local, GcpTrainingService gcp, ILoggerFactory loggerFactory, CancellationToken ct) =>
            {
                var localRuns = new List<TrainingRunStatusDto>();
                string? localMessage = null;
                if (local.IsAvailable)
                {
                    try { localRuns = local.GetRuns(); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        loggerFactory.CreateLogger("TrainingStatus").LogWarning(ex, "Could not read local training runs");
                        localMessage = "Local training status could not be read.";
                    }
                }
                else
                    localMessage = "Local training status is only available on the PC running the app.";
                using var cloudTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cloudTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                TrainingMonitorDto result;
                try { result = await gcp.GetMonitorAsync(cloudTimeout.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    result = new TrainingMonitorDto { CloudMessage = "Google Cloud status timed out." };
                }
                result.Runs.InsertRange(0, localRuns);
                result.LocalMessage = localMessage;
                return Results.Ok(result);
            })
            .WithName("GetTrainingStatus");

        global.MapPost("/train/local", (LocalTrainRequest request, LocalTrainingService local) =>
            {
                var result = local.Execute(request);
                return result.Ok ? Results.Ok(result) : Results.Json(result, statusCode: local.IsAvailable ? 400 : 403);
            })
            .RequireManagementActions()
            .WithName("StartLocalTraining");

        global.MapPost("/train/cloud", async (CloudTrainRequest request, GcpTrainingService gcp, CancellationToken ct) =>
            {
                var result = await gcp.ExecuteAsync(request, ct);
                return result.Ok ? Results.Ok(result) : Results.Json(result, statusCode: 400);
            })
            .RequireManagementActions()
            .WithName("StartCloudTraining");

        // GLOBAL's RL reports, generated by scripts/global/build_rl_reports.py: self-contained
        // HTML with inline script and style. They are shown in a sandboxed frame on /global/rl,
        // so this response gets its own CSP: no network except GitHub images, and a CSP sandbox
        // (opaque origin, no cookies, no access to the app) even if the URL is opened directly.
        global.MapGet("/reports/{name}", (string name, GlobalDataStore store, HttpContext http) =>
            {
                var path = store.ReportPath(name);
                if (path is null)
                    return Results.NotFound();

                http.Response.Headers["Content-Security-Policy"] = ReportContentSecurityPolicy;
                http.Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
                http.Response.Headers.CacheControl = ReportCacheControl;
                return Results.File(path, "text/html; charset=utf-8");
            })
            .WithName("GetGlobalReport");

        // The plain-language report of each training run (UNITE R45, docs/unite/tools/run_report.py):
        // the index, and each page by the slug the index lists, with the same locked-down CSP.
        global.MapGet("/run-reports", (GlobalDataStore store) => Results.Ok(store.LoadRunReports()))
            .WithName("GetGlobalRunReports");

        global.MapGet("/run-reports/{slug}", (string slug, GlobalDataStore store, HttpContext http) =>
            {
                var path = store.RunReportPath(slug);
                if (path is null)
                    return Results.NotFound();

                http.Response.Headers["Content-Security-Policy"] = ReportContentSecurityPolicy;
                http.Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
                http.Response.Headers.CacheControl = ReportCacheControl;
                return Results.File(path, "text/html; charset=utf-8");
            })
            .WithName("GetGlobalRunReport");

        global.MapGet("/standards", (GlobalDataStore store) => Results.Ok(store.LoadStandards()))
            .WithName("GetGlobalStandards");

        global.MapGet("/unite", (GlobalDataStore store) => Results.Ok(store.LoadUnite()))
            .WithName("GetGlobalUnite");

        global.MapGet("/speed", (GlobalDataStore store) => Results.Ok(store.LoadSpeed()))
            .WithName("GetGlobalSpeed");

        return app;
    }
}
