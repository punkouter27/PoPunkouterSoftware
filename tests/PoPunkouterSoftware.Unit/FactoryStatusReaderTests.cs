using PoPunkouterSoftware.Client;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Unit;

/// <summary>/global/factory (owner 2026-12-14): the status.json reader is tolerant. One grouped fact per behaviour (the Unit tier is capped at 100).</summary>
public sealed class FactoryStatusReaderTests
{
    private static string Sample => File.ReadAllText(RepoPaths.At("tests", "fixtures", "factory-status.json"));

    [Fact]
    public void ReadFile_MissingFileOrRoot_IsTheEmptyState_NotAnError()
    {
        var empty = Path.Combine(Path.GetTempPath(), "factory-none-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(empty);
        try
        {
            var missing = FactoryStatusReader.ReadFile(empty);
            missing.HasRun.Should().BeFalse();
            missing.Message.Should().Contain("has not run yet");
            FactoryControls.SetPaused(empty, true, new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
            FactoryControls.SetAutoCreate(empty, false, new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
            var controlled = FactoryStatusReader.ReadFile(empty);
            controlled.HasRun.Should().BeFalse();
            controlled.Factory.Paused.Should().BeTrue();
            controlled.Factory.AutoCreate.Should().BeFalse("saved factory switches remain available before the first run");
            FactoryStatusReader.ReadFile(null).HasRun.Should().BeFalse();
        }
        finally
        {
            Directory.Delete(empty, true);
        }
    }

    [Fact]
    public void Parse_TheContractSample_FillsEveryField()
    {
        var s = FactoryStatusReader.Parse(Sample);

        s.HasRun.Should().BeTrue();
        s.Message.Should().BeNull();
        s.Factory.Mode.Should().Be("training");
        s.Factory.NextCycleAt.Should().Be(new DateTimeOffset(2026, 12, 15, 3, 0, 0, TimeSpan.Zero));
        s.Budget.DayUsd.Should().Be(0.42);
        s.Budget.MonthCapUsd.Should().Be(30.0);
        var run = s.Training.Should().ContainSingle().Subject;
        (run.Iter, run.Iters, run.ElapsedS).Should().Be((1500L, 3000L, 3900d));
        s.Queue.Select(q => q.Id).Should().Equal("behaviour:unitree_r1_a5_walk_slow", "proposal:hold_centre", "behaviour:unitree_r1_a5_stand");
        (s.Queue[0].OwnerRank, s.Queue[0].Score, s.Queue[0].CanMove).Should().Be((1, 8d, true));
        s.Queue[2].CanMove.Should().BeTrue("a run training now keeps its place for its next try");
        (s.Queue[0].StartsAt, s.Queue[0].Lane, s.Queue[1].StartsAt).Should().Be((new DateTimeOffset(2026, 12, 15, 3, 0, 0, TimeSpan.Zero), "colab_gpu", (DateTimeOffset?)null));
        s.Factory.Lanes.Select(l => (l.Id, l.On, l.Manual)).Should().Equal(("colab_gpu", true, false), ("cloud", true, true));
        s.Factory.Lanes[1].BusyUntil.Should().Be(new DateTimeOffset(2026, 12, 15, 3, 10, 0, TimeSpan.Zero));
        FactoryStatusReader.Parse("""{"queue":[{"id":"character:kim-walk","status":"blocked","waiting_for":"character:kim-stand"},{"id":"x:y","status":"blocked"}]}""")
            .Queue.Select(q => q.CanMove).Should().Equal([true, false], "a model's walk waits in line for its stand; needs-code items are listed apart");
        FactoryStatusReader.Parse("""{"queue":[{"behaviour":"old_one","importance":3}]}""").Queue.Single().Id.Should().Be("behaviour:old_one");
        var result = s.Results.Single();
        (result.CornersPassed, result.CornersTotal, result.Accepted, result.Verdict).Should().Be((8, 10, false, "retry"));
        result.Failing.Should().Equal("motor_weak", "push");
        result.Rehearsal.Select(r => (r.Stage, r.Passed)).Should().Equal(("gantry", true), ("low_gain", true), ("supported_floor", true), ("free", false));
        s.Recent.Single().Kind.Should().Be("finished");
        s.Proposals.Single().Score.Should().Be(7.5);
        var ask = s.Requests.Should().ContainSingle().Subject;
        (ask.Kind, ask.App, ask.IsOpen).Should().Be(("asset", "PoOlympicUnreal", true));
        FactoryStatusReader.Parse("""{"requests":[{"id":"d","kind":"decision","status":"done","answer":"yes","characters":["grandma"]}]}""").Requests.Single()
            .Should().Match<FactoryRequestDto>(r => r.Answer == "yes" && r.Characters.Count == 1 && r.Characters[0] == "grandma" && !r.IsOpen);
        ask.Spec.Should().Contain("UE5");
        ask.Blocks.Should().Equal("unitree_r1_a5_sprint");

        var bad = FactoryStatusReader.Parse("{ not json");
        bad.HasRun.Should().BeFalse();
        bad.Message.Should().Contain("not valid JSON");

        FactoryStatusReader.Parse("[1,2]").HasRun.Should().BeFalse();

        // Wrong types and missing parts just become blanks.
        var odd = FactoryStatusReader.Parse("""{"factory": 5, "budget": {"day_usd": "x"}, "training": [7, {"iter": "a"}]}""");
        odd.HasRun.Should().BeTrue();
        odd.Factory.Mode.Should().BeNull();
        odd.Budget.DayUsd.Should().BeNull();
        odd.Training.Should().ContainSingle().Which.Iter.Should().BeNull();
    }

    /// <summary>The Training page's queue words (owner, 2026-12-16): each row names its model, and one line says what starts next and why not yet.</summary>
    [Fact]
    public async Task QueueText_NamesTheModel_AndSaysWhyNothingStartsYet()
    {
        var now = new DateTimeOffset(2026, 12, 17, 4, 0, 0, TimeSpan.Zero);
        var stand = new FactoryQueueDto { Id = "character:kim-stand", Title = "Kim: stand", Creature = "kim", Skill = "stand", Status = "training" };
        var walk = new FactoryQueueDto { Id = "character:kim-walk", Title = "Kim: walk", Creature = "kim", Skill = "walk", Status = "blocked", WaitingFor = stand.Id };
        var kick = new FactoryQueueDto
        {
            Id = "behaviour:kim_kick",
            Title = "Kick",
            Creature = "kim",
            Status = "queued",
            Kind = "behaviour",
            Behaviour = "kim_kick",
            StartsAt = now.AddMinutes(65),
            Lane = "colab_gpu",
        };
        var kneel = new FactoryQueueDto { Id = "behaviour:unitree_r1_a5_kneel", Title = "Kneel", Creature = "unitree_r1_a5", Status = "blocked" };
        var byId = new[] { stand, walk, kick, kneel }.ToDictionary(q => q.Id!);
        var busy = new FactoryLaneDto { Id = "colab_gpu", BusyUntil = now.AddMinutes(50), Creature = "unitree_r1_a5", Skill = "cheer", Manual = true };
        var lanes = new[] { busy, new FactoryLaneDto { Id = "cloud", BusyUntil = now.AddMinutes(20), Creature = "kim", Skill = "stand" } };

        (TrainingQueueText.Model(kick), TrainingQueueText.Behaviour(stand), TrainingQueueText.Model(kneel)).Should().Be(("Kim", "Stand", "Unitree R1"));
        TrainingQueueText.StatusLabel(walk, byId, isNext: false).Should().Be("Waits for Stand");
        TrainingQueueText.StatusLabel(kick, byId, isNext: true).Should().Be("Next");
        TrainingQueueText.StatusLabel(kick, byId, isNext: true, scoreText: "8/10").Should().Be("Next · 8/10");
        TrainingQueueText.StatusLabel(stand, byId, isNext: false, trainingPercent: 42).Should().Be("Training now · 42%");
        TrainingQueueText.StatusLabel(kneel, byId, isNext: false).Should().Be("Waiting");
        TrainingQueueText.Starts(kick, lanes, byId, now).Should().EndWith("· Google Colab").And.StartWith("about ");
        TrainingQueueText.LaneLabel("laptop_gpu").Should().Be("This laptop (GPU)");
        TrainingQueueText.Starts(new FactoryQueueDto { Id = kick.Id, Status = "queued" }, lanes, byId, now, paused: true).Should().Be("stopped");
        var onLanes = new[] { new FactoryLaneDto { Id = "colab_gpu", On = true } };
        TrainingQueueText.Starts(new FactoryQueueDto { Id = kick.Id, Status = "queued" }, onLanes, byId, now, nextCycleAt: now.AddMinutes(5)).Should().StartWith("next check at ");
        TrainingQueueText.Starts(stand, lanes, byId, now).Should().StartWith("ends about ");
        TrainingQueueText.Starts(stand, [], byId, now, estimatedEnd: now.AddMinutes(28)).Should().StartWith("ends about ");
        TrainingQueueText.Starts(stand, lanes, byId, now.AddMinutes(25)).Should().Be("finishing soon");
        TrainingQueueText.Starts(stand, lanes, byId, now.AddMinutes(40)).Should().Be("checking status");
        TrainingQueueText.Starts(walk, lanes, byId, now).Should().Be("after Stand passes");

        var status = new FactoryStatusDto { HasRun = true, Factory = new FactoryInfoDto { Lanes = [.. lanes] } };
        TrainingQueueText.WaitingLine(status, [stand, walk, kick, kneel], now).Should()
            .StartWith("Next to start: Kick (Kim), about ")
            .And.Contain("Google Colab is busy until about")
            .And.Contain("with cheer on Unitree R1 (started by hand)")
            .And.EndWith(", and the factory waits 15 min after a run started by hand ends.");
        TrainingQueueText.WaitingLine(status, [stand, walk, kneel], now).Should().Be("Nothing is waiting to start.");
        status.Factory.Paused = true;
        TrainingQueueText.WaitingLine(status, [kick], now).Should().BeNull("the paused banner says it");

        // Software Factory unified queue: models and behaviors carry distinct Type badges, and WaitingLine skips model items.
        status.Factory.Paused = false;
        var modelItem = new FactoryQueueDto { Id = "request:mesh-zombie", Kind = "model", Title = "Zombie", Creature = "zombie", Status = "queued" };
        TrainingQueueText.IsModel(modelItem).Should().BeTrue();
        TrainingQueueText.TypeLabel(modelItem).Should().Be("Model");
        TrainingQueueText.RequestId(modelItem).Should().Be("mesh-zombie");
        TrainingQueueText.StatusLabel(modelItem, byId, isNext: true).Should().Be("Next to create");
        TrainingQueueText.Starts(modelItem, lanes, byId, now).Should().Be("create model");
        TrainingQueueText.IsModel(kick).Should().BeFalse();
        TrainingQueueText.TypeLabel(kick).Should().Be("Behavior");
        TrainingQueueText.WaitingLine(status, [modelItem, kick], now).Should().StartWith("Next to start: Kick (Kim)");

        var laptopOnlyStatus = new FactoryStatusDto { HasRun = true, Factory = new FactoryInfoDto() };
        var liveIds = new HashSet<string>(StringComparer.Ordinal) { kick.Id! };
        var laptopNext = new FactoryQueueDto { Id = "behaviour:kim_walk", Title = "Walk", Creature = "kim", Status = "queued" };
        TrainingQueueText.WaitingLine(laptopOnlyStatus, [kick, laptopNext], now, activeCount: 1, liveIds: liveIds)
            .Should().Be("Up next: Walk (Kim) — starts once a lane finishes.");
        TrainingQueueText.WaitingLine(laptopOnlyStatus, [kick], now, activeCount: 1, liveIds: liveIds)
            .Should().Be("Nothing is waiting to start.");

        // ResetBehaviourAttempts writes the launched-run count into state.json's attempt_resets so gave_up items re-enter the queue.
        var tempRoot = Path.Combine(Path.GetTempPath(), "factory-reset-" + Guid.NewGuid().ToString("N"));
        try
        {
            var statePath = Path.Combine(tempRoot, FactoryStatusReader.StateRelativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
            File.WriteAllText(statePath, """
                {
                  "launched": ["r1", "r2", "r3"],
                  "runs": {
                    "r1": { "plan": { "creature": "audience_spider8", "skill": "stand" } },
                    "r2": { "env": { "COMMAND": "python unite_train.py --creature audience_spider8 --skill stand --out x" } },
                    "r3": { "plan": { "creature": "grandma", "skill": "stand" } }
                  }
                }
                """);
            FactoryStatusReader.ResetBehaviourAttempts(tempRoot, "audience_spider8", "stand");
            var updated = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(statePath))!;
            updated["attempt_resets"]!["audience_spider8__stand"]!.GetValue<int>().Should().Be(2);

            // OverlayLiveColabProgress refreshes iter/iters/last_line from colab_status.json between factory cycles,
            // and alias IDs in priorities.json (behaviour:grandma_stand vs character:grandma-stand) never create duplicates.
            var statusPath = Path.Combine(tempRoot, FactoryStatusReader.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            File.WriteAllText(statusPath, """
                {
                  "factory": { "mode": "training" },
                  "training": [
                    { "run_id": "colab_live_1", "device": "colab_gpu", "creature": "audience_spider8", "skill": "stand", "iter": 0, "iters": 2000, "last_line": "Starting..." }
                  ],
                  "queue": [
                    { "id": "behaviour:audience_spider8_stand", "kind": "behaviour", "creature": "audience_spider8", "skill": "stand", "behaviour": "audience_spider8_stand", "title": "Spider stand", "status": "gave_up", "attempts": 3 },
                    { "id": "character:grandma-stand", "kind": "character", "creature": "grandma", "skill": "stand", "behaviour": "grandma_stand", "title": "Grandma: stand", "status": "queued" },
                    { "id": "behaviour:grandma_stand", "kind": "behaviour", "creature": "grandma", "skill": "stand", "behaviour": "grandma_stand", "title": "grandma stand", "status": "queued" }
                  ],
                  "requests": [
                    { "id": "mesh-olympic-zombie", "character": "zombie", "kind": "asset", "title": "Human skinned mesh: Zombie", "status": "open" }
                  ]
                }
                """);
            FactoryStatusReader.ResetBehaviourAttempts(tempRoot, "audience_spider8", "stand");
            FactoryPriorities.Save(tempRoot, ["character:grandma-stand", "behaviour:grandma_stand"], new DateTimeOffset(2026, 12, 18, 17, 0, 0, TimeSpan.Zero));
            var zombieContract = Path.Combine(tempRoot, "unite", "creatures", "zombie", "contract.json");
            Directory.CreateDirectory(Path.GetDirectoryName(zombieContract)!);
            File.WriteAllText(zombieContract, "{}");
            var colabStatusPath = Path.Combine(tempRoot, "unite", "cloud_runs", "colab_live_1", "colab_status.json");
            Directory.CreateDirectory(Path.GetDirectoryName(colabStatusPath)!);
            File.WriteAllText(colabStatusPath, """
                { "run_id": "colab_live_1", "status": "running", "iter": 420, "iters": 2000, "last_line": "iter  420/2000 [full_earth] ret=5.20" }
                """);
            var live = FactoryStatusReader.ReadFile(tempRoot);
            var colabRow = live.Training.Should().ContainSingle().Subject;
            (colabRow.Iter, colabRow.Iters, colabRow.LastLine).Should().Be((420L, 2000L, "iter  420/2000 [full_earth] ret=5.20"));
            live.Requests.Single(r => r.Id == "mesh-olympic-zombie").Status.Should().Be("done", "an existing creature folder satisfies its model request immediately");
            live.Queue.Select(q => (q.Id, q.Status)).Should().Equal(
                ("character:grandma-stand", "queued"),
                ("behaviour:audience_spider8_stand", "queued"));

            // ApplyCloudOverlay revives gave_up rows immediately when Azure Table Storage attempt_resets is >= GeneratedAt.
            var gaveUpSnapshot = FactoryStatusReader.Parse("""
                {
                  "generated_at": "2026-12-31T20:00:00Z",
                  "factory": { "mode": "idle" },
                  "queue": [
                    { "id": "behaviour:audience_spider8_stand", "kind": "behaviour", "creature": "audience_spider8", "skill": "stand", "behaviour": "audience_spider8_stand", "title": "Stand upright", "status": "gave_up", "attempts": 3 }
                  ]
                }
                """);
            var resets = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase)
            {
                ["audience_spider8__stand"] = new DateTimeOffset(2026, 12, 31, 20, 15, 0, TimeSpan.Zero),
            };
            FactoryStatusReader.ApplyCloudOverlay(gaveUpSnapshot, null, null, null, attemptResets: resets);
            var revived = gaveUpSnapshot.Queue.Should().ContainSingle().Subject;
            (revived.Status, revived.Attempts).Should().Be(("queued", 0));

            // Shared _factory documents round-trip through UniteBehaviourStore's Azure Table Storage partition.
            var memStore = UniteBehaviourStore.CreateInMemoryForTests(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<UniteBehaviourStore>.Instance,
                new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
            var wrote = await memStore.SaveFactoryDocAsync("attempt_resets", """{"resets":{"audience_spider8__stand":"2026-12-31T20:15:00Z"}}""", now);
            wrote.Should().Be(UniteBehaviourWrite.Ok);
            var (reachable, docJson) = await memStore.GetFactoryDocAsync("attempt_resets");
            (reachable, docJson).Should().Be((true, """{"resets":{"audience_spider8__stand":"2026-12-31T20:15:00Z"}}"""));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }
}
