using System.Globalization;
using System.Text.Json;

namespace PoPunkouterSoftware.Client;

/// <summary>
/// The test conditions the UNITE live player can put a body in: the knobs of the 10 envelope corners
/// (<c>training-envelope.json</c> <c>eval.corners</c>), as <c>docs/unite/tools/unite_eval.py</c> applies them.
/// The worker side is <c>wwwroot/js/unite/unite-sim.js</c> <c>setConditions</c>; the field names match it.
/// </summary>
public sealed record UniteConditions
{
    /// <summary>Sliding friction on every geom; null keeps each geom's own (nominal).</summary>
    public double? Friction { get; init; }
    /// <summary>Added root payload as a fraction of total body mass (e.g. 0.15 = +15% body mass).</summary>
    public double PayloadMassFrac { get; init; }
    public double MotorScale { get; init; } = 1.0;
    public double LatencyMs { get; init; }
    public double SlopeDeg { get; init; }
    public double SlopeHeadingDeg { get; init; }

    /// <summary>A push of this speed in a random direction every 5 s, as in the eval's push corner.</summary>
    public double PushMps { get; init; }

    /// <summary>Uneven ground as the eval models it: the body starts up to this high above the floor.</summary>
    public double RoughM { get; init; }

    /// <summary>Sensor noise at the envelope's minimum levels plus a gyro bias.</summary>
    public bool Noise { get; init; }

    public static UniteConditions Nominal { get; } = new();

    public bool IsNominal => this == Nominal;

    /// <summary>One environment preset: a small, everyday change (the eval corners are the harsh ones).</summary>
    public sealed record Preset(string Name, string Hint, UniteConditions Conditions);

    /// <summary>The live player's presets, mildest first; each changes one or two knobs a little.</summary>
    public static IReadOnlyList<Preset> Presets { get; } =
    [
        new("Calm", "Flat floor, no wind, perfect sensors: the training default.", Nominal),
        new("Slippery floor", "Floor friction 0.6, like polished wood.", new() { Friction = 0.6 }),
        new("Gentle slope", "A gentle 4° incline.", new() { SlopeDeg = 4 }),
        new("Bumpy ground", "Rocky, lumpy ground up to 3 cm high: the trainer's rough terrain at its envelope edge.", new() { RoughM = 0.03 }),
        new("Light nudges", "A soft 0.3 m/s push in a random direction every 5 s.", new() { PushMps = 0.3 }),
        new("Carrying a bag", "+5 % body mass on the torso.", new() { PayloadMassFrac = 0.05 }),
        new("Real-robot feel", "Sensor noise, 20 ms action delay and motors at 90 %.", new() { Noise = true, LatencyMs = 20, MotorScale = 0.9 }),
    ];

    /// <summary>
    /// One eval corner's spec as conditions. Mirrors <c>conditionsFromCorner</c> in unite-sim.js and the keys
    /// <c>unite_eval._apply_corner</c> reads; an unknown key is ignored there too.
    /// </summary>
    public static UniteConditions FromCorner(IReadOnlyDictionary<string, JsonElement> spec)
    {
        var c = new UniteConditions();
        foreach (var (key, value) in spec)
        {
            double Num() => value.ValueKind == JsonValueKind.Number
                ? value.GetDouble()
                : double.Parse(value.GetString() ?? "0", CultureInfo.InvariantCulture);

            c = key switch
            {
                "floor_friction" => c with { Friction = Num() },
                "base_payload_mass_frac" => c with { PayloadMassFrac = Num() },
                "motor_strength_scale" => c with { MotorScale = Num() },
                "action_latency_ms" => c with { LatencyMs = Num() },
                "push_max_mps" => c with { PushMps = Num() },
                "terrain_slope_max_deg" => c with { SlopeDeg = Num() },
                "terrain_rough_max_m" => c with { RoughM = Num() },
                "obs_noise" or "imu_gyro_bias_rad_s" => c with { Noise = true },
                _ => c,
            };
        }

        return c;
    }

    /// <summary>The name of the corner these conditions are exactly, or null for a custom mix.</summary>
    public string? CornerName(IReadOnlyDictionary<string, Dictionary<string, JsonElement>> corners) =>
        corners.FirstOrDefault(kv => FromCorner(kv.Value) == this).Key;

    /// <summary>The object the worker's <c>setConditions</c> takes (camelCase, as unite-sim.js names them).</summary>
    public object ToJs() => new
    {
        friction = Friction,
        payloadMassFrac = PayloadMassFrac,
        motorScale = MotorScale,
        latencyMs = LatencyMs,
        slopeDeg = SlopeDeg,
        slopeHeadingDeg = SlopeHeadingDeg,
        pushMps = PushMps,
        roughM = RoughM,
        noise = Noise,
    };
}
