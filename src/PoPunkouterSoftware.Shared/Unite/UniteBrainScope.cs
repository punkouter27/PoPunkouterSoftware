namespace PoPunkouterSoftware.Shared;

/// <summary>
/// Where a brain may run (UNITE v4): <c>portable</c> (any conforming app), <c>posture</c> (only a robot held in that
/// posture) or <c>app</c> (only its own app scene), and whether it passed the gate of that scope. A v3 brain has no
/// scope, so it is read the old way: <c>portable</c> means "portable, ready", anything else "portable, not ready".
/// </summary>
public static class UniteBrainScope
{
    public const string Portable = "portable";
    public const string Posture = "posture";
    public const string App = "app";

    /// <summary>The scope and ready of a brain index entry, falling back to the v3 flags when the entry has none.</summary>
    public static (string Scope, bool Ready) Of(string? scope, bool? ready, bool portable) =>
        (string.IsNullOrWhiteSpace(scope) ? Portable : scope, ready ?? portable);

    /// <summary>
    /// Plain words: "Portable, ready", "Gantry posture, ready for the robot", "App brain (PoBasketballUnreal), ready",
    /// "Portable, not ready".
    /// </summary>
    public static string Describe(string? scope, bool ready, bool robotReady, string? posture = null, string? appName = null)
    {
        var what = scope switch
        {
            Posture => string.IsNullOrWhiteSpace(posture) ? "Posture brain" : $"{char.ToUpperInvariant(posture[0])}{posture[1..]} posture",
            App => string.IsNullOrWhiteSpace(appName) ? "App brain" : $"App brain ({appName})",
            _ => "Portable",
        };
        var state = !ready ? "not ready" : robotReady && scope != App ? "ready for the robot" : "ready";
        return $"{what}, {state}";
    }
}
