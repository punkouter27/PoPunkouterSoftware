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
