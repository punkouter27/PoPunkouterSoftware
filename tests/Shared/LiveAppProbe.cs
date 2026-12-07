namespace PoPunkouterSoftware.Tests;

/// <summary>
/// The app the E2E tiers talk to (BASE_URL, default http://localhost:8000) and the <c>/health/live</c> probe both
/// tiers start from. Linked into E2EAPI and E2EUI; each tier adds its own checks on top.
/// </summary>
internal static class LiveAppProbe
{
    public static string BaseUrl { get; } =
        (Environment.GetEnvironmentVariable("BASE_URL") ?? "http://localhost:8000").TrimEnd('/');

    public static string NoAppReason =>
        $"No app is answering at {BaseUrl}/health/live. Start it with ./scripts/run-dev.ps1 (or set BASE_URL "
        + "to a running instance), then rerun. E2E tiers are local-only and never run in CI.";

    /// <summary>A client for the probe. A cold App Service (when BASE_URL is production) can take tens of seconds to answer.</summary>
    public static HttpClient NewClient() =>
        new() { Timeout = TimeSpan.FromSeconds(BaseUrl.Contains("localhost", StringComparison.Ordinal) ? 5 : 90) };

    /// <summary>True when <c>/health/live</c> answers with success.</summary>
    public static bool IsLive(HttpClient http)
    {
        try
        {
            return http.GetAsync($"{BaseUrl}/health/live").GetAwaiter().GetResult().IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }
}
