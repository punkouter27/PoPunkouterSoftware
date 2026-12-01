using System.Text.Json;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Unit;

/// <summary>
/// /global/speed reads speed.json from scripts/global/build_global_data.py --only speed: its camelCase keys must land on
/// <see cref="GlobalSpeedDto"/> (a renamed key would show an empty page, not an error).
/// </summary>
public sealed class GlobalSpeedTests
{
    [Fact]
    public void SpeedJson_FromTheCrawler_MapsOntoTheDto()
    {
        const string json = """
            {"generated":"2026-12-01T17:00:00-05:00","ledger":"docs/unite/speed/runs.jsonl","cloudUsdPerHour":0.08,
             "places":[{"name":"WIN-X","backend":"warp","kind":"laptop","cpu":"Intel","logicalCores":24,"ramGb":31.7,
                        "gpu":"RTX","cloudMachineType":null,"zone":null,"runs":6,"envSteps":167000000,"hours":2.1,
                        "medianStepsPerS":23324.0,"bestStepsPerS":42575.3,"hoursPer10M":0.12,"usdPer10M":0.0,
                        "lastUsed":"2026-12-01","derivedRuns":6}],
             "runs":[{"runId":"stand_r1_gpu10","place":"WIN-X","backend":"warp","creature":"unitree_r1_a5","skill":"stand",
                      "numEnvs":8192,"envSteps":14942208,"wallS":600.9,"stepsPerS":25094.0,"started":null,"derived":true,
                      "source":"docs/unite/tasks/poboxunreal/runs/stand_r1_gpu10/train_log.csv"}]}
            """;

        var dto = JsonSerializer.Deserialize(json, GlobalJsonContext.Default.GlobalSpeedDto)!;

        dto.CloudUsdPerHour.Should().Be(0.08);
        var place = dto.Places.Should().ContainSingle().Subject;
        place.Backend.Should().Be("warp");
        place.MedianStepsPerS.Should().Be(23324.0);
        place.HoursPer10M.Should().Be(0.12);
        place.UsdPer10M.Should().Be(0.0);
        place.LogicalCores.Should().Be(24);
        var run = dto.Runs.Should().ContainSingle().Subject;
        run.NumEnvs.Should().Be(8192);
        run.Derived.Should().BeTrue();
        run.StepsPerS.Should().Be(25094.0);
    }
}
