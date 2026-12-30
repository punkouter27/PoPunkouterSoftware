using System.Text.Json;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// The read contract behind the <c>/global</c> pages: the fleet, brains, ship board,
/// RL facts, inventory, history, run reports, and the UNITE catalogue.
/// </summary>
internal static class GlobalEndpoints
{
    internal static WebApplication MapGlobalEndpoints(this WebApplication app)
    {
        var global = app.MapGroup("/api/global").WithTags("Global").RequireAuthorization();

        global.MapGet("/fleet", (GlobalDataStore store) => Results.Ok(store.LoadFleetView()))
            .WithName("GetGlobalFleet");

        global.MapGet("/rl", (GlobalDataStore store) => Results.Ok(store.LoadRl()))
            .WithName("GetGlobalRl");

        global.MapGet("/unite", (GlobalDataStore store) => Results.Ok(store.LoadUnite()))
            .WithName("GetGlobalUnite");

        global.MapGet("/inventory", async (UniteInventoryService inventory, CancellationToken ct) =>
                Results.Ok(await inventory.BuildAsync(ct)))
            .WithName("GetGlobalInventory");

        global.MapGet("/speed", (GlobalDataStore store) => Results.Ok(store.LoadSpeed()))
            .WithName("GetGlobalSpeed");

        global.MapGet("/history", async (int? days, UniteHistoryService history, CancellationToken ct) =>
                Results.Ok(await history.GetAsync(days ?? UniteHistoryService.DefaultDays, ct)))
            .WithName("GetGlobalHistory");

        global.MapGet("/reports/runs", async (IWebHostEnvironment env, CancellationToken ct) =>
            {
                var indexPath = Path.Combine(env.ContentRootPath, "App_Data", "global", "reports", "runs", "index.json");
                if (!File.Exists(indexPath))
                    return Results.Ok(new UniteRunReportListDto());
                try
                {
                    await using var stream = File.OpenRead(indexPath);
                    var dto = await JsonSerializer.DeserializeAsync(stream, GlobalJsonContext.Default.UniteRunReportListDto, ct);
                    return Results.Ok(dto ?? new UniteRunReportListDto());
                }
                catch (Exception ex) when (ex is IOException or JsonException)
                {
                    return Results.Ok(new UniteRunReportListDto());
                }
            })
            .WithName("GetGlobalRunReports");

        global.MapGet("/reports/runs/{slug}", async (string slug, IWebHostEnvironment env, CancellationToken ct) =>
            {
                var clean = slug.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ? slug[..^5] : slug;
                if (string.IsNullOrWhiteSpace(clean) || clean.Length > 160
                    || !clean.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                {
                    return Results.NotFound();
                }

                var dir = Path.GetFullPath(Path.Combine(env.ContentRootPath, "App_Data", "global", "reports", "runs"));
                var path = Path.GetFullPath(Path.Combine(dir, $"{clean}.html"));
                if (!path.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                    return Results.NotFound();

                var html = await File.ReadAllTextAsync(path, ct);
                return Results.Content(html, "text/html; charset=utf-8");
            })
            .WithName("GetGlobalRunReportHtml");

        return app;
    }
}
