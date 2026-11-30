namespace PoPunkouterSoftware.Shared;

/// <summary>
/// The one definition of "CI is failing" for the <c>/global</c> pages and the snapshot store. Before this,
/// the Hub counted only <c>failure</c> while Fleet's badges also counted timeouts and cancellations, so the
/// same fleet showed two different numbers. <c>cancelled</c> is not a failure (someone stopped the run);
/// pages show it as a warning.
/// </summary>
public static class GlobalCi
{
    public static bool IsFailing(string? conclusion) => conclusion?.ToLowerInvariant() is
        "failure" or "timed_out" or "startup_failure" or "action_required";
}
