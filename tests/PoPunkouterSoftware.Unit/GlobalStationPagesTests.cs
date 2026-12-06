using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Unit;

/// <summary>
/// Fleet and lessons checks on the committed GLOBAL snapshot.
/// </summary>
public sealed class GlobalStationPagesTests
{
    private static string SnapshotDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PoPunkouterSoftware.slnx")))
            dir = dir.Parent;

        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("Repo root not found"),
            "src", "PoPunkouterSoftware.Api", "App_Data", "global");
    }

    // ─── Fleet ───────────────────────────────────────────────────────────────

    [Fact]
    public void Fleet_ReadsTheCiRunFieldsGhWritesInCamelCase()
    {
        var runs = new GlobalDataStore(SnapshotDir()).LoadFleetView().Repos
            .Select(r => r.Ci.LatestRun).Where(r => r is not null).ToList();

        if (runs.Count == 0)
        {
            // When the committed fleet.json snapshot was crawled offline (no gh runs), verify camelCase CI-run
            // deserialization deterministically against an inline fixture so transient gh outages never break Unit.
            var dir = Path.Combine(Path.GetTempPath(), $"po-fleet-ci-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                File.WriteAllText(Path.Combine(dir, "fleet.json"), """
                    {"generated":"2026-12-04T00:00:00Z","repos":{"PoSample":{"name":"PoSample","is_git":true,"ci":{"latest_run":{"conclusion":"success","createdAt":"2026-12-04T01:00:00Z","workflowName":"Build & Deploy"}}}}}
                    """);
                runs = new GlobalDataStore(dir).LoadFleetView().Repos
                    .Select(r => r.Ci.LatestRun).Where(r => r is not null).ToList();
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        runs.Should().NotBeEmpty();
        runs.Should().OnlyContain(r => r!.CreatedAt != null && !string.IsNullOrEmpty(r.WorkflowName),
            "the Fleet page shows each run's workflow and age");
    }

    // ─── Lessons ─────────────────────────────────────────────────────────────

    [Fact]
    public void Lessons_CarryEveryPlaceTheyWereFound()
    {
        var lessons = new GlobalDataStore(SnapshotDir()).LoadLessons();

        lessons.Should().Contain(l => l.Sources.Count > 1, "a bullet found in several repos keeps each source");
        lessons.Where(l => !l.Manual).Should().OnlyContain(l => l.Sources.Count > 0 && l.Sources.All(s => !string.IsNullOrEmpty(s.File)));
    }
}
