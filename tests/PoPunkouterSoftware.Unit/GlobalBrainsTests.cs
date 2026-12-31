using PoPunkouterSoftware.Client;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Unit;

/// <summary>
/// /global/brains: the committed <c>brains.json</c> parses (snake_case keys with digits such as
/// <c>policy_sha256</c>), a half-written file degrades instead of throwing, and the page's filter,
/// tones and fetch command behave.
/// </summary>
public sealed class GlobalBrainsTests : IDisposable
{
    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var dir in _dirs.Where(Directory.Exists))
            Directory.Delete(dir, recursive: true);
    }

    private static string SnapshotDir() => RepoPaths.GlobalSnapshot;

    private GlobalDataStore StoreWith(string brainsJson, string? fleetJson = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "po-global-brains", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        File.WriteAllText(Path.Combine(dir, "brains.json"), brainsJson);
        if (fleetJson is not null)
            File.WriteAllText(Path.Combine(dir, "fleet.json"), fleetJson);

        return new GlobalDataStore(dir);
    }

    private static void CommittedSnapshot_ReadsTheStoreAndTheR1Backlog()
    {
        var brains = new GlobalDataStore(SnapshotDir()).LoadBrains();

        brains.Generated.Should().NotBeNull();
        // the committed store holds the published UNITE v3 brains, and every one parses
        brains.Brains.Should().NotBeEmpty().And.OnlyContain(b => b.PolicySha256.Length == 64, "policy_sha256 is a snake_case key ending in digits");
        brains.Skills.Select(s => s.Skill).Should().Contain(["stand", "walk", "arm_wave", "leg_swing", "supine_leg_cycle"]);
        brains.Skills.Should().OnlyContain(s => s.NextAction.Length > 0);
        brains.Skills.Should().OnlyContain(s => new[] { "none", "dev", "release", "portable", "robot-ready" }.Contains(s.Status));
        brains.TargetRepos.Should().Contain("PoBoxUnreal").And.OnlyContain(r => r.StartsWith("Po", StringComparison.Ordinal));
    }

    private void NullFields_AreFilledBackInAndNamelessRowsDropped()
    {
        var brains = StoreWith("""
            {
              "generated": null,
              "brains": [
                { "name": "a", "policy_sha256": "aaaa", "files": null, "failing_corners": null, "app": null, "status": null },
                null,
                { "name": "no sha" }
              ],
              "runs": [ { "path": null, "policy_sha256": "bbbb", "failing_corners": null, "tier": null }, { "path": "x" } ],
              "skills": [
                { "id": "r1_stand", "skill": "stand", "title": null, "status": null, "next_action": null,
                  "jobs": [ null, { "id": "" }, { "id": "job", "catalog": "local" } ], "best": { "name": "b", "failing_corners": null } },
                { "id": null },
                null
              ]
            }
            """).LoadBrains();

        var brain = brains.Brains.Should().ContainSingle().Subject;
        brain.Files.Should().BeEmpty();
        brain.FailingCorners.Should().BeEmpty();
        brain.App.Should().BeEmpty();
        brain.Status.Should().BeEmpty();
        brain.CornersPassed.Should().BeNull();

        var run = brains.Runs.Should().ContainSingle().Subject;
        run.Path.Should().BeEmpty();
        run.FailingCorners.Should().BeEmpty();

        var skill = brains.Skills.Should().ContainSingle().Subject;
        skill.Title.Should().Be("stand");
        skill.Status.Should().Be("none");
        skill.NextAction.Should().BeEmpty();
        skill.Jobs.Should().ContainSingle().Which.Id.Should().Be("job");
        skill.Best!.FailingCorners.Should().BeEmpty();
        brains.TargetRepos.Should().BeEmpty("no fleet crawl, no targets");
    }

    private void NullCollections_AndACorruptFile_DegradeToEmpty()
    {
        var empty = StoreWith("""{ "brains": null, "runs": null, "skills": null }""").LoadBrains();
        empty.Brains.Should().BeEmpty();
        empty.Runs.Should().BeEmpty();
        empty.Skills.Should().BeEmpty();

        StoreWith("{ not json").LoadBrains().Brains.Should().BeEmpty();
        new GlobalDataStore(Path.Combine(Path.GetTempPath(), "po-global-none", Guid.NewGuid().ToString("N"))).LoadBrains().Skills.Should().BeEmpty();
    }

    private void TargetRepos_AreThePoGitReposOfTheFleetCrawl()
    {
        var brains = StoreWith("""{ "brains": [] }""", """
            { "repos": {
                "PoZed": { "git": { "is_git": true } },
                "PoAlpha": { "git": { "is_git": true } },
                "PoNotGit": { "git": { "is_git": false } },
                "Other": { "git": { "is_git": true } },
                "PoNull": { "git": null }
            } }
            """).LoadBrains();

        brains.TargetRepos.Should().Equal("PoAlpha", "PoZed");
    }

    // The behaviour workshop (docs/architecture.md, R1 behaviour workshop): the seed from the committed R1 backlog, the status order, and the
    // table row round-trip. Nothing is ever seeded or read back as Complete: only the owner says that.
    private static void Behaviours_SeedFromTheR1Backlog_ProjectInStatusOrder_AndRoundTripTheRow()
    {
        var now = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var skills = new GlobalDataStore(SnapshotDir()).LoadBrains().Skills;
        var other = new GlobalUniteSkillDto { Id = "go2_walk", Creature = "go2", Skill = "walk", Title = "Go2 walk" };
        var badId = new GlobalUniteSkillDto { Id = "R1 Walk!", Creature = UniteBehaviourCatalog.R1, Skill = "walk" };

        var seed = UniteBehaviourCatalog.Seed([.. skills, other, badId], now);

        seed.Select(r => r.Skill).Should().Contain(["stand", "walk", "arm_wave", "leg_swing", "supine_leg_cycle"]);
        seed.Should().OnlyContain(r => r.Creature == UniteBehaviourCatalog.R1 && r.Status != BehaviourStatuses.Complete,
            "only the R1 is in the workshop, and only the owner marks Complete");
        seed.Should().NotContain(r => r.Id == "go2_walk" || r.Id == "R1 Walk!");
        foreach (var record in seed)
            record.Status.Should().Be(skills.Single(s => s.Id == record.Id).Best is null ? BehaviourStatuses.NotTrained : BehaviourStatuses.InProgress);

        var done = seed[^1] with { Status = BehaviourStatuses.Complete, LatestVersion = 2, Importance = 1 };
        var retired = seed[0] with { Id = "r1_old", Retired = true };
        var list = UniteBehaviourCatalog.Project([.. seed.SkipLast(1), done, retired], skills);

        list[0].Id.Should().Be(done.Id, "Complete comes first, whatever its importance");
        list.Select(b => BehaviourStatusesOrder(b.Status)).Should().BeInAscendingOrder();
        list.Should().NotContain(b => b.Id == "r1_old");
        list.Single(b => b.Id == "r1_stand").Tier.Should().Be(skills.Single(s => s.Id == "r1_stand").Status);

        // A skill the R1 backlog does not list: the crawl adds its creature + skill as backlog: false, the behaviour
        // finds it by model + skill whatever its id, and it is never seeded as a behaviour.
        var found = new GlobalUniteSkillDto { Id = "unitree_r1_a5_cheer", Creature = UniteBehaviourCatalog.R1, Skill = "cheer", Status = "portable", StoreBrains = 1, Backlog = false };
        var supine = new GlobalUniteSkillDto { Id = "unitree_r1_a5_supine_hold", Creature = UniteBehaviourCatalog.R1, Skill = "supine_hold", Backlog = false };
        UniteBehaviourCatalog.Seed([found, supine], now).Should().BeEmpty("only the backlog is seeded");
        var cheer = new UniteBehaviourRecord { Id = "r1_my_cheer", Title = "Cheer", Creature = UniteBehaviourCatalog.R1, Skill = "cheer", Status = BehaviourStatuses.Complete };
        var projected = UniteBehaviourCatalog.Project([cheer], [.. skills, found]).Single();
        projected.Tier.Should().Be("portable");
        projected.StoreBrains.Should().Be(1);

        var row = UniteBehaviourStore.ToEntity(done);
        row.PartitionKey.Should().Be(done.Id);
        row.RowKey.Should().Be(UniteBehaviourStore.MetaRow);
        UniteBehaviourStore.FromEntity(row).Should().Be(done);
        row.Remove("Queued");
        UniteBehaviourStore.FromEntity(row)!.Queued.Should().BeTrue("legacy rows without Queued stay queued");
        row["Queued"] = false;
        UniteBehaviourStore.FromEntity(row)!.Queued.Should().BeFalse();
        row["Status"] = "approved-by-magic";
        UniteBehaviourStore.FromEntity(row)!.Status.Should().Be(BehaviourStatuses.NotTrained, "an unknown status never reads as Complete");
        row.Remove("Title");
        UniteBehaviourStore.FromEntity(row).Should().BeNull();

        UniteBehaviourCatalog.IsValidId("r1_walk").Should().BeTrue();
        UniteBehaviourCatalog.IsValidId("r1/walk").Should().BeFalse();
        UniteBehaviourCatalog.IsValidId("").Should().BeFalse();
    }

    // Slice 2: the add / edit rules. The form and the endpoint share the validator; the catalog decides what an
    // edit may change once training has started or a version is Complete.
    private static void Behaviours_AddAndEdit_ValidateAndProtectTrainedAndCompleteFields()
    {
        var validator = new UniteBehaviourEditRequestValidator();
        UniteBehaviourEditRequest Valid() => new() { Id = "r1_wave", Skill = "wave", Title = "Wave", Importance = 4, Requirements = "Wave the right arm." };

        validator.Validate(Valid()).IsValid.Should().BeTrue();
        foreach (var okHours in new double?[] { null, 0.25, 2.5, 12.0 })
        {
            var r = Valid();
            r.MinTrainingHours = okHours;
            validator.Validate(r).IsValid.Should().BeTrue();
        }
        foreach (var badHours in new double[] { 0.1, 15.0 })
        {
            var r = Valid();
            r.MinTrainingHours = badHours;
            validator.Validate(r).IsValid.Should().BeFalse();
        }
        foreach (var (bad, field) in new (Action<UniteBehaviourEditRequest>, string)[]
                 {
                     (r => r.Id = "R1 Wave", nameof(UniteBehaviourEditRequest.Id)),
                     (r => r.Id = "r1/wave", nameof(UniteBehaviourEditRequest.Id)),
                     (r => r.Skill = "", nameof(UniteBehaviourEditRequest.Skill)),
                     (r => r.Title = "   ", nameof(UniteBehaviourEditRequest.Title)),
                     (r => r.Title = new string('x', UniteBehaviourEditRequestValidator.MaxTitle + 1), nameof(UniteBehaviourEditRequest.Title)),
                     (r => r.Importance = 0, nameof(UniteBehaviourEditRequest.Importance)),
                     (r => r.Importance = 11, nameof(UniteBehaviourEditRequest.Importance)),
                     (r => r.Requirements = "", nameof(UniteBehaviourEditRequest.Requirements)),
                     (r => r.Creature = "G1 robot", nameof(UniteBehaviourEditRequest.Creature)),
                 })
        {
            var request = Valid();
            bad(request);
            validator.Validate(request).Errors.Should().ContainSingle(e => e.PropertyName == field);
        }

        var now = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var padded = Valid();
        padded.Title = "  Wave  ";
        var created = UniteBehaviourCatalog.Create(padded, now);
        created.Status.Should().Be(BehaviourStatuses.NotTrained);
        created.Creature.Should().Be(UniteBehaviourCatalog.R1);
        created.Title.Should().Be("Wave", "input is trimmed");
        created.Queued.Should().BeFalse("manually added behaviours stay off the queue until Start is clicked");

        var queuedReq = Valid();
        queuedReq.Queued = true;
        var queuedCreated = UniteBehaviourCatalog.Create(queuedReq, now);
        queuedCreated.Queued.Should().BeTrue("factory and batch requests opt into the queue");

        // Every UNITE model can be trained: a new behaviour takes the request's model, and keeps it for good.
        var forG1 = Valid();
        forG1.Creature = "g1";
        UniteBehaviourCatalog.Create(forG1, now).Creature.Should().Be("g1");
        UniteBehaviourCatalog.Edit(created, forG1, now).Problem.Should().Contain("model cannot change");

        var renamed = Valid();
        renamed.Title = "Wave hello";
        renamed.Skill = "wave_hello";
        renamed.Queued = true;
        UniteBehaviourCatalog.Edit(created, renamed, now).Record!.Queued.Should().BeFalse("edit preserves queued state");
        renamed.Queued = false;
        UniteBehaviourCatalog.Edit(queuedCreated, renamed, now).Record!.Queued.Should().BeTrue("edit preserves queued state");
        UniteBehaviourCatalog.Edit(created, renamed, now).Record!.Skill.Should().Be("wave_hello", "nothing is trained yet");

        var training = created with { Status = BehaviourStatuses.InProgress };
        UniteBehaviourCatalog.Edit(training, renamed, now).Problem.Should().Contain("skill can change only before training");
        renamed.Skill = "wave";
        renamed.Requirements = "Wave both arms.";
        UniteBehaviourCatalog.Edit(training, renamed, now).Record!.Requirements.Should().Be("Wave both arms.");

        var complete = created with { Status = BehaviourStatuses.Complete, LatestVersion = 1 };
        UniteBehaviourCatalog.Edit(complete, renamed, now).Problem.Should().Contain("Use Improve").And.Contain("v1");
        var sameRequirements = Valid();
        sameRequirements.Importance = 9;
        UniteBehaviourCatalog.Edit(complete, sameRequirements, now).Record!.Importance.Should().Be(9, "importance can change any time");
        UniteBehaviourCatalog.Edit(complete with { Retired = true }, sameRequirements, now).Problem.Should().Contain("retired");

        // Delete (2026-12-08): any behaviour is deleted outright with its training; never while it is training.
        UniteBehaviourCatalog.DeleteProblem(created, training: false).Should().BeNull();
        UniteBehaviourCatalog.DeleteProblem(complete, training: false).Should().BeNull("a Complete behaviour is deleted too; its published brains stay");
        UniteBehaviourCatalog.DeleteProblem(training, training: true).Should().Contain("Stop it");

        // Delete ALL asks for the exact phrase, and the result reads as one sentence.
        new WipeAllRequestValidator().Validate(new WipeAllRequest { Confirm = WipeAllRequest.Phrase }).IsValid.Should().BeTrue();
        new WipeAllRequestValidator().Validate(new WipeAllRequest { Confirm = "delete all" }).IsValid.Should().BeFalse();
        PoPunkouterSoftware.Client.TrainingDeleteText.Describe(
                new TrainingDeleteResultDto { Behaviours = ["a", "b"], Runs = 3, Models = ["worm3"], Brains = ["worm3_v1"], Notes = ["Kept deployed model unitree_r1_a5."] },
                "Deleted everything")
            .Should().Be("Deleted everything: 2 behaviours, 3 training runs, 1 model (worm3), 1 brain. Left in place: Kept deployed model unitree_r1_a5.");

        // DeployedUniteAssets detects deployed models and brains from lock files, registries and sidecars (no I/O).
        var deployed = new DeployedUniteAssets();
        deployed.AddAppFiles("PoBoxUnreal",
            contractsLockJson: """{"creatures":[{"id":"unitree_r1_a5"},{"id":"worm3"}]}""",
            registryJson: """{"policies":[{"name":"worm3_crawl_v1","policy_sha256":"abc123","creature":"worm3"}]}""",
            brainPackages: [("worm3_crawl_v1", """{"policy_sha256":"abc123","creature":"worm3"}""")]);
        deployed.AddAppFiles("PoRobotTrain",
            contractsLockJson: """{"creature":"unitree_r1_a5"}""",
            registryJson: """{"policies":[{"name":"r1_stand_v1","sha256":"def456"}]}""");
        deployed.AppsScanned.Should().Be(2);
        deployed.AppsUsingModel("unitree_r1_a5").Should().Equal("PoBoxUnreal", "PoRobotTrain");
        deployed.AppsUsingModel("worm3").Should().Equal("PoBoxUnreal");
        deployed.IsModelDeployed("spider8").Should().BeFalse();
        deployed.AppsUsingBrain("ABC123", "other_name").Should().Equal("PoBoxUnreal");
        deployed.AppsUsingBrain("def456", null).Should().Equal("PoRobotTrain");
        deployed.IsBrainDeployed("999999", "unexported_brain").Should().BeFalse();

        // PoRobotTrain and PoBasketballUnreal only accept Unitree R1 (unitree_r1_a5) humanoid models and behaviors.
        var r1Target = BrainExportTargets.Find("PoRobotTrain")!;
        var bballTarget = BrainExportTargets.Find("PoBasketballUnreal")!;
        var raceTarget = BrainExportTargets.Find("PoRaceUnreal")!;
        BrainExportTargets.AllowsCreature(r1Target, UniteCreatures.R1).Should().BeTrue();
        BrainExportTargets.AllowsCreature(r1Target, "go2").Should().BeFalse();
        BrainExportTargets.CreatureNotAllowedReason(r1Target, "go2").Should().Contain("PoRobotTrain").And.Contain("unitree_r1_a5");
        BrainExportTargets.AllowsCreature(bballTarget, UniteCreatures.R1).Should().BeTrue();
        BrainExportTargets.AllowsCreature(bballTarget, "go2").Should().BeFalse();
        BrainExportTargets.AllowsCreature(raceTarget, "go2").Should().BeTrue();
    }

    // One record of training: a run started outside the site belongs to the behaviour with its creature and skill, read
    // from its sidecar (UNITE only), the pipeline's status, or the trainer command; catalog cloud jobs write one folder down.
    private static void RunAdoption_MatchesByCreatureAndSkill_AndReadsWhereTheRunIs()
    {
        var now = DateTimeOffset.UnixEpoch;
        UniteBehaviourRecord B(string id, string creature, string skill, string status = BehaviourStatuses.NotTrained, bool retired = false) =>
            new() { Id = id, Title = id, Creature = creature, Skill = skill, Status = status, Retired = retired, UpdatedAt = now };
        List<UniteBehaviourRecord> records =
        [
            B("r1_walk_old", "unitree_r1_a5", "walk", retired: true),
            B("r1_stand_v1", "unitree_r1_a5", "stand", BehaviourStatuses.Complete),
            B("r1_stand", "unitree_r1_a5", "stand"),
            B("r1_walk", "unitree_r1_a5", "walk"),
        ];
        BehaviourRunAdoption.Match(records, "unitree_r1_a5", "stand")!.Id.Should().Be("r1_stand", "one still training wins over a Complete one");
        BehaviourRunAdoption.Match(records, "unitree_r1_a5", "walk")!.Id.Should().Be("r1_walk", "a retired behaviour never gets runs");
        BehaviourRunAdoption.Match(records, "other_model", "stand").Should().BeNull();

        BehaviourRunAdoption.ReadSidecar("""{"creature":"unitree_r1_a5","skill":"walk","contract_version":4}""")
            .Should().Be(new BehaviourRunAdoption.RunIdentity("unitree_r1_a5", "walk", 4));
        BehaviourRunAdoption.ReadSidecar("""{"creature":"r1","skill":"walk"}""").Should().BeNull("a sidecar without a contract version is not UNITE");
        BehaviourRunAdoption.ReadSidecar("not json").Should().BeNull();

        var (identity, state, started) = BehaviourRunAdoption.ReadPipelineStatus(
            """{"creature":"unitree_r1_a5","skill":"stand","state":"training","started":"2026-12-03T17:42:51+00:00"}""");
        (identity, state, started).Should().Be((new BehaviourRunAdoption.RunIdentity("unitree_r1_a5", "stand"), "training",
            new DateTimeOffset(2026, 12, 3, 17, 42, 51, TimeSpan.Zero)));
        // the pipeline's chunk is the --iters Step 4 counts against (each chunk's log counts from 1)
        BehaviourRunAdoption.PipelineChunkIterations("""{"iter":500,"target":1000}""").Should().Be(500);
        BehaviourRunAdoption.PipelineChunkIterations("""{"iter":1000,"target":1000,"chunks":[{"iter":500},{"iter":800}]}""").Should().Be(300);
        BehaviourRunAdoption.PipelineChunkIterations("""{"iter":0}""").Should().BeNull();
        // a laptop run's real start: the pipeline's, else launch.txt's time, else the earliest file time or the log's clock
        var t = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        BehaviourRunAdoption.LaptopStart(t, t.AddHours(1), null, null, null, null).Should().Be(t);
        BehaviourRunAdoption.LaptopStart(null, t.AddHours(1), t, null, null, null).Should().Be(t.AddHours(1));
        BehaviourRunAdoption.LaptopStart(null, null, t.AddHours(3), t.AddHours(3), t.AddHours(4), "iter,env_steps,wall_s\n1,10,5\n102,1000,7200\n")
            .Should().Be(t.AddHours(2), "the log's last write minus its wall_s");
        BehaviourRunAdoption.LaptopStart(null, null, null, null, null, null).Should().BeNull();
        BehaviourRunAdoption.IsPipelineVerdict("plateau").Should().BeTrue();
        BehaviourRunAdoption.IsPipelineVerdict("training").Should().BeFalse();
        // "Train until it passes" (2026-12-05): the round, the best so far, and why it stopped, in plain words
        const string limits = "\"max_iters\":3000,\"first_iters\":500,\"chunk_iters\":500,\"patience\":3";
        BehaviourRunAdoption.PipelineProgress($$"""{"state":"training",{{limits}},"chunks":[]}""")
            .Should().Be("Train until it passes: round 1 of up to 6, training. It stops as soon as the brain passes, or after 3 rounds in a row without improvement.");
        const string twoRounds = """ "chunks":[{"iter":500,"score":[7,1.5],"failed":["a","b","c"]},{"iter":1000,"score":[6,2.0],"failed":["a","b","c","d"]}],"best":{"iter":500}""";
        BehaviourRunAdoption.PipelineProgress($$"""{"state":"training",{{limits}},{{twoRounds}}}""")
            .Should().Contain("round 3 of up to 6").And.Contain("Best so far: 7/10 test conditions (round 1)");
        BehaviourRunAdoption.PipelineProgress($$"""{"state":"plateau",{{limits}},{{twoRounds}}}""")
            .Should().Be("Stopped after 2 rounds: the last 3 brought no improvement. The best round is the result: 7/10 test conditions (round 1).");
        BehaviourRunAdoption.PipelineProgress("""{"state":"portable","chunks":[{"iter":500,"score":[10,0.0],"failed":[]}],"best":{"iter":500}}""")
            .Should().Be("Passed in round 1: 10/10 test conditions.");
        BehaviourRunAdoption.PipelineProgress("not json").Should().BeNull();
        BehaviourRunAdoption.PipelineProgress("""{"chunks":[]}""").Should().BeNull("no state: not a pipeline status");

        var env = BehaviourRunAdoption.ReadJobEnv("RUN_ID='r1_walk_backstep_cloud'\nCOMMAND='mkdir -p ../cloud_runs/r1_walk_backstep_cloud && " +
            ".venv/bin/python -u unite_train.py --creature unitree_r1_a5 --skill walk --cpu --out ../cloud_runs/r1_walk_backstep_cloud/walk > x.log'\n" +
            "Q='it'\\''s'\n");
        env["Q"].Should().Be("it's");
        var command = BehaviourRunAdoption.ParseTrainerCommand(env["COMMAND"])!.Value;
        command.Identity.Should().Be(new BehaviourRunAdoption.RunIdentity("unitree_r1_a5", "walk"));
        BehaviourRunAdoption.CloudSubfolder("r1_walk_backstep_cloud", command.Out).Should().Be("walk");
        BehaviourRunAdoption.CloudSubfolder("bhv_run", "../cloud_runs/bhv_run").Should().Be("");
        BehaviourRunAdoption.CloudSubfolder("bhv_run", "../elsewhere").Should().BeNull();
        BehaviourRunAdoption.ParseTrainerCommand("for s in 0 1; do python unite_train.py --creature a --skill b --out ../cloud_runs/x/seed$s; done")
            .Should().BeNull("four seeds are four brains, not one run");
        BehaviourRunAdoption.ParseTrainerCommand("python train.py --creature a --skill b").Should().BeNull();
        BehaviourRunAdoption.CloudCheckpoint("gs://b", "run1", "walk").Should().Be("gs://b/jobs/run1/unite/cloud_runs/run1/walk/checkpoint.pt");
        BehaviourRunAdoption.CloudCheckpoint("gs://b", "run1", "").Should().Be(BehaviourTrainingPlan.CloudCheckpoint("gs://b", "run1"));

        const string root = "jobs/run1/unite/cloud_runs/run1";
        BehaviourRunAdoption.RunDirFromListing(root, System.Text.Json.Nodes.JsonNode.Parse($$"""{"items":[{"name":"{{root}}/policy.json"}]}"""))
            .Should().Be(root, "the site's own jobs write into the run folder");
        BehaviourRunAdoption.RunDirFromListing(root, System.Text.Json.Nodes.JsonNode.Parse($$"""{"items":[{"name":"{{root}}/walk.log"}],"prefixes":["{{root}}/walk/"]}"""))
            .Should().Be(root + "/walk", "catalog jobs write one folder down");
        BehaviourRunAdoption.RunDirFromListing(root, System.Text.Json.Nodes.JsonNode.Parse("{}")).Should().BeNull();

        BehaviourRunAdoption.IsRunId("r1_stand_v5").Should().BeTrue();
        BehaviourRunAdoption.IsRunId("../secrets").Should().BeFalse();
        BehaviourRunAdoption.IsRunId("Run").Should().BeFalse();
    }

    private static int BehaviourStatusesOrder(string status) => BehaviourStatuses.All.ToList().IndexOf(status);

    [Fact]
    public void GlobalBrainsTests_Group01()
    {
        Step.Run("CommittedSnapshot_ReadsTheStoreAndTheR1Backlog", () => CommittedSnapshot_ReadsTheStoreAndTheR1Backlog());
        Step.Run("Behaviours_SeedFromTheR1Backlog_ProjectInStatusOrder_AndRoundTripTheRow", () => Behaviours_SeedFromTheR1Backlog_ProjectInStatusOrder_AndRoundTripTheRow());
        Step.Run("Behaviours_AddAndEdit_ValidateAndProtectTrainedAndCompleteFields", () => Behaviours_AddAndEdit_ValidateAndProtectTrainedAndCompleteFields());
        Step.Run("NullFields_AreFilledBackInAndNamelessRowsDropped", () => NullFields_AreFilledBackInAndNamelessRowsDropped());
        Step.Run("NullCollections_AndACorruptFile_DegradeToEmpty", () => NullCollections_AndACorruptFile_DegradeToEmpty());
        Step.Run("RunAdoption_MatchesByCreatureAndSkill_AndReadsWhereTheRunIs", () => RunAdoption_MatchesByCreatureAndSkill_AndReadsWhereTheRunIs());
    }

    [Fact]
    public void GlobalBrainsTests_Group02()
    {
        Step.Run("TargetRepos_AreThePoGitReposOfTheFleetCrawl", () => TargetRepos_AreThePoGitReposOfTheFleetCrawl());
        Step.Run("GlobalBrainStore_LabelsAndUrls", () =>
        {
            GlobalBrainStore.CornerLabel("friction_lo").Should().Be("Slippery");
            GlobalBrainStore.CornerLabel("slope", GlobalBrainStore.DefaultCreature).Should().Be("8° slope");
            GlobalBrainStore.CornerLabel("slope", "go2").Should().Be("5° slope");
            GlobalBrainStore.GalleryUrl("go2.webp").Should().Be("/api/global/unite/gallery/go2.webp");
        });
        Step.Run("DeployedUniteAssets_MergesExportsAndRemoteMetadata", () =>
        {
            var assets = new DeployedUniteAssets();
            assets.AddExportEvents(
            [
                new UniteHistoryEntryDto
                {
                    Key = "export:pack:PoRaceUnreal:go2:123",
                    Kind = HistoryKinds.Export,
                    Outcome = HistoryOutcomes.Ok,
                    Action = "Pushed go2 pack (2 brain(s)) to GitHub (PoRaceUnreal)",
                    Creature = "go2",
                    Details = ["Model: go2", "Repo: PoRaceUnreal", "Brains: go2_walk_v1, go2_run_v1", "SHA-256: aaa111, bbb222"],
                },
                new UniteHistoryEntryDto
                {
                    Key = "export:repo:PoBoxUnreal:r1_stand_v5:124",
                    Kind = HistoryKinds.Export,
                    Outcome = HistoryOutcomes.Ok,
                    Action = "Copied r1_stand_v5 to PoBoxUnreal",
                    Creature = "unitree_r1_a5",
                    Details = ["Brain: r1_stand_v5 (release)", "Repo: PoBoxUnreal", "SHA-256: ccc333"],
                },
                new UniteHistoryEntryDto
                {
                    Key = "export:pack:PoBoxUnreal:audience_worm3:125",
                    Kind = HistoryKinds.Export,
                    Outcome = HistoryOutcomes.Ok,
                    Action = "Dry-run verified audience_worm3 pack (1 brain(s)) for PoBoxUnreal",
                    Creature = "audience_worm3",
                    Details = ["Model: audience_worm3", "Repo: PoBoxUnreal", "Brains: audience_worm3_crawl_patrol_v1", "Mode: dry-run (no commit/push)"],
                },
                new UniteHistoryEntryDto
                {
                    Key = "export:pack:PoHillKingUnreal:go2:126",
                    Kind = HistoryKinds.Export,
                    Outcome = HistoryOutcomes.Failed,
                    Action = "Pushed go2 pack to GitHub (PoHillKingUnreal)",
                    Creature = "go2",
                    Details = ["Model: go2", "Repo: PoHillKingUnreal", "Brains: go2_walk_v1"],
                },
                new UniteHistoryEntryDto
                {
                    Key = "delete:go2:127",
                    Kind = HistoryKinds.Delete,
                    Outcome = HistoryOutcomes.Ok,
                    Action = "Deleted go2",
                    Creature = "go2",
                    Details = ["Repo: PoHillKingUnreal"],
                },
            ]);

            assets.AppsScanned.Should().Be(0, "export events and remote files must not bump the local sibling count");
            assets.AppsUsingModel("go2").Should().Equal("PoRaceUnreal");
            assets.AppsUsingBrain("aaa111", "go2_walk_v1").Should().Equal("PoRaceUnreal");
            assets.AppsUsingBrain("bbb222", "go2_run_v1").Should().Equal("PoRaceUnreal");
            assets.AppsUsingModel("unitree_r1_a5").Should().Equal("PoBoxUnreal");
            assets.AppsUsingBrain("ccc333", "r1_stand_v5").Should().Equal("PoBoxUnreal");
            assets.AppsUsingBrain("", "audience_worm3_crawl_patrol_v1").Should().BeEmpty("dry-run exports must be ignored");
            assets.DeployedBrainShas("aaa111", "go2_walk_v1").Should().ContainKey("PoRaceUnreal").WhoseValue.Should().Be("aaa111");

            var parsedDeployed = DeployedUniteAssets.ParseDeployedJson("""
                {"models":{"go2":{"brains":["go2_walk_v1"]},"audience_worm3":{"brains":["audience_worm3_crawl_patrol_v1"]}}}
                """);
            parsedDeployed.Select(p => p.ModelId).Should().Equal("go2", "audience_worm3");

            assets.MergeRemoteAppFiles("PoBasketballUnreal",
                contractsLockJson: """{"creatures":[{"id":"go2"}]}""",
                registryJson: """{"policies":[{"name":"go2_walk_v1","policy_sha256":"zzz999","creature":"go2"}]}""",
                deployedJson: """{"models":{"go2":{"brains":["go2_walk_v1"]}}}""");
            assets.AppsScanned.Should().Be(0);
            assets.AppsUsingBrain("aaa111", "go2_walk_v1").Should().Equal("PoBasketballUnreal", "PoRaceUnreal");
            assets.DeployedBrainShas("aaa111", "go2_walk_v1")["PoBasketballUnreal"].Should().Be("zzz999", "mismatch surfaces Update available");
        });
        Step.Run("UniteEventLog_ListByKindAsync_FiltersNewestFirst", () =>
        {
            var cfg = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
            using var log = UniteEventLog.CreateInMemoryForTests(Microsoft.Extensions.Logging.Abstractions.NullLogger<UniteEventLog>.Instance, cfg);
            var t0 = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
            log.RecordManyAsync(
            [
                new UniteHistoryEntryDto { Key = "k1", At = t0, Kind = HistoryKinds.Export, Action = "first export" },
                new UniteHistoryEntryDto { Key = "k2", At = t0.AddMinutes(1), Kind = HistoryKinds.Delete, Action = "a delete" },
                new UniteHistoryEntryDto { Key = "k3", At = t0.AddMinutes(2), Kind = HistoryKinds.Export, Action = "second export" },
            ]).GetAwaiter().GetResult();

            var exports = log.ListByKindAsync(HistoryKinds.Export).GetAwaiter().GetResult();
            exports.Should().NotBeNull();
            exports!.Select(e => e.Key).Should().Equal("k3", "k1");
        });
    }

}
