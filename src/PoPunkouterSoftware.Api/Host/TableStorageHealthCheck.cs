using Azure;
using Azure.Core;
using Azure.Data.Tables;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using PoPunkouterSoftware.Infrastructure;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Queries one row from the app's own table with the app's own credential via <see cref="TableClientProvider"/>.
/// </summary>
public sealed class TableStorageHealthCheck(IConfiguration config, ILogger<TableStorageHealthCheck> logger, TokenCredential credential) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var connStr = config["AzureTableStorage:ConnectionString"];
        var endpoint = config["AzureTableStorage:Endpoint"];
        if (string.IsNullOrWhiteSpace(connStr) && string.IsNullOrWhiteSpace(endpoint))
        {
            return HealthCheckResult.Healthy("not-configured", new Dictionary<string, object>
            {
                ["note"] = "no connection string or endpoint configured",
            });
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            using var provider = new TableClientProvider(config, logger, "health probe", credential);
            var client = await provider.GetAsync(cts.Token);
            if (client is null)
            {
                return HealthCheckResult.Degraded("unavailable", data: new Dictionary<string, object>
                {
                    ["note"] = "table client could not be created — serving from the file cache",
                });
            }

            var rows = 0;
            await foreach (var page in client.QueryAsync<TableEntity>(maxPerPage: 1, cancellationToken: cts.Token).AsPages())
            {
                rows = page.Values.Count;
                break;
            }

            return HealthCheckResult.Healthy("readable", new Dictionary<string, object>
            {
                ["rowsVisible"] = rows,
            });
        }
        catch (RequestFailedException ex) when (ex.Status is 401 or 403)
        {
            return HealthCheckResult.Degraded("forbidden", data: new Dictionary<string, object>
            {
                ["httpStatus"] = ex.Status,
                ["note"] = "the app's identity lacks Storage Table Data Contributor",
            });
        }
        catch (Exception ex) when (ex is Azure.Identity.CredentialUnavailableException or Azure.Identity.AuthenticationFailedException)
        {
            return HealthCheckResult.Degraded("no-credential", data: new Dictionary<string, object>
            {
                ["note"] = ex.Message,
            });
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Degraded("unreachable", data: new Dictionary<string, object>
            {
                ["note"] = ex.Message,
            });
        }
    }
}
