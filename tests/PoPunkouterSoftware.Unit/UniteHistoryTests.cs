using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Unit;

/// <summary>
/// /global/history (owner 2026-12-10): the rows the table and the log become, the tiles and charts built from them, and the
/// CSV download. Three grouped facts, not one per rule (the Unit tier is capped at 100).
/// </summary>
public sealed class UniteHistoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static UniteBehaviourRecord Walk => new() { Id = "r1_walk", Title = "Walk", Creature = "unitree_r1_a5", Skill = "walk" };

    private static UniteBehaviourSession Session(string run, string target, string state, double hoursAgo, double? hoursLong) => new()
    {
        BehaviourId = "r1_walk",
        RunId = run,
        Target = target,
        State = state,
        StartedAt = Now.AddHours(-hoursAgo),
        EndedAt = hoursLong is { } h ? Now.AddHours(-hoursAgo + h) : null,
        Checkpoint = "gs://bucket/" + run,
        HasCheckpoint = true,
    };

    [Fact]
    public void Rows_FromTheTableAndTheLog_AreOnePerAction_TheTableWinning()
    {
        var snapshot = new UniteTableSnapshot
        {
            Records = [Walk],
            Sessions =
            [
                Session("run-a", TrainingTargets.Cloud, SessionStates.Finished, 50, 2),
                Session("run-b", TrainingTargets.Laptop, SessionStates.Running, 3, null) with { ContinuedFrom = "run-a" },
            ],
            Candidates = [("r1_walk", new BehaviourCandidateDto { RunId = "run-a", PolicySha256 = "ab", EnvSteps = 12_000_000 })],
            Versions = [("r1_walk", new BehaviourVersionDto { Version = 2, ImprovedFrom = 1, ApprovedAt = Now.AddHours(-40), RunId = "run-a", BrainName = "walk_v2" })],
            ModelJobs = [new ModelImportJobDto { Id = "j1", ModelId = "dog", Primitive = true, State = ModelImportStates.Failed, StartedAt = Now.AddHours(-5), EndedAt = Now.AddHours(-4.5), Error = "boom" }],
            Skills = [new UniteGeneratedSkillRecord { SkillId = "wave", Label = "Wave", UpdatedAt = Now.AddHours(-6), SmokeVerified = true }],
        };

        var live = UniteHistoryBuilder.FromSnapshot(snapshot, Now);

        var a = live.Single(e => e.RunId == "run-a" && e.Kind == HistoryKinds.Training);
        a.Action.Should().Be("Trained on Google Cloud");
        a.Outcome.Should().Be(HistoryOutcomes.Ok);
        a.Hours.Should().Be(2);
        a.EnvSteps.Should().Be(12_000_000, "a run's steps come from its candidate");
        a.BehaviourTitle.Should().Be("Walk");
        a.Creature.Should().Be("unitree_r1_a5");
        var b = live.Single(e => e.RunId == "run-b");
        b.Action.Should().Be("Continued training on the laptop");
        b.Outcome.Should().Be(HistoryOutcomes.Running);
        b.Hours.Should().Be(3, "a running run counts up to now");
        live.Single(e => e.Kind == HistoryKinds.Version).Action.Should().Be("Improved v1 → v2");
        var job = live.Single(e => e.Kind == HistoryKinds.Model);
        job.Outcome.Should().Be(HistoryOutcomes.Failed);
        job.Details.Should().Contain("Error: boom");
        live.Single(e => e.Kind == HistoryKinds.Skill).Action.Should().Contain("Wave");

        // The log: a copy of run-a (the table wins), a run whose behaviour was deleted, and an export.
        var logged = new List<UniteHistoryEntryDto>
        {
            new() { Key = a.Key, At = a.At, Kind = HistoryKinds.Training, Outcome = HistoryOutcomes.Running, Action = "stale" },
            new() { Key = "training:r1_gone:run-z", At = Now.AddDays(-2), Kind = HistoryKinds.Training, Action = "Trained on the laptop" },
            new() { Key = "export:repo:x:1", At = Now.AddHours(-1), Kind = HistoryKinds.Export, Action = "Copied walk_v2 to PoRobotTrain" },
        };

        var merged = UniteHistoryBuilder.Merge(live, logged);

        merged.Should().HaveCount(live.Count + 2);
        merged.Single(e => e.Key == a.Key).Action.Should().Be("Trained on Google Cloud");
        merged.Single(e => e.Key == "training:r1_gone:run-z").Archived.Should().BeTrue();
        merged.Single(e => e.Kind == HistoryKinds.Export).Archived.Should().BeFalse("an export never had a table row");
    }

    [Fact]
    public void Page_TilesChartsAndRankings_CoverTheRangeOnly()
    {
        UniteHistoryEntryDto Run(string run, string target, string outcome, double daysAgo, double hours, string behaviour = "r1_walk") => new()
        {
            Key = $"training:{behaviour}:{run}",
            At = Now.AddDays(-daysAgo),
            Kind = HistoryKinds.Training,
            Target = target,
            Outcome = outcome,
            Hours = hours,
            EnvSteps = 1_000,
            BehaviourId = behaviour,
            BehaviourTitle = behaviour == "r1_walk" ? "Walk" : "Stand",
            Creature = "unitree_r1_a5",
        };

        var all = new List<UniteHistoryEntryDto>
        {
            Run("old", TrainingTargets.Cloud, HistoryOutcomes.Ok, 60, 10),                         // before the range: first run of Walk
            Run("r1", TrainingTargets.Cloud, HistoryOutcomes.Ok, 5, 4),
            Run("r2", TrainingTargets.Cloud, HistoryOutcomes.Failed, 4, 1),
            Run("r3", TrainingTargets.Laptop, HistoryOutcomes.Stopped, 3, 2, "r1_stand"),
            Run("r4", TrainingTargets.Laptop, HistoryOutcomes.Ok, 2, 0.5, "r1_stand"),
            new() { Key = "version:r1_walk:1", At = Now.AddDays(-1), Kind = HistoryKinds.Version, BehaviourId = "r1_walk" },
            new() { Key = "version:r1_stand:1", At = Now.AddDays(-1.5), Kind = HistoryKinds.Version, BehaviourId = "r1_stand" },
            new() { Key = "export:x", At = Now.AddHours(-2), Kind = HistoryKinds.Export },
        };

        var page = UniteHistoryBuilder.Build(all, days: 7, Now, cloudUsdPerHour: 0.5, speed: null);
        var s = page.Summary;

        page.Entries.Should().HaveCount(7).And.BeInDescendingOrder(e => e.At);
        s.TrainingRuns.Should().Be(4);
        s.Completes.Should().Be(2);
        s.SuccessRate.Should().Be(0.5, "2 finished of 4 ended");
        s.CloudHours.Should().Be(5);
        s.LaptopHours.Should().Be(2.5);
        s.EnvSteps.Should().Be(4_000);
        s.CloudCostUsd.Should().Be(2.5, "5 cloud hours at $0.50");
        page.Entries.Single(e => e.Key.EndsWith(":r3", StringComparison.Ordinal)).CostUsd.Should().BeNull("laptop runs cost nothing");
        // Walk: first run 60 days ago → Complete 1 day ago (59 × 24 h); Stand: 3 → 1.5 days ago (36 h). Median of two.
        s.MedianHoursToComplete.Should().Be((59 * 24 + 36) / 2.0);
        s.BehavioursCompleted.Should().Be(2);

        page.Bucket.Should().Be("day");
        page.ActionsOverTime.Should().OnlyContain(x => x.Points.Count == 8, "seven days and today, dense");
        page.ActionsOverTime.Select(x => x.Name).Should().Equal("Training", "Complete / Improve", "Export");
        page.ActionsOverTime.Sum(x => x.Points.Sum(p => p.Value)).Should().Be(7);
        page.TrainingOutcomes.Select(x => x.Name).Should().Equal("Finished", "Stopped", "Failed");
        page.TopCreatures.Should().ContainSingle().Which.Should().Be(new OpsMetricPoint("unitree_r1_a5", 4));
        page.TopBehaviours.Select(p => p.Label).Should().Equal("Walk", "Stand");

        var unpriced = UniteHistoryBuilder.Build(all, days: 0, Now, cloudUsdPerHour: null, speed: null);
        unpriced.Summary.CloudCostUsd.Should().BeNull();
        unpriced.Entries.Should().HaveCount(8);
        unpriced.Bucket.Should().Be("week", "60 days of history");
        UniteHistoryBuilder.BucketStart(new DateTimeOffset(2026, 12, 13, 23, 0, 0, TimeSpan.Zero), "week")
            .Should().Be(new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc), "weeks start on Monday");
    }

    [Fact]
    public void Speed_Csv_AndTheLogRow_RoundTrip()
    {
        UniteHistoryBuilder.RunStarted(null, "pbu-261128-184550").Should().Be(new DateTimeOffset(2026, 11, 28, 18, 45, 50, TimeSpan.Zero));
        UniteHistoryBuilder.RunStarted("2026-12-01T10:00:00Z", "x").Should().Be(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        UniteHistoryBuilder.RunStarted(null, "stand_r1_gpu10").Should().BeNull();
        var speed = new GlobalSpeedDto
        {
            Runs =
            [
                new GlobalSpeedRunDto { RunId = "a-261209-100000", Place = "Laptop", Backend = "warp", StepsPerS = 20_000 },
                new GlobalSpeedRunDto { RunId = "b-261101-100000", Place = "Laptop", Backend = "warp", StepsPerS = 18_000 },
                new GlobalSpeedRunDto { RunId = "undated", Place = "VM", StepsPerS = 3_000 },
            ],
        };
        UniteHistoryBuilder.SpeedSeries(speed, Now.AddDays(-7)).Should().ContainSingle()
            .Which.Points.Should().ContainSingle(p => p.RunId == "a-261209-100000");

        UniteHistoryCsv.Cell("=HYPERLINK(\"x\")").Should().Be("\"'=HYPERLINK(\"\"x\"\")\"");
        UniteHistoryCsv.Cell("-12.5").Should().Be("-12.5", "a negative number is a number, not a formula");
        UniteHistoryCsv.Cell("a,b").Should().Be("\"a,b\"");
        var csv = UniteHistoryCsv.Build([new UniteHistoryEntryDto { Key = "k", At = Now, Action = "Trained", Details = ["one", "two"], Hours = 1.5 }]);
        csv.Split("\r\n")[0].Should().StartWith("When (UTC),Ended (UTC),Type,Action");
        csv.Should().Contain("2026-12-10 12:00:00,,Training,Trained").And.Contain("1.5").And.Contain("one | two");

        var entry = new UniteHistoryEntryDto
        {
            Key = "training:r1_walk:run-a",
            At = Now,
            EndedAt = Now.AddHours(1),
            Kind = HistoryKinds.Training,
            Action = "Trained",
            BehaviourId = "r1_walk",
            BehaviourTitle = "Walk",
            Target = TrainingTargets.Cloud,
            Outcome = HistoryOutcomes.Stopped,
            RunId = "run-a",
            EnvSteps = 5,
            Hours = 1,
            Details = ["a", "b"],
        };
        var row = UniteEventLog.ToEntity(entry);
        row.RowKey.Should().MatchRegex("^[0-9]{20}-[0-9a-f]{16}$");
        UniteEventLog.RowKey(new UniteHistoryEntryDto { Key = entry.Key, At = entry.At }).Should().Be(row.RowKey, "the same action lands on the same row");
        UniteEventLog.FromEntity(row).Should().BeEquivalentTo(entry);
    }
}
