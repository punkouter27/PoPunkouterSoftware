namespace PoPunkouterSoftware.Shared;

/// <summary>Small text helpers used on both sides of the wire (server messages and /global pages).</summary>
public static class TextFormat
{
    /// <summary>The first 12 characters of a SHA-256, or <paramref name="empty"/> when there is none.</summary>
    public static string ShortSha(string? sha, string empty = "–") =>
        string.IsNullOrEmpty(sha) ? empty : sha[..Math.Min(12, sha.Length)];

    /// <summary><paramref name="text"/> cut to <paramref name="max"/> characters with a trailing ellipsis.</summary>
    public static string Truncate(string? text, int max) =>
        string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : string.Concat(text.AsSpan(0, max), "…");
}

/// <summary>UNITE creature ids every project agrees on.</summary>
public static class UniteCreatures
{
    /// <summary>The Unitree R1: the owner's physical robot and the default creature everywhere.</summary>
    public const string R1 = "unitree_r1_a5";

    /// <summary><paramref name="creature"/>, or the R1 when it is empty.</summary>
    public static string OrDefault(string? creature) => string.IsNullOrEmpty(creature) ? R1 : creature;
}
