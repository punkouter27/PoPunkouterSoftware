using Azure;
using Azure.Core;
using Azure.Security.KeyVault.Secrets;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Reads secret metadata from the shared Key Vault with the app's own credential. Listing
/// one page of secret properties is the least-privilege operation that proves the grant the
/// app actually depends on (secrets get/list) — it never touches a secret VALUE.
/// </summary>
public sealed class KeyVaultHealthCheck(TokenCredential credential, IConfiguration config) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var uri = PoPlatform.ResolveKeyVaultUri(config);
        if (string.IsNullOrWhiteSpace(uri) || !Uri.TryCreate(uri, UriKind.Absolute, out var vaultUri))
        {
            return HealthCheckResult.Healthy("not-configured", new Dictionary<string, object>
            {
                ["note"] = "no Key Vault URI configured",
            });
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            var client = new SecretClient(vaultUri, credential);
            var secrets = 0;
            await foreach (var page in client.GetPropertiesOfSecretsAsync(cts.Token).AsPages(pageSizeHint: 1))
            {
                secrets = page.Values.Count;
                break;
            }

            return HealthCheckResult.Healthy("readable", new Dictionary<string, object>
            {
                ["secretsVisible"] = secrets,
            });
        }
        catch (RequestFailedException ex) when (ex.Status is 401 or 403)
        {
            return Degraded("forbidden", ex.Status, "the app's identity cannot list secrets in this vault");
        }
        catch (Exception ex) when (ex is Azure.Identity.CredentialUnavailableException or Azure.Identity.AuthenticationFailedException)
        {
            return Degraded("no-credential", null, ex.Message);
        }
        catch (Exception ex)
        {
            return Degraded("unreachable", null, ex.Message);
        }
    }

    private static HealthCheckResult Degraded(string description, int? status, string note)
    {
        var data = new Dictionary<string, object> { ["note"] = note };
        if (status is not null)
            data["httpStatus"] = status.Value;
        return HealthCheckResult.Degraded(description, data: data);
    }
}
