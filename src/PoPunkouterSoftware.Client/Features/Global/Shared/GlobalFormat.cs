using System.Globalization;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>Formatting shared by the <c>/global</c> pages.</summary>
public static class GlobalFormat
{
    public static string Ago(DateTimeOffset? when) =>
        when is { } value ? RelativeTime.FormatDetailed(DateTimeOffset.UtcNow - value) : "never";

    /// <summary>The one timestamp format on every /global page: local time, <c>yyyy-MM-dd HH:mm</c>.</summary>
    public static string Stamp(DateTimeOffset? when) =>
        when is { } value ? value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "never";

    /// <summary>A running time: "42 min" under an hour, else "3 h 5 min" (negative reads as "0 min").</summary>
    public static string Elapsed(TimeSpan elapsed) =>
        elapsed < TimeSpan.Zero ? "0 min"
        : elapsed.TotalHours >= 1 ? $"{(int)elapsed.TotalHours} h {elapsed.Minutes} min"
        : $"{Math.Max(1, (int)elapsed.TotalMinutes)} min";

    public static string Shorten(string? text, int max) => TextFormat.Truncate(text, max);

    /// <summary>First non-empty trimmed line of command/API output, or <c>"Done."</c> when blank.</summary>
    public static string FirstLine(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? "Done."
            : text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "Done.";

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
}
