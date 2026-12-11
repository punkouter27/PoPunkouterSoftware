using Microsoft.Extensions.Diagnostics.HealthChecks;
using PoPunkouterSoftware.Infrastructure;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Checks whether the stored Azure inventory report is populated (catches unauthorized ARM list returning an empty page).
/// </summary>
public sealed class AzureInventoryHealthCheck(AzureReportStore store, IWebHostEnvironment env, ILogger<AzureInventoryHealthCheck> logger) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var report = await ReportFileCache.LoadLatestOrFileAsync(store, env, logger, cancellationToken);

            if (report is null)
            {
                return HealthCheckResult.Degraded("no-report", data: new Dictionary<string, object>
                {
                    ["note"] = "no inventory has been stored yet — run a refresh",
                });
            }

            var services = report.WebServices?.Total ?? 0;
            var resources = report.AllResourceSummary?.Total ?? 0;
            var data = new Dictionary<string, object>
            {
                ["services"] = services,
                ["resources"] = resources,
                ["generatedAt"] = report.GeneratedAt?.ToString("O") ?? "(unknown)",
            };

            if (services == 0 && resources == 0)
            {
                data["note"] = "the scan completed but discovered nothing — check the app "
                    + "identity's Reader role on the subscription (infra/main.bicep)";
                return HealthCheckResult.Degraded("empty-inventory", data: data);
            }

            return HealthCheckResult.Healthy("populated", data);
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Degraded("unavailable", ex);
        }
    }
}
