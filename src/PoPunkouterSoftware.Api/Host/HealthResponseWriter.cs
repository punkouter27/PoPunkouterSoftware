using Microsoft.Extensions.Diagnostics.HealthChecks;
using PoPunkouterSoftware.Infrastructure;

namespace PoPunkouterSoftware.Api;

internal static class HealthResponseWriter
{
    public static async Task WriteAsync(HttpContext context, HealthReport report)
    {
        var env = context.RequestServices.GetRequiredService<IWebHostEnvironment>();
        var config = context.RequestServices.GetRequiredService<IConfiguration>();

        context.Response.ContentType = "application/json";

        // The masked config block is a DEVELOPMENT diagnostic and is omitted in Production.
        //
        // /health is anonymous, so in Production this block published the environment name,
        // which settings are bound, and masked-but-suffixed values for the Key Vault URI and
        // the storage endpoint — the same class of disclosure the /diag page was deleted for
        // on 2026-09-04, reintroduced on the route that replaced it. Masking is not the
        // control here: the last four characters of a vault URI name the vault.
        var payload = new
        {
            status = report.Status.ToString().ToLowerInvariant(),
            application = "PoPunkouterSoftware",
            environment = env.EnvironmentName,
            timestamp = DateTime.UtcNow,
            checks = report.Entries.ToDictionary(
                kvp => kvp.Key,
                kvp => (object)new
                {
                    status = kvp.Value.Status.ToString().ToLowerInvariant(),
                    description = kvp.Value.Description,
                    data = kvp.Value.Data,
                }),
            config = env.IsProduction() ? null : BuildMaskedConfig(env, config),
        };
        await context.Response.WriteAsJsonAsync(payload);
    }

    private static Dictionary<string, string> BuildMaskedConfig(IWebHostEnvironment env, IConfiguration config) =>
        new()
        {
            ["ASPNETCORE_ENVIRONMENT"] = env.EnvironmentName,
            ["AzureKeyVaultUri"] = SecretMasking.MaskValue(PoPlatform.ResolveKeyVaultUri(config)),
            ["AzureTableStorage:ConnectionString"] = SecretMasking.MaskValue(
                config["AzureTableStorage:ConnectionString"]),
            ["AzureTableStorage:Endpoint"] = SecretMasking.MaskValue(
                config["AzureTableStorage:Endpoint"]),
            // Screenshots resolve their container from this key when no connection string is
            // set. It was absent from this block, so "blob storage unavailable — screenshots
            // disabled" was undiagnosable from the outside.
            ["AzureBlobStorage:Endpoint"] = SecretMasking.MaskValue(
                config["AzureBlobStorage:Endpoint"]),
            // Never the masked prefix for App Insights: even four characters of a connection
            // string reveal the region and the target workspace.
            ["ApplicationInsights:ConnectionString"] =
                string.IsNullOrWhiteSpace(PoPlatform.ResolveAppInsightsConnectionString(config))
                    ? "(not set)"
                    : "configured (redacted)",
        };
}
