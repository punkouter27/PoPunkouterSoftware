using System.Globalization;

namespace PoPunkouterSoftware.Client;

/// <summary>How training speed reads on /global/speed and in the Step 3 panel's speed hint (invariant culture).</summary>
public static class SpeedFormat
{
    public static string BackendLabel(string backend) => backend == "warp" ? "GPU (MuJoCo Warp)" : "CPU";

    public static string Rate(double perS) =>
        perS >= 1000 ? Inv($"{perS / 1000:0.#}k/s") : Inv($"{perS:0}/s");

    public static string Steps(long steps) =>
        steps >= 1_000_000 ? Inv($"{steps / 1e6:0.#}M") : steps >= 1000 ? Inv($"{steps / 1e3:0}k") : steps.ToString(CultureInfo.InvariantCulture);

    public static string Duration(double hours) =>
        hours >= 1 ? Inv($"{hours:0.#} h") : hours * 60 >= 1 ? Inv($"{hours * 60:0} min") : Inv($"{hours * 3600:0} s");

    private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
