using Azure.Security.KeyVault.Secrets;
using Azure.Extensions.AspNetCore.Configuration.Secrets;
using Microsoft.Extensions.Configuration;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Loads only enabled <c>PoPunkouterSoftware--*</c> secrets from Key Vault and maps names
/// that use "--" into standard .NET configuration key delimiters.
///
/// Filtering by prefix stops every boot from pulling 100+ unrelated secrets belonging to other
/// apps in the shared vault (<c>kv-poshared2</c>) and prevents foreign-key collisions.
///
/// Example:
///   KV secret "PoPunkouterSoftware--AzureTableStorage--Endpoint"
///   → config key "AzureTableStorage:Endpoint"
/// </summary>
public sealed class AppKeyVaultSecretManager : KeyVaultSecretManager
{
    private const string AppPrefix = "PoPunkouterSoftware--";

    public override bool Load(SecretProperties secret) =>
        (secret.Enabled ?? true)
        && secret.Name.StartsWith(AppPrefix, StringComparison.OrdinalIgnoreCase);

    public override string GetKey(KeyVaultSecret secret)
    {
        var name = secret.Name.StartsWith(AppPrefix, StringComparison.OrdinalIgnoreCase)
            ? secret.Name[AppPrefix.Length..]
            : secret.Name;
        return name.Replace("--", ConfigurationPath.KeyDelimiter);
    }
}
