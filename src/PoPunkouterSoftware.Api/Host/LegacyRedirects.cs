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
        // Fleet health is a section of the home page; ?filter= carries over as ?fleet=.
        app.MapGet("/global/fleet", (string? filter) =>
            Results.Redirect(PoPunkouterSoftware.Client.FleetHealthSection.FilterHref(string.IsNullOrWhiteSpace(filter) ? "all" : filter), permanent: false))
            .RequireAuthorization()
            .ExcludeFromDescription();

        return app;
    }
}
