using System.Globalization;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>Shared formatting for training speed, steps, durations, and accuracy across /global pages (invariant culture).</summary>
public static class SpeedFormat
{
    public static string Rate(double perS) =>
        perS >= 1000 ? Inv($"{perS / 1000:0.#}k/s") : Inv($"{perS:0}/s");

    public static string Steps(long steps) =>
        steps >= 1_000_000 ? Inv($"{steps / 1e6:0.#}M") : steps >= 1000 ? Inv($"{steps / 1e3:0}k") : steps.ToString(CultureInfo.InvariantCulture);

    public static string Duration(double hours) =>
        hours >= 1 ? Inv($"{hours:0.#} h") : hours * 60 >= 1 ? Inv($"{hours * 60:0} min") : Inv($"{Math.Max(1, Math.Round(hours * 3600)):0} s");

    public static string DurationMinutes(double? minutes) => minutes switch
    {
        null => "—",
        < 0.5 => "under 1 min",
        < 60 => Inv($"{minutes.Value:0} min"),
        _ => Inv($"{minutes.Value / 60:0.0} h"),
    };

    public static string Accuracy(BehaviourResultDto r) => r switch
    {
        { TrackErrorDegrees: { } deg } => Inv($"off by {deg:0.0}°"),
        { SpeedErrorMps: { } mps } => Inv($"off by {mps:0.00} m/s"),
        _ => "—",
    };

    private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
