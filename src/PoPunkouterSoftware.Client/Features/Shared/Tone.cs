using Radzen;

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

/// <summary>The one place a <see cref="StatusTone"/> becomes a colour: a CSS modifier or a Radzen badge style.</summary>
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

    /// <summary>
    /// The RadzenBadge style for a tone. The four status fills are the dark, white-text ones bridged in
    /// modern-ui.css (--rz-success … --rz-info); muted is Base, restyled there as a neutral pill.
    /// </summary>
    public static BadgeStyle Badge(this StatusTone tone) => tone switch
    {
        StatusTone.Good => BadgeStyle.Success,
        StatusTone.Warn => BadgeStyle.Warning,
        StatusTone.Bad => BadgeStyle.Danger,
        StatusTone.Info => BadgeStyle.Info,
        _ => BadgeStyle.Base,
    };
}
