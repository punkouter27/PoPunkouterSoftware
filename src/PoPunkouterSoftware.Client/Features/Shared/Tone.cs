namespace PoPunkouterSoftware.Client;

/// <summary>
/// The five status tones every badge, KPI tile and dot in the app speaks: good, warn, bad, info and
/// a neutral muted. Pages map their own domain words (a CI conclusion, a disk safety class, a
/// diag status) to one of these; only this file maps a tone to how it looks.
/// </summary>
public enum StatusTone
{
    Muted,
    Good,
    Warn,
    Bad,
    Info,
}

/// <summary>The one place a <see cref="StatusTone"/> becomes a CSS modifier.</summary>
public static class Tone
{
    /// <summary>The lower-case word used in CSS modifiers: <c>is-good</c>, <c>app-kpi--bad</c>, <c>data-tone="warn"</c>.</summary>
    public static string Slug(this StatusTone tone) => tone switch
    {
        StatusTone.Good => "good",
        StatusTone.Warn => "warn",
        StatusTone.Bad => "bad",
        StatusTone.Info => "info",
        _ => "muted",
    };
}
