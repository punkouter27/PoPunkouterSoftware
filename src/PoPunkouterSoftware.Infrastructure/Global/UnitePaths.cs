namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Shared UNITE filesystem path resolvers placed in Infrastructure so API feature slices
/// (<c>GlobalUniteGalleryEndpoints</c>, <c>BehaviourSkillGenerator</c>, etc.) never reach across each other.
/// </summary>
public static class UnitePaths
{
    /// <summary><c>docs/unite</c> in a source checkout rooted at <paramref name="repoRoot"/>.</summary>
    public static string UniteDir(string repoRoot) => Path.Combine(repoRoot, "docs", "unite");

    /// <summary><c>docs/unite/tools</c>: the UNITE Python tools (trainer, publisher, importer).</summary>
    public static string ToolsDir(string repoRoot) => Path.Combine(UniteDir(repoRoot), "tools");

    /// <summary><c>docs/unite/creatures/&lt;id&gt;</c> in a source checkout.</summary>
    public static string CreatureDir(string repoRoot, string creature) => Path.Combine(UniteDir(repoRoot), "creatures", creature);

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
