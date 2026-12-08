using System.Net.Http.Json;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

public sealed partial class PortfolioApiClient
{
    /// <summary>DEPLOYED PACKAGES: the audit of brains and models in the UNITE apps (built fresh on every call, PC only).</summary>
    public Task<DeployedPackagesDto?> GetDeployedPackagesAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/global/deployed-packages", DeployedPackagesJsonContext.Default.DeployedPackagesDto, ct);
}
