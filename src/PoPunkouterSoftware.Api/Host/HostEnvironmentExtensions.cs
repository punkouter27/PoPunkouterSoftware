namespace PoPunkouterSoftware.Api;

/// <summary>The environment checks this app repeats: one spelling each (until 2026-11-28 there were nine copies).</summary>
internal static class HostEnvironmentExtensions
{
    /// <summary>"Test" or "Testing": an integration or E2E run.</summary>
    public static bool IsTestRun(this IHostEnvironment env) =>
        env.IsEnvironment("Test") || env.IsEnvironment("Testing");

    /// <summary>Development or a test run — anything that is not a deployed site.</summary>
    public static bool IsLocal(this IHostEnvironment env) => env.IsDevelopment() || env.IsTestRun();
}
