using System.Text.Json;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Builds DEPLOYED PACKAGES (<c>GET /api/global/deployed-packages</c>): the audit of every brain package and model in the
/// UNITE apps beside this repo (<see cref="DeployedPackageScanner"/>). The packages are files in the sibling repos, so it
/// works only on the PC (a source checkout); the deployed site gets a note saying so.
/// </summary>
public sealed class DeployedPackagesService(LocalTrainingService local, BrainRepoExporter exporter, TimeProvider clock,
    ILogger<DeployedPackagesService> logger)
{
    public DeployedPackagesDto Build()
    {
        var now = clock.GetUtcNow();
        var workspace = local.RepoRoot is { } root ? Directory.GetParent(root)?.FullName : null;
        if (workspace is null || !Directory.Exists(workspace))
        {
            return new DeployedPackagesDto
            {
                Generated = now,
                Note = "Deployed packages are files inside the app repos on your PC. Open this page on localhost there to audit them.",
            };
        }

        var index = exporter.ReadIndex();
        var result = DeployedPackageScanner.Scan(workspace, UnitePaths.UniteDir(local.RepoRoot!), index,
            ReadPublishedDates(local.RepoRoot!));
        result.Generated = now;
        if (index.Count == 0)
            result.Note = "The brain store index (docs/unite/brains.json) could not be read, so every package shows as not in the store.";
        return result;
    }

    /// <summary>The <c>published</c> date of each entry in <c>docs/unite/brains.json</c>.</summary>
    private Dictionary<string, string> ReadPublishedDates(string repoRoot)
    {
        var dates = new Dictionary<string, string>(StringComparer.Ordinal);
        var path = UniteSandbox.IsEnabled ? UniteSandbox.BrainsIndexPath : Path.Combine(UnitePaths.UniteDir(repoRoot), "brains.json");
        try
        {
            if (!File.Exists(path))
                return dates;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("brains", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var b in arr.EnumerateArray())
                {
                    if (b.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                        && b.TryGetProperty("published", out var p) && p.ValueKind == JsonValueKind.String)
                        dates[n.GetString()!] = p.GetString()!;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            logger.LogWarning(ex, "Could not read publish dates from {Path}", path);
        }

        return dates;
    }
}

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
