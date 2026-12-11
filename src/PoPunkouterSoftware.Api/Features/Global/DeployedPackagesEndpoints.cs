namespace PoPunkouterSoftware.Api;

internal static class DeployedPackagesEndpoints
{
    internal static WebApplication MapDeployedPackagesEndpoints(this WebApplication app)
    {
        // Same owner-only rule as every /api/global route (loopback Development is exempt, see GlobalEndpoints).
        app.MapGet("/api/global/deployed-packages", (DeployedPackagesService service) => Results.Ok(service.Build()))
            .WithTags("Global")
            .RequireAuthorization()
            .WithName("GetGlobalDeployedPackages");
        return app;
    }
}
