using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Reports the configured Application Insights connection string presence without revealing the value.
/// </summary>
public sealed class AppInsightsHealthCheck(IConfiguration config) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var connStr = PoPlatform.ResolveAppInsightsConnectionString(config);
        var present = !string.IsNullOrWhiteSpace(connStr);
        var data = new Dictionary<string, object>
        {
            ["configured"] = present,
            ["value"] = present ? "configured (redacted)" : "(not set)",
        };
        return Task.FromResult(present
            ? HealthCheckResult.Healthy("configured", data)
            : HealthCheckResult.Healthy("not-configured", data));
    }
}
