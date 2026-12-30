using System.Collections.Concurrent;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// The read contract behind <c>/users</c>: who has signed in to any Po app, from the shared
/// Application Insights component. One endpoint, one consumer — the <c>SignIns</c> page.
/// </summary>
/// <remarks>Requires sign-in; email masking and query rate limits remain in place.</remarks>
internal static class SignInEndpoints
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(45);
    private static readonly ConcurrentDictionary<int, (DateTimeOffset ReadAt, SignInReport Report)> Cache = new();

    internal static WebApplication MapSignInEndpoints(this WebApplication app)
    {
        app.MapGet("/api/signins", async (
            SignInQueryService signIns, AzureReportStore store, IWebHostEnvironment env,
            TimeProvider clock, ILogger<Program> logger, int? days, CancellationToken ct) =>
        {
            var window = days is > 0 ? SignInQueryService.ClampWindow(days.Value) : signIns.DefaultWindowDays;
            var now = clock.GetUtcNow();
            if (Cache.TryGetValue(window, out var hit) && now - hit.ReadAt < CacheTtl)
                return Results.Ok(hit.Report);

            var rosterTask = signIns.GetAsync(window, ct);
            var inventory = await ReportFileCache.LoadLatestOrFileAsync(store, env, logger, ct);
            var built = SignInReportBuilder.AttachCosts(await rosterTask, inventory);
            if (built.Available)
                Cache[window] = (clock.GetUtcNow(), built);

            return Results.Ok(built);
        })
        .RequireRateLimiting(RateLimits.SignIns)
        .RequireAuthorization()
        .WithName("GetSignIns").WithTags("SignIns");

        return app;
    }
}
