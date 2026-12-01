using System.Text.Json;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>
/// docs/global-standards/blazor/shell.json: the Po shell as numbers (title top-left, email top-right, version stamp
/// bottom-right / after the content on phones). The shell assertions read their thresholds from here, so this repo is
/// checked against the same spec every Po Blazor repo copies.
/// </summary>
internal static class ShellSpec
{
    private static readonly Lazy<JsonElement> Spec = new(() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "shell.json"))).RootElement.Clone());

    public static int PhoneMaxWidth => Spec.Value.GetProperty("phoneMaxWidth").GetInt32();
    public static string TitleSelector => Spec.Value.GetProperty("title").GetProperty("selector").GetString()!;
    public static float TitleMaxLeft => Spec.Value.GetProperty("title").GetProperty("maxLeftFraction").GetSingle();
    public static string EmailSelector => Spec.Value.GetProperty("email").GetProperty("selector").GetString()!;
    public static float EmailMinRight => Spec.Value.GetProperty("email").GetProperty("minRightFraction").GetSingle();
    public static string StampSelector => Spec.Value.GetProperty("stamp").GetProperty("selector").GetString()!;
    public static string StampPattern => Spec.Value.GetProperty("stamp").GetProperty("pattern").GetString()!;
    public static float StampMinRight => Spec.Value.GetProperty("stamp").GetProperty("minRightFraction").GetSingle();
    public static float StampDesktopMinBottom => Spec.Value.GetProperty("stamp").GetProperty("desktopMinBottomFraction").GetSingle();
}
