namespace PoPunkouterSoftware.Shared;

/// <summary>
/// The one UNITE status of a brain on the <c>/global</c> pages (vault, RL summary, training reports, queue
/// tags): <see cref="Portable"/> (passed all 10 test conditions; every app may load it), <see cref="Dev"/>
/// (trained against the UNITE interface, 131 observations → 28 actions, or published to the brain store,
/// but not portable yet) or <see cref="None"/> (an app-only brain).
/// </summary>
public static class GlobalUniteStatus
{
    public const string Portable = "portable";
    public const string Dev = "dev";
    public const string None = "none";

    /// <summary>The UNITE interface every portable brain speaks (docs/unite contract.json).</summary>
    public const int Obs = 131;
    public const int Act = 28;

    public static string Label(string? status) => status switch
    {
        Portable => "UNITE portable",
        Dev => "UNITE dev",
        _ => "Not UNITE",
    };

    /// <summary>
    /// The status of one <c>.onnx</c> file: a match in the brain store index (<c>docs/unite/brains.json</c>)
    /// by brain name, or by file name within the same app, decides portable vs dev; otherwise the
    /// UNITE interface (131 → 28) makes it a dev brain and anything else is not UNITE.
    /// </summary>
    public static string Of(string repo, string fileName, int? obs, int? act, IEnumerable<GlobalUniteBrainDto> published)
    {
        var stem = fileName.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase) ? fileName[..^5] : fileName;
        var matches = published.Where(b =>
                string.Equals(b.Name, stem, StringComparison.OrdinalIgnoreCase)
                || (string.Equals(b.App, repo, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(b.File, fileName, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (matches.Any(b => b.Portable))
            return Portable;
        return matches.Count > 0 || (obs == Obs && act == Act) ? Dev : None;
    }
}
