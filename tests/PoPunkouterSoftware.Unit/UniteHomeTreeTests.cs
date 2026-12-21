using PoPunkouterSoftware.Client;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Unit;

/// <summary>UNITE Home child table simplification: collapsed runs by default, concise nested labels, and 0/N No pass badge.</summary>
public sealed class UniteHomeTreeTests
{
    private static UniteInventoryItemDto Behaviour(string id, string name) => new()
    {
        Category = UniteInventoryCategories.Behaviour,
        Id = id,
        BehaviourId = id,
        Name = name,
        ModelId = "unitree_r1_a5",
        Status = "In progress",
        Details = "supine_glute_bridge · no version yet",
    };

    private static UniteInventoryItemDto Run(string id, string behaviourId, string status, DateTimeOffset updatedAt, string where = "Laptop") => new()
    {
        Category = UniteInventoryCategories.Training,
        Id = id,
        BehaviourId = behaviourId,
        Name = $"Glute Bridge ({id})",
        ModelId = "unitree_r1_a5",
        Status = status,
        Where = where,
        Details = "Stopped after 2 rounds.",
        UpdatedAt = updatedAt,
    };

    [Fact]
    public void UniteHomeTreeTests_Group01()
    {
        Step.Run(nameof(OrderChildren_AndBuildHomeModels), OrderChildren_AndBuildHomeModels);
        Step.Run(nameof(DisplayNameAndItemLine_ShortenNestedRunsWithoutRepeatingTarget), DisplayNameAndItemLine_ShortenNestedRunsWithoutRepeatingTarget);
        Step.Run(nameof(RunStatusResolve_MarksZeroPassFinishedRunsAsWarningNoPass), RunStatusResolve_MarksZeroPassFinishedRunsAsWarningNoPass);
    }

    private static void OrderChildren_AndBuildHomeModels()
    {
        var beh = Behaviour("b1", "Glute Bridge");
        var finished = Run("r_win", "b1", "Finished", new(2026, 12, 9, 23, 53, 12, TimeSpan.Zero));
        var noPass = Run("r_zero", "b1", "No pass", new(2026, 12, 9, 23, 29, 14, TimeSpan.Zero));
        var failed = Run("r_fail", "b1", "Failed", new(2026, 12, 9, 22, 15, 0, TimeSpan.Zero));
        var running = Run("r_live", "b1", "Running · 40%", new(2026, 12, 9, 23, 59, 0, TimeSpan.Zero));
        var orphan = Run("r_orphan", "", "Orphan folder", new(2026, 12, 9, 21, 0, 0, TimeSpan.Zero));

        var collapsed = UniteHomeTree.OrderChildren([beh, finished, noPass, failed, orphan], "all", "", new HashSet<string>());
        collapsed.Select(i => i.Id).Should().Equal("b1", "r_orphan");

        // Nested behaviour runs stay hidden in the default tree even while active (the behaviour row + Training now strip show live status).
        var withActive = UniteHomeTree.OrderChildren([beh, finished, running, failed], "all", "", new HashSet<string>());
        withActive.Select(i => i.Id).Should().Equal("b1");

        var expanded = UniteHomeTree.OrderChildren([beh, finished, noPass, failed], "all", "", new HashSet<string> { "b1" });
        expanded.Select(i => i.Id).Should().Equal("b1", "r_win", "r_zero", "r_fail");

        var trainingFilter = UniteHomeTree.OrderChildren([beh, finished, failed], UniteInventoryCategories.Training, "", new HashSet<string>());
        trainingFilter.Select(i => i.Id).Should().Equal("b1", "r_win", "r_fail");

        var searched = UniteHomeTree.OrderChildren([beh, finished, failed], "all", "fail", new HashSet<string>());
        searched.Select(i => i.Id).Should().Equal("b1", "r_win", "r_fail");

        var pinned = UniteHomeTree.OrderChildren([beh, finished, failed], "all", "", new HashSet<string>(), pinnedRunId: "r_fail");
        pinned.Select(i => i.Id).Should().Equal("b1", "r_fail");

        // BuildHomeModels: keeps every created model (including newly imported/idle models with 0 complete behaviors
        // and 0 active runs); child list under each model contains complete behaviors only (deduplicated against matching store brains).
        var r1Model = new UniteInventoryItemDto { Category = UniteInventoryCategories.Model, Id = "unitree_r1_a5", Name = "Unitree R1" };
        var trainingOnlyModel = new UniteInventoryItemDto { Category = UniteInventoryCategories.Model, Id = "spider8", Name = "Spider 8" };
        var untrainedModel = new UniteInventoryItemDto { Category = UniteInventoryCategories.Model, Id = "untrained_bot", Name = "Untrained Bot" };
        var idleModel = new UniteInventoryItemDto { Category = UniteInventoryCategories.Model, Id = "empty_bot", Name = "Empty Bot" };

        var completeBeh = new UniteInventoryItemDto
        {
            Category = UniteInventoryCategories.Behaviour,
            Id = "r1_walk",
            BehaviourId = "r1_walk",
            Name = "Walk",
            ModelId = "unitree_r1_a5",
            Status = "Complete",
            PublishedBrain = "r1_walk_v1",
            PublishedSha256 = "sha_walk",
            PolicySha256 = "sha_walk",
        };
        var duplicateBrain = new UniteInventoryItemDto
        {
            Category = UniteInventoryCategories.Brain,
            Id = "sha_walk",
            Name = "r1_walk_v1",
            ModelId = "unitree_r1_a5",
            InStore = true,
            Status = "Complete",
            PolicySha256 = "sha_walk",
        };
        var extraStoreBrain = new UniteInventoryItemDto
        {
            Category = UniteInventoryCategories.Brain,
            Id = "sha_stand",
            Name = "r1_stand_v1",
            ModelId = "unitree_r1_a5",
            InStore = true,
            Status = "Deployed",
            PolicySha256 = "sha_stand",
        };
        var legacyBrain = new UniteInventoryItemDto
        {
            Category = UniteInventoryCategories.Brain,
            Id = "sha_old",
            Name = "r1_legacy_v0",
            ModelId = "unitree_r1_a5",
            InStore = true,
            Status = "Legacy (not deployed)",
            PolicySha256 = "sha_old",
        };
        var activeRunOnSpider = new UniteInventoryItemDto
        {
            Category = UniteInventoryCategories.Training,
            Id = "spider_run_1",
            BehaviourId = "spider_crawl",
            ModelId = "spider8",
            Status = "Running · 30%",
        };
        var untrainedOnEmpty = new UniteInventoryItemDto
        {
            Category = UniteInventoryCategories.Behaviour,
            Id = "empty_stand",
            BehaviourId = "empty_stand",
            ModelId = "untrained_bot",
            Status = "Not trained",
        };

        var homeRows = UniteHomeTree.BuildHomeModels([
            r1Model, trainingOnlyModel, untrainedModel, idleModel,
            completeBeh, duplicateBrain, extraStoreBrain, legacyBrain, beh,
            activeRunOnSpider, untrainedOnEmpty
        ]);
        homeRows.Select(m => m.Id).Should().Equal("unitree_r1_a5", "spider8", "untrained_bot", "empty_bot");
        var r1Row = homeRows[0];
        r1Row.HasComplete.Should().BeTrue();
        r1Row.HasInProgress.Should().BeTrue();
        r1Row.CompleteBehaviours.Select(c => c.Name).Should().Equal("r1_stand_v1", "Walk");
        r1Row.InProgressItems.Select(i => i.Name).Should().Equal("Glute Bridge");
        r1Row.AllBehaviours.Select(i => i.Name).Should().Equal("Glute Bridge", "r1_stand_v1", "Walk");
        var spiderRow = homeRows[1];
        spiderRow.HasComplete.Should().BeFalse();
        spiderRow.HasInProgress.Should().BeTrue();
        spiderRow.CompleteBehaviours.Should().BeEmpty();
        spiderRow.InProgressItems.Select(i => i.Id).Should().Equal("spider_run_1");
        spiderRow.AllBehaviours.Select(i => i.Id).Should().Equal("spider_run_1");
        var untrainedRow = homeRows[2];
        untrainedRow.HasComplete.Should().BeFalse();
        untrainedRow.HasInProgress.Should().BeTrue();
        untrainedRow.CompleteBehaviours.Should().BeEmpty();
        untrainedRow.InProgressItems.Select(i => i.Id).Should().Equal("empty_stand");
        untrainedRow.AllBehaviours.Select(i => i.Id).Should().Equal("empty_stand");
        var idleRow = homeRows[3];
        idleRow.HasComplete.Should().BeFalse();
        idleRow.HasInProgress.Should().BeFalse();
        idleRow.CompleteBehaviours.Should().BeEmpty();
        idleRow.AllBehaviours.Should().BeEmpty();

        // Only complete behaviors and published store brains can be watched in 3D; in-progress items stay hidden even with a candidate sha.
        var inProgressWithCandidate = new UniteInventoryItemDto
        {
            Category = UniteInventoryCategories.Behaviour,
            Id = "grandma_stand",
            BehaviourId = "grandma_stand",
            Name = "Grandma: stand",
            ModelId = "grandma",
            Status = "In progress",
            PolicySha256 = "sha_candidate_in_progress",
        };
        UniteHomeTree.CanWatchIn3D(completeBeh).Should().BeTrue();
        UniteHomeTree.CanWatchIn3D(extraStoreBrain).Should().BeTrue();
        UniteHomeTree.CanWatchIn3D(inProgressWithCandidate).Should().BeTrue("trained candidates can be viewed in 3D even before passing 10/10");
        UniteHomeTree.CanWatchIn3D(beh).Should().BeFalse("untrained behaviors with no policy cannot be viewed yet");
        UniteHomeTree.CanWatchIn3D(activeRunOnSpider).Should().BeFalse();
        UniteHomeTree.CanWatchIn3D(legacyBrain).Should().BeFalse();
        UniteHomeTree.CanWatchIn3D(untrainedOnEmpty).Should().BeFalse();

        // Passing unpublished behaviors (5/5 or 10/10) are eligible for Export auto-publish alongside store brains.
        var passingUnpublished = new UniteInventoryItemDto
        {
            Category = UniteInventoryCategories.Behaviour,
            Id = "grandma_hold_centre",
            BehaviourId = "grandma_hold_centre",
            Name = "Hold centre",
            ModelId = "grandma",
            Status = "In progress",
            PolicySha256 = "sha_grandma_hold",
            Corners = new Dictionary<string, bool> { ["a"] = true, ["b"] = true, ["c"] = true, ["d"] = true, ["e"] = true },
        };
        UniteModelPack.UnpublishedReadyBehaviours([passingUnpublished, completeBeh, inProgressWithCandidate], "grandma")
            .Select(i => i.BehaviourId).Should().Equal("grandma_hold_centre");
        UniteModelPack.UnpublishedReadyBehaviours([passingUnpublished, completeBeh], "unitree_r1_a5")
            .Should().BeEmpty();

        // Clear plain-language check/training lines on Home behavior rows.
        var spiderRetry = new UniteInventoryItemDto
        {
            Category = UniteInventoryCategories.Behaviour,
            Id = "audience_spider8_stand",
            BehaviourId = "audience_spider8_stand",
            ModelId = "audience_spider8",
            Skill = "stand",
            Status = "In progress",
            Corners = new Dictionary<string, bool> { ["nominal"] = true, ["friction_lo"] = false, ["push"] = true, ["slope"] = true, ["rough"] = true },
        };
        UniteHomeTree.FailedChecksSummary(spiderRetry).Should().StartWith("failed: ");
        UniteHomeTree.StatusDetailLine(spiderRetry, queuePosition: 1).Should().Be("Last run finished · retrying (4/5)");
        UniteHomeTree.StatusDetailLine(passingUnpublished).Should().Be("Trained 100% · 5/5 checks passed");
    }

    private static void DisplayNameAndItemLine_ShortenNestedRunsWithoutRepeatingTarget()
    {
        var run = Run("unitree_r1_a5_glute_bridge_20261209_235312", "b1", "Finished",
            new(2026, 12, 9, 23, 53, 12, TimeSpan.Zero), where: "Laptop");

        UniteHomeTree.DisplayName(run, isNestedRun: true, TimeZoneInfo.Utc).Should().Be("Dec 9, 23:53 · Laptop");
        UniteHomeTree.DisplayName(run, isNestedRun: false, TimeZoneInfo.Utc).Should().Be("Glute Bridge (unitree_r1_a5_glute_bridge_20261209_235312)");
        UniteHomeTree.ItemLine(run, isNestedRun: true).Should().Be("Stopped after 2 rounds.");

        // Brains lists what belongs to no model in the inventory; Home only counts it.
        var model = new UniteInventoryItemDto { Category = UniteInventoryCategories.Model, Id = "unitree_r1_a5" };
        var gone = new UniteInventoryItemDto { Category = UniteInventoryCategories.Brain, Id = "old", ModelId = "deleted_model" };
        var orphan = new UniteInventoryItemDto { Category = UniteInventoryCategories.Training, Id = "loose" };
        UniteHomeTree.Unlinked([model, run, gone, orphan]).Select(i => i.Id).Should().Equal("old", "loose");

        // The shared "Training now" row says the same things from the inventory and from the factory's status file.
        var home = TrainingNowRow.From(new UniteInventoryItemDto
        {
            Id = "r1",
            ModelId = "unitree_r1_a5",
            Name = "Walk",
            Where = "Laptop",
            BehaviourId = "walk",
            EnvSteps = 2_500_000,
            EtaMinutes = 120,
        });
        home.Title.Should().Be("Unitree R1 · Walk");
        home.Facts.Should().Equal("Laptop", "2.5M steps", "ETA 2.0h");
        var factory = TrainingNowRow.From(new FactoryTrainingDto
        {
            Skill = "walk_slow",
            Creature = "unitree_r1_a5",
            Behaviour = "walk",
            Device = ComputeBackendIds.ColabGpu,
            Iter = 500,
            Iters = 2000,
            ElapsedS = 600,
            HoursBudget = 4,
            LastLine = "iter  500/2000 [mild_dr   ] steps=58982400 ret=2855.69 ep=12.37s falls/min=2.5 lr=3.4e-05",
        });
        factory.Title.Should().Be("walk slow on R1");
        factory.Percent.Should().Be(25);
        factory.Facts.Should().Equal("Google Colab GPU", "step 500/2,000", "10 min of 4h", "ep 12.4s", "2.5 falls/min");
        factory.BehaviourId.Should().Be("walk");
        UniteHomeTree.ItemLine(run, isNestedRun: false).Should().Be("Stopped after 2 rounds. · Laptop");

        var runWithoutDate = Run("unitree_r1_a5_glute_bridge_20261209_221500", "b1", "Failed", default, where: "Laptop");
        runWithoutDate.UpdatedAt = null;
        UniteHomeTree.DisplayName(runWithoutDate, isNestedRun: true, TimeZoneInfo.Utc).Should().Be("Dec 9, 22:15 · Laptop");

        // Software Factory unified In progress strip: active model build jobs map cleanly to TrainingNowRow with Kind="model".
        var buildJob = new ModelImportJobDto
        {
            Id = "job1",
            ModelId = "armchair",
            FileName = "jointed armchair (made from code)",
            Primitive = true,
            State = ModelImportStates.Running,
            StartedAt = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero),
            Steps =
            [
                new ModelImportStepDto { Name = ModelImportSteps.Physics, State = ModelImportStates.Done },
                new ModelImportStepDto { Name = ModelImportSteps.Checks, State = ModelImportStates.Running },
                new ModelImportStepDto { Name = ModelImportSteps.Catalogue, State = ModelImportStates.Pending },
            ],
        };
        var modelRow = TrainingNowRow.From(buildJob, new DateTimeOffset(2026, 12, 17, 12, 0, 15, TimeSpan.Zero));
        modelRow.IsModel.Should().BeTrue();
        modelRow.Title.Should().Be("Armchair · jointed armchair (made from code)");
        modelRow.Percent.Should().Be(50);
        modelRow.Facts.Should().Contain("UNITE checks");
    }

    private static void RunStatusResolve_MarksZeroPassFinishedRunsAsWarningNoPass()
    {
        var zeroPass = new Dictionary<string, bool> { ["nominal"] = false, ["push"] = false };
        var allPass = new Dictionary<string, bool> { ["nominal"] = true, ["push"] = true };
        var partialPass = new Dictionary<string, bool> { ["nominal"] = true, ["push"] = false };

        UniteRunStatus.Resolve(SessionStates.Finished, null, zeroPass).Should().Be(("No pass", "warn"));
        UniteRunStatus.Resolve(SessionStates.Finished, null, allPass).Should().Be(("Finished", "good"));
        UniteRunStatus.Resolve(SessionStates.Finished, null, partialPass).Should().Be(("Finished", "good"));
        UniteRunStatus.Resolve(SessionStates.Finished, null, new Dictionary<string, bool>()).Should().Be(("Finished", "good"));
        UniteRunStatus.Resolve(SessionStates.Running, 42.4, null).Should().Be(("Running · 42%", "info"));
        UniteRunStatus.Resolve(SessionStates.Failed, null, null).Should().Be(("Failed", "bad"));
        UniteRunStatus.Resolve(SessionStates.Stopped, null, null).Should().Be(("Stopped", "warn"));

        // Behaviour status badge distinguishes failed unevaluated runs (e.g. Spot VM reclaim) from generic "In progress".
        UniteRunStatus.ResolveBehaviour(false, false, BehaviourStatuses.InProgress, SessionStates.Failed,
                "The VM is gone without a summary (a Spot reclaim, or deleted by hand).", hasCandidate: false)
            .Should().Be(("Failed · Spot reclaimed", "bad"));
        UniteRunStatus.ResolveBehaviour(false, false, BehaviourStatuses.InProgress, SessionStates.Failed, "OOM", hasCandidate: false)
            .Should().Be(("Failed", "bad"));
        UniteRunStatus.ResolveBehaviour(false, false, BehaviourStatuses.InProgress, SessionStates.Failed, "Spot reclaim", hasCandidate: true)
            .Should().Be(("In progress", "warn"), "a behaviour with an evaluated candidate keeps showing its progress");
        UniteRunStatus.ResolveBehaviour(false, true, BehaviourStatuses.InProgress, SessionStates.Failed, "Spot reclaim", hasCandidate: false)
            .Should().Be(("Training now", "info"));

        var failedBehaviour = new UniteInventoryItemDto
        {
            Category = UniteInventoryCategories.Behaviour,
            Id = "audience_worm3_crawl_patrol",
            BehaviourId = "audience_worm3_crawl_patrol",
            ModelId = "audience_worm3",
            Status = "Failed · Spot reclaimed",
        };
        UniteHomeTree.IsInProgressItem(failedBehaviour).Should().BeTrue("failed unevaluated behaviors stay visible under their model");
        UniteHomeTree.CanWatchIn3D(failedBehaviour).Should().BeFalse();

        // StatusBadgeText enriches "In progress" with completion percentage (corners passed, live progress, or 0%).
        var eightOfTen = new UniteInventoryItemDto
        {
            Category = UniteInventoryCategories.Behaviour,
            Status = "In progress",
            Corners = new Dictionary<string, bool>
            {
                ["nominal"] = true,
                ["friction_lo"] = true,
                ["friction_hi"] = true,
                ["payload_hi"] = true,
                ["motor_weak"] = true,
                ["latency_max"] = true,
                ["rough"] = true,
                ["sensor_noise"] = true,
                ["push"] = false,
                ["slope"] = false,
            },
        };
        UniteHomeTree.StatusBadgeText(eightOfTen).Should().Be("Stopped · 8/10");
        UniteHomeTree.StatusBadgeText(new UniteInventoryItemDto { Status = "In progress", ProgressPercent = 42.6 })
            .Should().Be("Stopped · 43%");
        UniteHomeTree.StatusBadgeText(new UniteInventoryItemDto { Status = "In progress" })
            .Should().Be("Stopped");
        UniteHomeTree.StatusBadgeText(new UniteInventoryItemDto { Status = "Training now" })
            .Should().Be("Training now");
        UniteHomeTree.StatusBadgeText(new UniteInventoryItemDto { Status = "Training now", ProgressPercent = 42.2 })
            .Should().Be("Training · 42%");
        var spiderLive = new UniteInventoryItemDto
        {
            Category = UniteInventoryCategories.Behaviour,
            BehaviourId = "audience_spider8_stand",
            ModelId = "audience_spider8",
            Skill = "stand",
            Status = "In progress",
            Corners = eightOfTen.Corners,
        };
        UniteHomeTree.StatusBadgeText(spiderLive, factory: new FactoryStatusDto
        {
            Training = [new FactoryTrainingDto { Behaviour = "audience_spider8_stand", Creature = "audience_spider8", Skill = "stand", Iter = 840, Iters = 2000 }],
        }).Should().Be("Training · 42%", "live training always shows % instead of the old 8/10 check score");
        UniteHomeTree.StatusBadgeText(new UniteInventoryItemDto { Status = "Complete" })
            .Should().Be("Complete");
        UniteHomeTree.StatusBadgeText(failedBehaviour).Should().Be("Failed · Spot reclaimed");

        // Training target labels resolve Laptop, Google Colab, and Google Cloud for the Status column (preserving casing).
        TrainingTargets.Describe(TrainingTargets.Laptop, "r1_stand_20261217").Should().Be("Laptop");
        TrainingTargets.Describe(TrainingTargets.Cloud, "factory_colab_audience_spider8_stand_20261217_150857").Should().Be("Google Colab");
        TrainingTargets.Describe(TrainingTargets.Cloud, "factory_grandma_stand_20261216_194402").Should().Be("Google Cloud");
        TrainingTargets.Describe(TrainingTargets.Cloud, "run1", "Finished on Google Colab GPU").Should().Be("Google Colab");
        TrainingTargets.DeviceLabel("colab_gpu").Should().Be("Google Colab");
        TrainingTargets.DeviceLabel("Google Colab").Should().Be("Google Colab");
        UniteHomeTree.StatusTargetText(new UniteInventoryItemDto { Where = "colab_gpu" }).Should().Be("Google Colab");
        UniteHomeTree.StatusTargetText(new UniteInventoryItemDto { Where = "Google Colab" }).Should().Be("Google Colab");
        UniteHomeTree.StatusTargetText(new UniteInventoryItemDto { TrainingTarget = TrainingTargets.Laptop }).Should().Be("Laptop");
        UniteHomeTree.StatusTargetText(new UniteInventoryItemDto()).Should().BeEmpty();
        UniteHomeTree.ItemLine(new UniteInventoryItemDto { Details = "stand · no version yet", Where = "Google Colab" }, isNestedRun: false, includeWhere: false)
            .Should().Be("stand · no version yet");

        // 100% ready behaviors show Ready · 100% (green) + Mark complete, never Stopped · 100% or Restart;
        // stopped/failed/untrained behaviors offer Start or Restart.
        var readyBehaviour = new UniteInventoryItemDto
        {
            Category = UniteInventoryCategories.Behaviour,
            Id = "unitree_r1_a5_walk_slow",
            BehaviourId = "unitree_r1_a5_walk_slow",
            Status = "In progress",
            Tone = "warn",
            PolicySha256 = "sha_walk_slow_100",
            Corners = new Dictionary<string, bool> { ["nominal"] = true, ["push"] = true },
        };
        UniteHomeTree.IsReadyToComplete(readyBehaviour).Should().BeTrue();
        UniteHomeTree.CanStartOrRestart(readyBehaviour).Should().BeFalse();
        UniteHomeTree.StatusBadgeText(readyBehaviour).Should().Be("Complete · 2/2");
        UniteHomeTree.StatusBadgeTone(readyBehaviour).Should().Be("good");

        eightOfTen.BehaviourId = "audience_spider8_stand";
        UniteHomeTree.IsReadyToComplete(eightOfTen).Should().BeFalse();
        UniteHomeTree.CanStartOrRestart(eightOfTen).Should().BeTrue();
        UniteHomeTree.StartButtonLabel(eightOfTen).Should().Be("Restart");
        UniteHomeTree.CanStartOrRestart(failedBehaviour).Should().BeTrue();
        UniteHomeTree.StartButtonLabel(failedBehaviour).Should().Be("Restart");
        var freshBehaviour = new UniteInventoryItemDto
        {
            Category = UniteInventoryCategories.Behaviour,
            Id = "armchair_walk",
            BehaviourId = "armchair_walk",
            Status = "Not trained",
        };
        UniteHomeTree.CanStartOrRestart(freshBehaviour).Should().BeTrue();
        UniteHomeTree.StartButtonLabel(freshBehaviour).Should().Be("Start");
        var runningBehaviour = new UniteInventoryItemDto
        {
            Category = UniteInventoryCategories.Behaviour,
            Id = "grandma_stand",
            BehaviourId = "grandma_stand",
            Status = "Training now",
        };
        UniteHomeTree.CanStartOrRestart(runningBehaviour).Should().BeFalse();
        UniteHomeTree.IsReadyToComplete(runningBehaviour).Should().BeFalse();

        // Queued behaviors show their Software Factory queue rank ("Queued #1 · 80%", blue) and hide Restart once already #1.
        var factoryStatus = new FactoryStatusDto
        {
            Queue =
            [
                new FactoryQueueDto { Id = "behaviour:audience_spider8_stand", Behaviour = "audience_spider8_stand", Status = "queued" },
                new FactoryQueueDto { Id = "behaviour:audience_worm3_crawl_patrol", Behaviour = "audience_worm3_crawl_patrol", Status = "queued" },
            ],
        };
        var spiderPos = UniteHomeTree.QueuePosition(eightOfTen, factoryStatus);
        spiderPos.Should().Be(1);
        UniteHomeTree.StatusBadgeText(eightOfTen, spiderPos).Should().Be("Queued #1 · 8/10");
        UniteHomeTree.StatusBadgeTone(eightOfTen, spiderPos).Should().Be("info");
        UniteHomeTree.CanStartOrRestart(eightOfTen, spiderPos).Should().BeFalse("already #1 in queue");
        UniteHomeTree.CanStartOrRestart(failedBehaviour, queuePosition: 2).Should().BeTrue("queued behind #1 can be bumped to #1");
        UniteHomeTree.QueuePosition(runningBehaviour, factoryStatus).Should().BeNull();

        // A gave_up item in factory.Queue must NOT show as Queued even if its ID still sits in priorities.json.
        var gaveUpFactory = new FactoryStatusDto
        {
            Queue = [new FactoryQueueDto { Id = "behaviour:audience_spider8_stand", Behaviour = "audience_spider8_stand", Status = "gave_up" }],
            Priorities = new FactoryPrioritiesDto { Order = ["behaviour:audience_spider8_stand"] },
        };
        UniteHomeTree.QueuePosition(eightOfTen, gaveUpFactory).Should().BeNull("gave_up rows are stopped, not queued");
        UniteHomeTree.CanStartOrRestart(eightOfTen, UniteHomeTree.QueuePosition(eightOfTen, gaveUpFactory)).Should().BeTrue("Restart must be available once gave_up");

        // Clicking a queued or training chip jumps straight to /global/factory highlighting that exact training row.
        eightOfTen.ModelId = "audience_spider8";
        eightOfTen.Skill = "stand";
        UniteHomeTree.FactoryLink(eightOfTen, spiderPos).Should().Be("/global/factory?behaviour=audience_spider8_stand&model=audience_spider8&skill=stand");
        UniteHomeTree.FactoryLink(eightOfTen, queuePosition: null).Should().BeNull("stopped items do not link to factory");
        UniteHomeTree.FactoryLink(runningBehaviour, queuePosition: null).Should().Be("/global/factory?behaviour=grandma_stand");

        var spiderRow = new FactoryQueueDto { Id = "audience:audience_spider8", Creature = "audience_spider8", Skill = "stand", Behaviour = "audience_spider8_stand" };
        var spiderWalkRow = new FactoryQueueDto { Id = "behaviour:audience_spider8_walk", Creature = "audience_spider8", Skill = "walk", Behaviour = "audience_spider8_walk" };
        TrainingQueueText.IsHighlighted(spiderRow, "audience_spider8_stand", "audience_spider8", "stand").Should().BeTrue();
        TrainingQueueText.IsHighlighted(spiderWalkRow, "audience_spider8_stand", "audience_spider8", "stand").Should().BeFalse("only the clicked training is highlighted");
        TrainingQueueText.IsHighlighted(spiderWalkRow, null, "audience_spider8", null).Should().BeTrue("model-only links still highlight all rows for that model");

        // GPU locomotion skills default to 1200 iterations; posture/stand stays 500; quick smoke stays 25.
        TrainingSchedule.PlannedIterations(gpu: true, quick: false, skill: "crawl_patrol").Should().Be(TrainingSchedule.GpuLocomotionIterations);
        TrainingSchedule.PlannedIterations(gpu: true, quick: false, skill: "stand").Should().Be(TrainingSchedule.GpuIterations);
        TrainingSchedule.PlannedIterations(gpu: true, quick: true, skill: "crawl_patrol").Should().Be(TrainingSchedule.GpuQuickIterations);
        TrainingSchedule.PlannedIterations(gpu: false, quick: false, skill: "walk").Should().Be(TrainingSchedule.Iterations);
    }
}
