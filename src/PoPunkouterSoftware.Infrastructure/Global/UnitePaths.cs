namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Shared UNITE filesystem path resolvers placed in Infrastructure so API feature slices
/// (<c>GlobalUniteGalleryEndpoints</c>, <c>BehaviourSkillGenerator</c>, etc.) never reach across each other.
/// </summary>
public static class UnitePaths
{
    /// <summary>
    /// Resolves the UNITE creatures root: published <c>App_Data/unite/creatures</c> under the content root,
    /// otherwise <c>docs/unite/creatures</c> found by walking up from a local source tree.
    /// </summary>
    public static string? CreaturesRoot(string contentRoot)
    {
        var published = Path.Combine(contentRoot, "App_Data", "unite", "creatures");
        if (Directory.Exists(published))
            return published;

        for (var dir = new DirectoryInfo(contentRoot); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "docs", "unite", "creatures");
            if (Directory.Exists(candidate))
                return candidate;
        }

        return null;
    }
}
