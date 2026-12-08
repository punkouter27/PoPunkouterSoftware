using Microsoft.Extensions.Diagnostics.HealthChecks;
using PoPunkouterSoftware.Infrastructure;

namespace PoPunkouterSoftware.Api;

internal static class HealthEndpoints
{
    internal static WebApplication MapHealthEndpoints(this WebApplication app)
    {
        // ─── Health — probes all external connections ──────────────────────────
        // NET_RULES §3: "/health .net health check that shows all connection status".
        //
        // Every check here authenticates the way the app does and performs the smallest
        // real operation it depends on. An anonymous HTTP GET at the service URL is NOT a
        // health check: it proves DNS and TLS and nothing else. That is what these used to
        // do, and it is why /health reported Key Vault "healthy (httpStatus 404)" and Table
        // Storage "degraded (httpStatus 400)" — two meaningless verdicts — through a week
        // in which the app could not read a single Azure resource.
        //
        // Retries are still deliberately absent: these must report real reachability, not
        // retry through the outage they exist to detect.
        //
        // No check here returns Unhealthy, and that is a decision rather than an oversight.
        // MapHealthChecks answers Unhealthy with 503, and this app has no hard dependency:
        // Table Storage falls back to the local report file, a missing vault means secrets
        // simply were not bound, and an absent report degrades to "no report". Every one of
        // those is a designed path that still serves both pages. A dependency fault shows up
        // as `"status": "degraded"` plus the check's own verdict, which is the honest signal;
        // 503 would claim the instance is dead when it is serving fine.
        //
        // Served from DiagSnapshotCache, the same 60 s round /api/diag reads, so polling /health
        // never runs the checks more than once a minute. Status codes as MapHealthChecks gave them:
        // 503 only for Unhealthy, never cached by a proxy.
        app.MapMethods("/health", ["GET", "HEAD"], async (HttpContext http, DiagSnapshotCache cache) =>
        {
            var snapshot = await cache.GetAsync(http.RequestAborted);
            http.Response.StatusCode = snapshot.Health.Status == HealthStatus.Unhealthy
                ? StatusCodes.Status503ServiceUnavailable
                : StatusCodes.Status200OK;
            http.Response.Headers.CacheControl = "no-store, no-cache";
            await HealthResponseWriter.WriteAsync(http, snapshot.Health);
        })
        .ExcludeFromDescription()
        .WithName("GetHealth")
        .WithTags("Health");

        // Liveness is /health/live (PoPlatform.MapPoLiveness), the estate-wide probe. A second
        // copy here, /healthz, was removed 2026-11-07: two endpoints answering one question.

        return app;
    }
}
