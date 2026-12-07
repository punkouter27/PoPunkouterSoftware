using PoPunkouterSoftware.Tests;

namespace PoPunkouterSoftware.E2EAPI;

/// <summary>
/// The app this tier talks to (BASE_URL, default http://localhost:8000) and whether it answers
/// <c>/health/live</c>, probed once per run. Without a running app every test SKIPS with one clear reason
/// instead of failing 21 times with "connection refused".
/// </summary>
public static class LiveApp
{
    public static string BaseUrl => LiveAppProbe.BaseUrl;

    public static string SkipReason => LiveAppProbe.NoAppReason;

    private static readonly Lazy<bool> Probe = new(() =>
    {
        using var http = LiveAppProbe.NewClient();
        return LiveAppProbe.IsLive(http);
    });

    public static bool IsUp => Probe.Value;
}

/// <summary>A <see cref="FactAttribute"/> that skips when no app is running at BASE_URL.</summary>
public sealed class LiveAppFactAttribute : FactAttribute
{
    public LiveAppFactAttribute()
    {
        if (!LiveApp.IsUp)
            Skip = LiveApp.SkipReason;
    }
}

/// <summary>
/// A <see cref="FactAttribute"/> for a test that reaches the OTHER Po apps' live sites (F1 quotas). Skipped unless
/// PROBE_LIVE_SITES=1 is set, so the E2E tiers never touch live sites by default (audit 2026-12-01: the card-URL check
/// fetched ~20 live sites on every run).
/// </summary>
public sealed class LiveSitesFactAttribute : FactAttribute
{
    public LiveSitesFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("PROBE_LIVE_SITES") != "1")
            Skip = "Reaches every Po app's live site; set PROBE_LIVE_SITES=1 to run it on purpose (F1 quotas).";
        else if (!LiveApp.IsUp)
            Skip = LiveApp.SkipReason;
    }
}

/// <summary>A <see cref="TheoryAttribute"/> that skips when no app is running at BASE_URL.</summary>
public sealed class LiveAppTheoryAttribute : TheoryAttribute
{
    public LiveAppTheoryAttribute()
    {
        if (!LiveApp.IsUp)
            Skip = LiveApp.SkipReason;
    }
}
