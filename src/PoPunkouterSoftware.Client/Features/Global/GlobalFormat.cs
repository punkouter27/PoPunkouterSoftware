using System.Globalization;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>Formatting shared by the <c>/global</c> pages.</summary>
public static class GlobalFormat
{
    public static string Bytes(long? bytes)
    {
        if (bytes is null or 0)
            return "0 GB";

        double value = Math.Abs(bytes.Value);
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        var text = unit <= 1
            ? value.ToString("0", CultureInfo.InvariantCulture)
            : value.ToString("0.0", CultureInfo.InvariantCulture);
        return $"{text} {units[unit]}";
    }

    public static string Number(int value) => value.ToString("N0", CultureInfo.InvariantCulture);

    public static string Ago(DateTimeOffset? when) =>
        when is { } value ? RelativeTime.FormatDetailed(DateTimeOffset.UtcNow - value) : "never";

    public static string Milliseconds(double? ms) =>
        ms is null or 0 ? "—" : ms.Value.ToString("0.0", CultureInfo.InvariantCulture) + " ms";

    /// <summary>The one timestamp format on every /global page: local time, <c>yyyy-MM-dd HH:mm</c>.</summary>
    public static string Stamp(DateTimeOffset? when) =>
        when is { } value ? value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "never";

    /// <summary>The freshness line under every page title: "Crawled 2026-11-30 07:00 · 3h ago".</summary>
    public static string Crawled(DateTimeOffset? when) =>
        when is null ? "Not crawled yet" : $"Crawled {Stamp(when)} · {Ago(when)} ago";

    public static string Shorten(string? text, int max) =>
        string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : string.Concat(text.AsSpan(0, max), "…");

    /// <summary>Display name for a crawler repo kind (unity, unreal, blazor, …).</summary>
    public static string KindLabel(string? kind) => kind switch
    {
        "unity" => "Unity",
        "unreal" => "Unreal",
        "blazor" => "Blazor",
        "dotnet" => ".NET",
        "python" => "Python",
        "web" => "Web",
        "folder" => "Folder",
        null or "" => "Other",
        _ => kind,
    };

    /// <summary>True when a CI conclusion counts as failing (one rule: <see cref="GlobalCi.IsFailing"/>).</summary>
    public static bool CiFailing(string? conclusion) => GlobalCi.IsFailing(conclusion);

    /// <summary>Status tone for a GitHub Actions conclusion.</summary>
    public static StatusTone CiTone(string? conclusion) =>
        GlobalCi.IsFailing(conclusion) ? StatusTone.Bad : conclusion?.ToLowerInvariant() switch
        {
            "success" => StatusTone.Good,
            "cancelled" => StatusTone.Warn,
            _ => StatusTone.Muted,
        };

    /// <summary>owner/repo from a repo's slug or its GitHub remote; null when it is not on GitHub.</summary>
    public static string? Slug(string? remote, string? slug)
    {
        if (slug is { Length: > 0 })
            return slug;
        var r = remote?.Trim();
        const string prefix = "https://github.com/";
        if (r is null || !r.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;
        var path = r[prefix.Length..].TrimEnd('/');
        return path.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? path[..^4] : path;
    }

    public static StatusTone StageTone(string stage) => stage switch
    {
        "shipped" or "ready" => StatusTone.Good,
        "polishing" => StatusTone.Warn,
        "playable" => StatusTone.Info,
        _ => StatusTone.Muted,
    };

    /// <summary>Workspace-relative path → the GitHub URL for the same file, when the remote is known.</summary>
    public static string? GitHubPath(string? remote, string? slug, string? relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
            return null;

        var repo = Slug(remote, slug);
        if (repo is not { Length: > 0 })
            return null;

        // Crawl paths are workspace-relative ("PoBox/SCREENSHOTS/a.gif"); inside the repo on GitHub
        // the leading repo folder must go, or the link points at PoBox/blob/HEAD/PoBox/….
        var name = repo[(repo.LastIndexOf('/') + 1)..];
        var path = relativePath.StartsWith(name + "/", StringComparison.OrdinalIgnoreCase)
            ? relativePath[(name.Length + 1)..]
            : relativePath;
        return $"https://github.com/{repo}/blob/HEAD/{path}";
    }

    /// <summary>The repo a workspace-relative path belongs to (<c>PoBox/Assets/x.onnx</c> → <c>PoBox</c>).</summary>
    public static string RepoOf(string relativePath) =>
        relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
}
