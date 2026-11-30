using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// The R1 behaviour workshop (docs/prd.md Epics B–F, SPEC.md §4): <c>/api/global/behaviours</c>, owner-only like
/// the rest of <c>/api/global</c>.
/// </summary>
/// <remarks>
/// The first read seeds the table from the crawl's R1 skills backlog (owner's decision D2: the table then becomes
/// the source of truth). When the table cannot be reached the same seed is returned with <c>saved: false</c>, so
/// the page still shows the behaviours, read-only.
/// </remarks>
internal static class GlobalBehaviourEndpoints
{
    internal static WebApplication MapGlobalBehaviourEndpoints(this WebApplication app)
    {
        var behaviours = app.MapGroup("/api/global/behaviours").WithTags("Global").RequireAuthorization();

        behaviours.MapGet("/", async (GlobalDataStore data, UniteBehaviourStore store, TimeProvider clock, CancellationToken ct) =>
            {
                var crawl = data.LoadBrains();
                var records = await store.ListAsync(ct);
                var saved = records is not null;
                if (records is { Count: 0 })
                {
                    var seed = UniteBehaviourCatalog.Seed(crawl.Skills, clock.GetUtcNow());
                    saved = await store.AddMissingAsync(seed, ct);
                    records = saved ? await store.ListAsync(ct) ?? seed : seed;
                }

                records ??= UniteBehaviourCatalog.Seed(crawl.Skills, clock.GetUtcNow());
                return Results.Ok(new UniteBehaviourListDto
                {
                    Behaviours = UniteBehaviourCatalog.Project(records, crawl.Skills),
                    Saved = saved,
                    Crawled = crawl.Generated,
                });
            })
            .WithName("GetGlobalBehaviours");

        return app;
    }
}
