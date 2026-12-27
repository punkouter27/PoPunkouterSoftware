namespace PoPunkouterSoftware.Shared;

/// <summary>
/// Hermetic local sandbox settings for fast end-to-end verification (<c>UNITE_SANDBOX=1</c>, Development only).
/// When enabled, UNITE stores behaviour state in a temp directory instead of cloud Azure Table Storage, keeps
/// published brains in a local-only cache/index instead of touching <c>unite/brains.json</c> or Azure
/// <c>stpobrains</c>, and runs a fast smoke training schedule so Steps 1–6 complete in under 2 minutes with
/// zero cloud side effects.
/// </summary>
public static class UniteSandbox
{
    public const string EnvFlag = "UNITE_SANDBOX";
    public const string DirEnv = "UNITE_SANDBOX_DIR";
    public const string LocalStoreFlag = "UNITE_LOCAL_STORE";
    public const string SkipUeAcceptFlag = "UNITE_SKIP_UE_ACCEPT";
    public const string GpuReleaseItersEnv = "UNITE_SANDBOX_GPU_RELEASE_ITERS";

    /// <summary>True when <c>UNITE_SANDBOX=1</c> is set in the current process environment.</summary>
    public static bool IsEnabled => string.Equals(Environment.GetEnvironmentVariable(EnvFlag), "1", StringComparison.Ordinal);

    /// <summary>
    /// Optional GPU release-tier iteration override for hermetic sandbox runs (e.g. 300 iters on RTX GPU so a posture
    /// brain earns <c>ready: true</c> while staying strictly inside the sandbox). Returns null unless <c>UNITE_SANDBOX=1</c>
    /// and the value parses as an integer &gt;= 102; clamped to 600.
    /// </summary>
    public static int? SandboxGpuReleaseIters =>
        IsEnabled
        && int.TryParse(Environment.GetEnvironmentVariable(GpuReleaseItersEnv), out var iters)
        && iters >= 102
            ? Math.Min(iters, 600)
            : null;

    /// <summary>True when local-only brain storage is active (either explicitly via <c>UNITE_LOCAL_STORE=1</c> or via sandbox mode).</summary>
    public static bool IsLocalOnlyStore =>
        IsEnabled || string.Equals(Environment.GetEnvironmentVariable(LocalStoreFlag), "1", StringComparison.Ordinal);

    /// <summary>True when headless UE5 acceptance inside <c>accept_brain.ps1</c> should be skipped (e.g. fast sandbox runs).</summary>
    public static bool SkipUeAccept =>
        IsEnabled || string.Equals(Environment.GetEnvironmentVariable(SkipUeAcceptFlag), "1", StringComparison.Ordinal);

    /// <summary>Sandbox root directory on disk (defaults to a temp folder when <c>UNITE_SANDBOX_DIR</c> is unset).</summary>
    public static string RootDir
    {
        get
        {
            var explicitDir = Environment.GetEnvironmentVariable(DirEnv);
            return !string.IsNullOrWhiteSpace(explicitDir)
                ? explicitDir
                : Path.Combine(Path.GetTempPath(), "unite-sandbox");
        }
    }

    public static string TableFilePath => Path.Combine(RootDir, "behaviours-table.json");
    public static string BrainsIndexPath => Path.Combine(RootDir, "brains.json");
    public static string BrainsCacheDir => Path.Combine(RootDir, "brains_cache");

    /// <summary>Guards against accidental use in Production (same rule as FakeAuthHandler).</summary>
    public static void ThrowIfProduction(bool isProduction)
    {
        if (isProduction && IsEnabled)
            throw new InvalidOperationException($"{EnvFlag}=1 is forbidden in Production.");
    }
}

