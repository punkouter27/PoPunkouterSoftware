using System.Text.Json;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Reads the committed Google Cloud / Colab credits snapshot (<c>App_Data/global/cloud_credits.json</c>).
/// Returns null when the file is missing or unreadable so the UNITE Home page degrades cleanly.
/// </summary>
internal static class CloudCreditsReader
{
    public const string FileName = "cloud_credits.json";

    public static CloudCreditsDto? Read(string? contentRoot, string? repoRoot = null)
    {
        var path = ResolvePath(contentRoot, repoRoot);
        if (path is null)
            return null;

        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize(json, GlobalJsonContext.Default.CloudCreditsDto);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static string? ResolvePath(string? contentRoot, string? repoRoot)
    {
        if (!string.IsNullOrWhiteSpace(contentRoot))
        {
            var candidate = Path.Combine(contentRoot, "App_Data", "global", FileName);
            if (File.Exists(candidate))
                return candidate;
        }
        if (!string.IsNullOrWhiteSpace(repoRoot))
        {
            var candidate = Path.Combine(repoRoot, "src", "PoPunkouterSoftware.Api", "App_Data", "global", FileName);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }
}
