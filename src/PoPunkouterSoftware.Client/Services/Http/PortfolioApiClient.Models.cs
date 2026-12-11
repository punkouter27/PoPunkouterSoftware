using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

public sealed partial class PortfolioApiClient
{
    /// <summary>Host environment capabilities (Local PC vs Azure): cached per session so every UNITE step shares one read.</summary>
    public Task<GlobalHostCapabilitiesDto?> GetGlobalHostAsync(CancellationToken ct = default) =>
        Cached("/api/global/host", GlobalJsonContext.Default.GlobalHostCapabilitiesDto, ct);
}
