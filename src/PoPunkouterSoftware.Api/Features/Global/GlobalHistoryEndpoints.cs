using Microsoft.AspNetCore.SignalR;
using PoPunkouterSoftware.Infrastructure;

namespace PoPunkouterSoftware.Api;

/// <summary><c>GET /api/global/history?days=</c>: every UNITE action in the range with its stats and charts (owner 2026-12-10).</summary>
internal static class GlobalHistoryEndpoints
{
    /// <summary>The SignalR message the History page reloads on (sent on <c>/hubs/refresh</c>).</summary>
    public const string HistoryUpdated = "HistoryUpdated";

    internal static WebApplication MapGlobalHistoryEndpoints(this WebApplication app)
    {
        app.MapGet("/api/global/history", async (int? days, UniteHistoryService history, CancellationToken ct) =>
                Results.Ok(await history.GetAsync(days ?? UniteHistoryService.DefaultDays, ct)))
            .WithTags("Global")
            .WithName("GetGlobalHistory")
            .RequireAuthorization();

        // Live updates: whatever writes the log tells open History pages to reload. Training state changes already broadcast
        // TrainingUpdated from the laptop trainer, which the page also listens to.
        var hub = app.Services.GetRequiredService<IHubContext<RefreshHub>>();
        app.Services.GetRequiredService<UniteEventLog>().Recorded += () =>
            _ = hub.Clients.All.SendAsync(HistoryUpdated, new { at = DateTimeOffset.UtcNow });
        return app;
    }
}
