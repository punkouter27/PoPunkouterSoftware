namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// The one name-based exclusion every read contract has to apply, in one place.
/// Owned by Infrastructure so feature slices (Diag, Portfolio) share it without depending on each other.
/// </summary>
public static class PortfolioIdentity
{
    private static readonly HashSet<string> SelfIdentities = new(StringComparer.Ordinal)
    {
        "apppopunkoutersoftware", "popunkoutersoftware",
        "apppopunkoutersoftware2", "popunkoutersoftware2",
    };

    /// <summary>True when any of the candidate names is this site.</summary>
    public static bool IsSelf(params string?[] candidateNames) =>
        candidateNames.Any(n => SelfIdentities.Contains(NameMatching.Normalize(n)));
}
