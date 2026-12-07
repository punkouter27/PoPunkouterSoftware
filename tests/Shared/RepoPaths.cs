namespace PoPunkouterSoftware.Tests;

/// <summary>
/// The source checkout the tests run from: the folder holding <c>PoPunkouterSoftware.slnx</c>, found by walking up
/// from the test binaries. One copy, linked into every test project like <see cref="Step"/>.
/// </summary>
internal static class RepoPaths
{
    private static readonly Lazy<string> RootDir = new(() =>
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PoPunkouterSoftware.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repo root not found above " + AppContext.BaseDirectory);
    });

    /// <summary>The repo root.</summary>
    public static string Root => RootDir.Value;

    /// <summary>A path under the repo root.</summary>
    public static string At(params string[] parts) => Path.Combine([Root, .. parts]);

    /// <summary>The committed GLOBAL snapshot, <c>src/PoPunkouterSoftware.Api/App_Data/global</c>.</summary>
    public static string GlobalSnapshot => At("src", "PoPunkouterSoftware.Api", "App_Data", "global");
}
