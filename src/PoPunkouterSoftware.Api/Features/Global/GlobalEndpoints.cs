using PoPunkouterSoftware.Infrastructure;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// The read contract behind the <c>/global</c> pages: the fleet, brains, ship board,
/// RL facts, inventory, and the UNITE catalogue.
/// </summary>
internal static class GlobalEndpoints
{
    internal static WebApplication MapGlobalEndpoints(this WebApplication app)
    {
        var global = app.MapGroup("/api/global").WithTags("Global").RequireAuthorization();

        global.MapGet("/home", (GlobalDataStore store) => Results.Ok(store.LoadHome()))
            .WithName("GetGlobalHome");

        global.MapGet("/fleet", (GlobalDataStore store) => Results.Ok(store.LoadFleetView()))
            .WithName("GetGlobalFleet");

        global.MapGet("/brains", (GlobalDataStore store) => Results.Ok(store.LoadBrains()))
            .WithName("GetGlobalBrains");

        global.MapGet("/unite-adoption", (GlobalDataStore store) => Results.Ok(store.LoadAdoption()))
            .WithName("GetGlobalUniteAdoption");

        global.MapGet("/readiness", (GlobalDataStore store) => Results.Ok(store.LoadReadiness()))
            .WithName("GetGlobalReadiness");

        global.MapGet("/rl", (GlobalDataStore store) => Results.Ok(store.LoadRl()))
            .WithName("GetGlobalRl");

        global.MapGet("/unite", (GlobalDataStore store) => Results.Ok(store.LoadUnite()))
            .WithName("GetGlobalUnite");

        global.MapGet("/inventory", async (UniteInventoryService inventory, CancellationToken ct) =>
                Results.Ok(await inventory.BuildAsync(ct)))
            .WithName("GetGlobalInventory");

        global.MapGet("/speed", (GlobalDataStore store) => Results.Ok(store.LoadSpeed()))
            .WithName("GetGlobalSpeed");

        return app;
    }
}
