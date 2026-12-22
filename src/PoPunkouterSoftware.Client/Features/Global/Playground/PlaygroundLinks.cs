namespace PoPunkouterSoftware.Client;

/// <summary>Links into The Playground (<c>/playground</c>).</summary>
public static class PlaygroundLinks
{
    private const string Path = "/playground";

    /// <summary>Opens The Playground with <paramref name="brainName"/> spawned, selected and followed.</summary>
    public static string For(string brainName) => $"{Path}?brain={Uri.EscapeDataString(brainName)}";

    /// <summary>
    /// The behaviour a brain made by Mark Complete belongs to: its name is <c>&lt;behaviour id&gt;_v&lt;n&gt;</c>. Null for
    /// a brain published some other way.
    /// </summary>
    public static (string BehaviourId, int Version)? Behaviour(string brainName)
    {
        var cut = brainName.LastIndexOf("_v", StringComparison.Ordinal);
        return cut > 0 && int.TryParse(brainName.AsSpan(cut + 2), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var version)
            ? (brainName[..cut], version)
            : null;
    }
}
