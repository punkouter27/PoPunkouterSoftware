using System.Text.Json;
using System.Text.RegularExpressions;
using PoPunkouterSoftware.Client;
using PoPunkouterSoftware.Infrastructure;

namespace PoPunkouterSoftware.Unit;

/// <summary>
/// The live player's test conditions: every envelope eval corner maps to conditions (and back to its name), and the
/// fields the page sends are exactly the ones unite-sim.js <c>setConditions</c> reads.
/// </summary>
public sealed partial class UniteConditionsTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PoPunkouterSoftware.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repo root not found");
    }

    private static Dictionary<string, Dictionary<string, JsonElement>> Corners() =>
        new GlobalDataStore(Path.Combine(RepoRoot(), "src", "PoPunkouterSoftware.Api", "App_Data", "global"))
            .LoadUniteGallery().Corners;

    [Fact]
    public void TheGallery_CarriesTheTenEvalCorners()
    {
        Corners().Keys.Should().BeEquivalentTo(
            ["nominal", "friction_lo", "friction_hi", "payload_hi", "motor_weak", "latency_max", "push", "slope", "rough", "sensor_noise"]);
    }

    [Fact]
    public void EveryCorner_MapsToDistinctConditions_AndBackToItsName()
    {
        var corners = Corners();
        var mapped = corners.ToDictionary(kv => kv.Key, kv => UniteConditions.FromCorner(kv.Value));

        mapped["nominal"].IsNominal.Should().BeTrue();
        mapped.Values.Distinct().Should().HaveCount(corners.Count, "each corner changes something different");
        foreach (var (name, conditions) in mapped)
            conditions.CornerName(corners).Should().Be(name);
    }

    [Fact]
    public void Corners_SetTheEvalValues()
    {
        var c = Corners().ToDictionary(kv => kv.Key, kv => UniteConditions.FromCorner(kv.Value));

        c["friction_lo"].Friction.Should().Be(0.3);
        c["payload_hi"].PayloadMassFrac.Should().Be(0.15);
        c["motor_weak"].MotorScale.Should().Be(0.8);
        c["latency_max"].LatencyMs.Should().Be(25.0);
        c["push"].PushMps.Should().Be(0.8);
        c["slope"].SlopeDeg.Should().Be(8.0);
        c["rough"].RoughM.Should().Be(0.03);
        c["sensor_noise"].Noise.Should().BeTrue();
    }

    [Fact]
    public void ACustomMix_HasNoCornerName()
    {
        (UniteConditions.Nominal with { SlopeDeg = 3 }).CornerName(Corners()).Should().BeNull();
    }

    [GeneratedRegex(@"export const NOMINAL = Object\.freeze\(\{(?<body>.*?)\}\);", RegexOptions.Singleline)]
    private static partial Regex NominalBlock();

    [GeneratedRegex(@"(?<name>[a-zA-Z]+):")]
    private static partial Regex FieldName();

    [Fact]
    public void TheFieldsSent_AreTheFieldsTheWorkerReads()
    {
        var js = File.ReadAllText(Path.Combine(RepoRoot(), "src", "PoPunkouterSoftware.Client", "wwwroot", "js", "unite", "unite-sim.js"));
        var block = NominalBlock().Match(js);
        block.Success.Should().BeTrue("unite-sim.js declares NOMINAL");
        var jsFields = FieldName().Matches(block.Groups["body"].Value).Select(m => m.Groups["name"].Value);

        var sent = JsonSerializer.SerializeToElement(UniteConditions.Nominal.ToJs())
            .EnumerateObject().Select(p => p.Name);

        sent.Should().BeEquivalentTo(jsFields);
    }
}
