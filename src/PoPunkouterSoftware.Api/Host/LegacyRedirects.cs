namespace PoPunkouterSoftware.Api;

/// <summary>Legacy top-level UNITE aliases redirecting to their canonical routes.</summary>
internal static class LegacyRedirects
{
    internal static WebApplication MapLegacyRedirects(this WebApplication app)
    {
        app.MapGet("/global", (HttpContext ctx) =>
                Results.Redirect($"/global/home{ctx.Request.QueryString}", permanent: false))
            .RequireAuthorization()
            .ExcludeFromDescription();
        app.MapGet("/global/brains", () =>
            Results.Redirect("/global/home", permanent: false))
            .RequireAuthorization()
            .ExcludeFromDescription();
        app.MapGet("/global/contract", () =>
            Results.Redirect("/global/home", permanent: false))
            .RequireAuthorization()
            .ExcludeFromDescription();
        app.MapGet("/global/unite/gallery", () =>
            Results.Redirect("/global/home", permanent: false))
            .RequireAuthorization()
            .ExcludeFromDescription();
        app.MapGet("/global/rl", (string? view) =>
            Results.Redirect(view is "history" or "progress" ? "/global/factory" : "/global/home", permanent: false))
            .RequireAuthorization()
            .ExcludeFromDescription();
        app.MapGet("/global/history", () =>
            Results.Redirect("/global/factory", permanent: false))
            .RequireAuthorization()
            .ExcludeFromDescription();
        app.MapGet("/global/benchmarks", () =>
            Results.Redirect("/global/factory?benchmarks=1", permanent: false))
            .RequireAuthorization()
            .ExcludeFromDescription();
        // Fleet health is a section of the home page (owner, 2026-12-16); ?filter= carries over as ?fleet=.
        app.MapGet("/global/fleet", (string? filter) =>
            Results.Redirect(PoPunkouterSoftware.Client.FleetHealthSection.FilterHref(string.IsNullOrWhiteSpace(filter) ? "all" : filter), permanent: false))
            .RequireAuthorization()
            .ExcludeFromDescription();

        return app;
    }
}
