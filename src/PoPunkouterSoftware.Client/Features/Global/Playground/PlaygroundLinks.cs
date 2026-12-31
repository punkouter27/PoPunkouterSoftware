namespace PoPunkouterSoftware.Client;

/// <summary>Links into The Playground (<c>/playground</c>).</summary>
public static class PlaygroundLinks
{
    private const string Path = "/playground";

    /// <summary>Opens The Playground with <paramref name="brainName"/> spawned, selected and followed.</summary>
    public static string For(string brainName) => $"{Path}?brain={Uri.EscapeDataString(brainName)}";

    /// <summary>Opens The Playground with multiple brains spawned side-by-side in a comparison lineup (e.g. an 8-way RL Matrix).</summary>
    public static string ForMany(IEnumerable<string> brainNames)
    {
        var list = brainNames.Where(b => !string.IsNullOrWhiteSpace(b)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return list.Count switch
        {
            0 => Path,
            1 => For(list[0]),
            _ => $"{Path}?brains={Uri.EscapeDataString(string.Join(",", list))}",
        };
    }

    /// <summary>
    /// The behaviour a brain made by Mark Complete (<c>&lt;behaviour id&gt;_v&lt;n&gt;</c>) or candidate staging
    /// (<c>&lt;behaviour id&gt;_cand</c>) belongs to. Null for a brain published some other way.
    /// </summary>
    public static (string BehaviourId, int Version)? Behaviour(string brainName)
    {
        if (brainName.EndsWith("_cand", StringComparison.Ordinal) && brainName.Length > 5)
            return (brainName[..^5], 0);
        var cut = brainName.LastIndexOf("_v", StringComparison.Ordinal);
        return cut > 0 && int.TryParse(brainName.AsSpan(cut + 2), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var version)
            ? (brainName[..cut], version)
            : null;
    }
}
