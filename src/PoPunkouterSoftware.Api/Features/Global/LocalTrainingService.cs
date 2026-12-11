namespace PoPunkouterSoftware.Api;

/// <summary>
/// Resolves whether the web app is running locally on the owner's PC (<c>Development</c> environment with
/// <c>docs/unite/tools/unite_train.py</c> present). In Azure/Production this service is always unavailable.
/// </summary>
public sealed class LocalTrainingService
{
    private readonly IWebHostEnvironment _env;
    private readonly string? _repoRoot;
    private readonly string? _workspaceRoot;
    private readonly bool _hasTrainer;

    public LocalTrainingService(IWebHostEnvironment env)
    {
        _env = env;
        _repoRoot = FindRepoRoot(env.ContentRootPath);
        _workspaceRoot = _repoRoot is null ? null : Directory.GetParent(_repoRoot)?.FullName;
        _hasTrainer = _repoRoot is not null && File.Exists(Path.Combine(_repoRoot, "docs", "unite", "tools", "unite_train.py"));
    }

    /// <summary>True only when the web app is running locally on the owner's PC with the UNITE trainer present.</summary>
    public bool IsAvailable => _env.IsDevelopment() && _hasTrainer && _workspaceRoot is not null;

    /// <summary>Resolved repo root when running locally, or null in hosted environments.</summary>
    public string? RepoRoot => _repoRoot;

    internal static string? FindRepoRoot(string contentRootPath)
    {
        var dir = new DirectoryInfo(contentRootPath);
        for (var i = 0; i < 6 && dir is not null; i++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PoPunkouterSoftware.slnx")))
                return dir.FullName;
        }

        return null;
    }
}
