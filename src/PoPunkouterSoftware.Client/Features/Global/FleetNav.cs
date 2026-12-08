namespace PoPunkouterSoftware.Client;

/// <summary>
/// The Fleet section (owner, 2026-12-08): the workspace-wide pages, every repo rather than UNITE training, with their own
/// header link and tabs instead of the Unite stepper. Their URLs stay under /global, so the owner-only sign-in still
/// covers them; the old Fleet hub (/global) is gone, its totals are on Fleet health.
/// </summary>
public static class FleetNav
{
    public const string HomePath = "/global/fleet";

    public static readonly (string Path, string Label)[] Pages =
    [
        (HomePath, "Repos & CI"),
        ("/global/readiness", "Ship board"),
        ("/global/showroom", "Showroom"),
    ];

    /// <summary>True when <paramref name="absolutePath"/> (no query, any trailing slash) is a Fleet page.</summary>
    public static bool IsFleet(string absolutePath)
    {
        var path = absolutePath.TrimEnd('/');
        return Pages.Any(p => string.Equals(p.Path, path, StringComparison.OrdinalIgnoreCase));
    }
}
