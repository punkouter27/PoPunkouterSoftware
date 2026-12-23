using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>Shared UNITE brain store constants and display helpers.</summary>
public static class GlobalBrainStore
{
    /// <summary>The default creature: the owner's physical robot is a Unitree R1.</summary>
    public const string DefaultCreature = UniteCreatures.R1;

    public static string GalleryUrl(string relative) => $"/api/global/unite/gallery/{relative}";

    /// <summary>Plain-English name of an evaluation corner ("friction_lo" → "Slippery").</summary>
    public static string CornerLabel(string corner, string? modelId = null) => corner switch
    {
        "nominal" => "Calm",
        "friction_lo" => "Slippery",
        "friction_hi" => "High grip",
        "payload_hi" => "Heavy load",
        "motor_weak" => "Weak motors",
        "latency_max" => "Delayed",
        "slope" => string.IsNullOrEmpty(modelId) || string.Equals(modelId, DefaultCreature, StringComparison.OrdinalIgnoreCase)
            ? "8° slope"
            : "5° slope",
        "push" => "Side push",
        "rough" => "Rough floor",
        "obs_noise" or "sensor_noise" => "Sensor noise",
        "shove_hard" => "Heavy shove",
        "shove_rapid" => "Rapid shoves",
        "tip_knock" => "Tipping knock",
        "slip_shove" => "Slippery shove",
        "rough_slope_shove" => "Slope + rock shove",
        _ => corner.Length > 0 ? char.ToUpperInvariant(corner[0]) + corner[1..].Replace('_', ' ') : corner,
    };
}
