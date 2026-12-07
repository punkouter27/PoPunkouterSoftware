using System.Globalization;
using FluentAssertions;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;
using Xunit;

namespace PoPunkouterSoftware.Unit;

/// <summary>
/// Step 4 · Results: which repos Export to repo may write to (and where), which brains it may export, and how the
/// Results rows and their training curve are built.
/// </summary>
public sealed class BrainExportTests
{
    private static readonly string Workspace = Path.Combine(Path.GetTempPath(), "po-workspace");

    private static void Targets_AreOnlyTheUniteConsumerRepos_MatchedExactly()
    {
        BrainExportTargets.All.Select(t => t.Repo).Should().Equal(
            "PoBoxUnreal", "PoHillKingUnreal", "PoBasketballUnreal", "PoOlympicUnreal", "PoRaceUnreal", "PoSlapUnreal", "PoRobotTrain");
        BrainExportTargets.All.Should().OnlyContain(t => t.Folder == "unite/brains");

        foreach (var bad in new[] { null, "", "poboxunreal", "PoBox", "PoPunkouterSoftware", "../PoBoxUnreal", "PoBoxUnreal/data", @"C:\PoBoxUnreal" })
            BrainExportTargets.Find(bad).Should().BeNull($"'{bad}' is not a target name");
    }

    private static void Targets_ResolveInsideTheirRepo_AndNothingElseResolves()
    {
        BrainExportTargets.ResolveFolder(Workspace, "PoBoxUnreal")
            .Should().Be(Path.GetFullPath(Path.Combine(Workspace, "PoBoxUnreal", "unite", "brains")));
        BrainExportTargets.ResolveFolder(Workspace, "PoRobotTrain")
            .Should().Be(Path.GetFullPath(Path.Combine(Workspace, "PoRobotTrain", "unite", "brains")));

        BrainExportTargets.ResolveFolder(Workspace, "../Windows").Should().BeNull();
        BrainExportTargets.ResolveFolder(Workspace, "PoHillKing").Should().BeNull("only UNITE consumer repos are targets");
        BrainExportTargets.ResolveFolder("", "PoBoxUnreal").Should().BeNull("off the PC there is no workspace");
    }

    private static void StoreIndex_ParsesEntries_AndOnlyAStoredNonLegacyBrainExports()
    {
        const string json = """
            {"version": 1, "brains": [
              {"name": "r1_walk_v1", "status": "release", "policy_sha256": "ab12"},
              {"name": "ppo-r1-edu-stand", "status": "legacy", "policy_sha256": "cd34"},
              {"status": "dev"}
            ]}
            """;

        var index = BrainStoreIndex.Parse(json);

        index.Select(e => e.Name).Should().Equal("r1_walk_v1", "ppo-r1-edu-stand");
        BrainStoreIndex.ExportProblem(index, "r1_walk_v1").Should().BeNull();
        BrainStoreIndex.ExportProblem(index, "r1_walk_v2").Should().Contain("Mark Complete first");
        BrainStoreIndex.ExportProblem(index, "R1_WALK_V1").Should().Contain("Mark Complete first", "names match exactly");
        BrainStoreIndex.ExportProblem(index, "ppo-r1-edu-stand").Should().Contain("legacy");
        BrainStoreIndex.Parse("""{"brains": {}}""").Should().BeEmpty();
        BrainStoreIndex.Parse("[]").Should().BeEmpty();
    }

    private static void Results_ListVersionsAndUnversionedCandidates_AndAddTheTraining()
    {
        var walk = new UniteBehaviourRecord
        {
            Id = "r1_walk",
            Title = "Walk",
            Creature = "unitree_r1_a5",
            Skill = "walk",
            Status = BehaviourStatuses.InProgress,
            Requirements = "Walk 1 m/s.",
            LatestVersion = 1,
        };
        var t0 = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var approved = new BehaviourCandidateDto { PolicySha256 = new string('a', 64), RunId = "run_a", MeetsContract = true, ProducedAt = t0 };
        var better = new BehaviourCandidateDto { PolicySha256 = new string('b', 64), RunId = "run_b", MeetsContract = true, ProducedAt = t0.AddDays(1) };
        var weak = new BehaviourCandidateDto { PolicySha256 = new string('c', 64), RunId = "run_c", MeetsContract = false, ProducedAt = t0.AddDays(2) };
        var v1 = new BehaviourVersionDto { Version = 1, BrainName = "r1_walk_v1", PolicySha256 = approved.PolicySha256, RunId = "run_a", Requirements = "Stand.", Result = approved };
        var session = new UniteBehaviourSession
        {
            BehaviourId = "r1_walk",
            RunId = "run_b",
            Target = TrainingTargets.Cloud,
            Checkpoint = "gs://x",
            State = SessionStates.Finished,
            StartedAt = t0,
            EndedAt = t0.AddMinutes(150),
        };

        var rows = BehaviourResults.Rows(walk, [session], [weak, better, approved], [v1], ["r1_walk_v1"]);

        rows.Select(r => r.Row.Result.RunId).Should().Equal("run_a", "run_c", "run_b");
        var (version, _) = rows[0];
        version.Version.Should().Be(1);
        version.InStore.Should().BeTrue();
        version.Requirements.Should().Be("Stand.", "a version keeps the requirements it was approved against");
        version.CanMarkComplete.Should().BeFalse();
        rows.Single(r => r.Row.Result.RunId == "run_c").Row.CanMarkComplete.Should().BeFalse("it does not meet the contract");
        var (candidate, candidateSession) = rows.Single(r => r.Row.Result.RunId == "run_b");
        candidate.CanMarkComplete.Should().BeTrue();
        candidate.BrainName.Should().BeNull();
        candidateSession.Should().Be(session);

        BehaviourResults.Rows(walk, [], [], [v1], []).Single().Row.InStore.Should().BeFalse("not in the brain store index");
        BehaviourResults.Rows(walk with { Status = BehaviourStatuses.Complete }, [], [better], [], []).Single().Row.CanMarkComplete.Should().BeFalse();

        const string log = "iter,env_steps,wall_s,mean_return,mean_ep_len_s,fall_rate\n" +
                           "1,2560,1.0,10.0,2.0,30.0\n" +
                           "2,5120,2.0,20.0,4.0,20.0\n" +
                           "3,7680,3.0,35.5,9.5,4.25\n";
        BehaviourResults.AddTraining(candidate, session, log);
        candidate.DurationMinutes.Should().Be(150);
        candidate.FinalReturn.Should().Be(35.5);
        candidate.FallsPerMinute.Should().Be(4.25);
        candidate.EpisodeSeconds.Should().Be(9.5);
        candidate.Curve.Should().Equal(10.0, 20.0, 35.5);

        var unknown = new BehaviourResultDto();
        BehaviourResults.AddTraining(unknown, null, null);
        unknown.DurationMinutes.Should().BeNull();
        unknown.FinalReturn.Should().BeNull();
        unknown.Curve.Should().BeEmpty();
    }

    // Export to repo lists the brain in the target's own index (PoBoxUnreal's agents/registry.json): added once, keyed by hash,
    // written as the repo's own tool writes it (json.dumps indent=2, no ASCII escaping, final newline), hand-written keys kept.
    private static void Registry_AddsOnce_UpdatesInPlace_AndKeepsTheFileFormat()
    {
        BrainExportTargets.Find("PoBoxUnreal")!.Index.Should().Be("agents/registry.json");
        BrainExportTargets.All.Where(t => t.Index is null).Should().OnlyContain(t => t.NoIndex != null, "a copy-only target says why");
        BrainExportTargets.ResolveIndex(Workspace, "PoBoxUnreal")
            .Should().Be(Path.GetFullPath(Path.Combine(Workspace, "PoBoxUnreal", "agents", "registry.json")));
        BrainExportTargets.ResolveIndex(Workspace, "PoRaceUnreal").Should().BeNull();

        var registry = string.Join('\n',
            "{",
            "  \"_comment\": \"Every .onnx in this repo (R22). Unitree's R1.\",",
            "  \"app\": \"PoBoxUnreal\",",
            "  \"policies\": [",
            "    {",
            "      \"name\": \"old\",",
            "      \"policy_sha256\": \"aa\",",
            "      \"tags\": []",
            "    }",
            "  ]",
            "}",
            "");
        var sidecar = System.Text.Json.Nodes.JsonNode.Parse("""
            {"creature": "unitree_r1_a5", "skill": "stand", "tier": "release", "n_obs": 131, "n_action": 28, "portable": true,
             "interface_sha256": "94377ebae772ff6ce29d", "morphology_sha256": "b49bb36630232e25eebf"}
            """)!.AsObject();
        var brain = new BrainRegistry.Brain("r1_stand_v1", "UNITE", "release", "bb", "unite/brains/r1_stand_v1/r1_stand_v1.onnx", sidecar);

        var added = BrainRegistry.Upsert(registry, brain);
        added.Outcome.Should().Be(BrainRegistry.Added);
        added.Json.Should().StartWith(registry[..^7], "the existing lines are written back unchanged").And.EndWith("}\n");
        added.Json.Should().Contain("Unitree's").And.Contain("\"app\": \"UNITE\"", "a store brain stays foreign to the app (R41)")
            .And.Contain("\"interface_sha256_16\": \"94377ebae772ff6c\"").And.Contain("\"portable\": true");
        BrainRegistry.Upsert(added.Json!, brain).Should().Be(new BrainRegistry.Result(null, BrainRegistry.Unchanged), "a second export changes nothing");

        var withNote = added.Json!.Replace("\"name\": \"r1_stand_v1\",", "\"name\": \"r1_stand_v1\",\n      \"training_note\": \"kept\",", StringComparison.Ordinal);
        var updated = BrainRegistry.Upsert(withNote, brain with { Status = "robot" });
        updated.Outcome.Should().Be(BrainRegistry.Updated);
        updated.Json.Should().Contain("\"training_note\": \"kept\"").And.Contain("\"status\": \"robot\"");
        System.Text.RegularExpressions.Regex.Matches(updated.Json!, "\"policy_sha256\": \"bb\"").Should().HaveCount(1);
        var crlf = BrainRegistry.Upsert(registry.Replace("\n", "\r\n", StringComparison.Ordinal), brain).Json!;
        crlf.Replace("\r\n", "", StringComparison.Ordinal).Should().NotContain("\n", "a CRLF file stays CRLF");
        crlf.Should().EndWith("}\r\n");
        BrainRegistry.Upsert("""{"agents": []}""", brain).Problem.Should().Contain("policies");
        BrainRegistry.Upsert("not json", brain).Json.Should().BeNull();
    }

    // An older trainer logged the rollout's own length (1.28 s) when no episode ended in an iteration; Step 4 must
    // show the last real episode (15 s), not the filler the log happens to end on.
    private static void Log_SkipsFillerRowsWhereNoEpisodeEnded()
    {
        const string header = "iter,env_steps,wall_s,mean_return,mean_ep_len_s,fall_rate\n";
        var old = header + "1,100,1,366,1.28,0\n2,200,2,4276,15.0,0\n3,300,3,367,1.28,0\n4,400,4,368,1.28,0\n";

        var row = BehaviourProgress.LastEpisodeRow(old)!;
        row["mean_ep_len_s"].Should().Be(15.0);
        row["mean_return"].Should().Be(4276);
        BehaviourProgress.Curve(old).Should().Equal([366, 4276, 4276, 4276], "a filler row repeats the last real return");

        var falling = header + "1,100,1,50,1.0,30\n2,200,2,55,1.1,28\n3,300,3,60,1.2,25\n";
        BehaviourProgress.LastEpisodeRow(falling)!["mean_ep_len_s"].Should().Be(1.2, "a log with no repeated filler is read as it is");
        var steady = header + "1,100,1,50,9.0,0\n2,200,2,4000,15.0,0\n3,300,3,4000,15.0,0\n4,400,4,4100,15.0,0\n";
        BehaviourProgress.LastEpisodeRow(steady)!["mean_return"].Should().Be(4100, "a repeated full-length episode is not a filler");
        BehaviourProgress.LastEpisodeRow(null).Should().BeNull();

        var result = new BehaviourResultDto();
        BehaviourResults.AddTraining(result, null, old);
        result.EpisodeSeconds.Should().Be(15.0);
        result.FinalReturn.Should().Be(4276);
    }

    private static void Accuracy_IsTheWorstEnvironment()
    {
        var posture = new BehaviourResultDto();
        BehaviourResults.AddAccuracy(posture, """{"nominal":{"track_rms_rad":0.0876,"lin_vel_err_mps":0.0,"pass":true},"motor_weak":{"track_rms_rad":0.05,"pass":true}}""");
        posture.TrackErrorDegrees.Should().Be(5.0);
        posture.SpeedErrorMps.Should().BeNull("a posture skill is judged on tracking");

        var walk = new BehaviourResultDto();
        BehaviourResults.AddAccuracy(walk, """{"corners":{"nominal":{"lin_vel_err_mps":0.188,"pass":true},"push":{"lin_vel_err_mps":0.213,"pass":false}}}""");
        walk.SpeedErrorMps.Should().Be(0.21);
        walk.TrackErrorDegrees.Should().BeNull();

        var none = new BehaviourResultDto();
        BehaviourResults.AddAccuracy(none, "not json");
        BehaviourResults.AddAccuracy(none, null);
        none.TrackErrorDegrees.Should().BeNull();
        none.SpeedErrorMps.Should().BeNull();
    }

    private static void Curve_KeepsAtMostThePointsAsked_FirstAndLastIncluded()
    {
        var rows = string.Join('\n', Enumerable.Range(0, 1000).Select(i => string.Create(CultureInfo.InvariantCulture, $"{i},{i * 2560},{i},{i * 0.5},1,1")));
        var log = "iter,env_steps,wall_s,mean_return,mean_ep_len_s,fall_rate\n" + rows;

        var curve = BehaviourProgress.Curve(log, 48);

        curve.Should().HaveCount(48);
        curve[0].Should().Be(0);
        curve[^1].Should().Be(499.5);
        curve.Should().BeInAscendingOrder();
        BehaviourProgress.Curve("iter,env_steps\n1,2\n").Should().BeEmpty("no mean_return column");
        BehaviourProgress.Curve(null).Should().BeEmpty();
    }

    private static void ManifestDiscovery_And_CrossCreatureSeeding_And_GpuPlugins_Work()
    {
        // Manifest discovery adds custom UNITE consumer repos via unite.app.json without editing C#
        var tmp = Path.Combine(Path.GetTempPath(), "po-manifest-test-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var appDir = Directory.CreateDirectory(Path.Combine(tmp, "PoCustomSimUnreal")).FullName;
            File.WriteAllText(Path.Combine(appDir, "PoCustomSimUnreal.uproject"), "{}");
            File.WriteAllText(Path.Combine(appDir, BrainExportTargets.ManifestFile),
                """{"repo":"PoCustomSimUnreal","brains_dir":"unite/brains","runtime_lang":"cpp","out_dir":"Source/Unite","accept_script":"Scripts/accept_brain.ps1"}""");
            // R52: only Unreal apps (with a .uproject) and PoRobotTrain receive brains, and only into unite/brains
            const string Manifest = """{"brains_dir":"unite/brains"}""";
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(tmp, "PoSoccer")).FullName, BrainExportTargets.ManifestFile), Manifest);
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(tmp, "PoNoProjectUnreal")).FullName, BrainExportTargets.ManifestFile), Manifest);
            var wrongDir = Directory.CreateDirectory(Path.Combine(tmp, "PoWrongDirUnreal")).FullName;
            File.WriteAllText(Path.Combine(wrongDir, "PoWrongDirUnreal.uproject"), "{}");
            File.WriteAllText(Path.Combine(wrongDir, BrainExportTargets.ManifestFile), """{"brains_dir":"data/models"}""");
            var discovered = BrainExportTargets.Discover(tmp);
            discovered.Select(t => t.Repo).Should().NotContain(["PoSoccer", "PoNoProjectUnreal", "PoWrongDirUnreal"]);
            discovered.Should().OnlyContain(t => t.Folder == BrainExportTargets.UniteBrains && BrainExportTargets.IsUniteApp(t.Repo, null));
            var custom = BrainExportTargets.Find("PoCustomSimUnreal", discovered);
            custom.Should().NotBeNull();
            custom!.Folder.Should().Be("unite/brains");
            custom.AcceptScript.Should().Be("Scripts/accept_brain.ps1");
            BrainExportTargets.ResolveAcceptScript(tmp, "PoCustomSimUnreal", discovered)
                .Should().Be(Path.GetFullPath(Path.Combine(tmp, "PoCustomSimUnreal", "Scripts", "accept_brain.ps1")));
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }

        // Cross-creature warm-start: a newly imported humanoid FBX seeds from an R1 humanoid brain
        var r1Walk = new UniteBehaviourRecord { Id = "r1_walk", Title = "Walk", Creature = "unitree_r1_a5", Skill = "walk" };
        var kimWalk = new UniteBehaviourRecord { Id = "kim_walk", Title = "Kim Walk", Creature = "kim", Skill = "walk" };
        var cand = new BehaviourCandidateDto
        {
            RunId = "r1_walk_v3",
            Target = TrainingTargets.Laptop,
            PolicySha256 = new string('a', 64),
            ContractMajor = 3,
            CurrentContractMajor = 3,
            MeetsContract = true,
            Corners = new Dictionary<string, bool> { ["nominal"] = true, ["push"] = true },
        };
        var seed = BehaviourTrainingPlan.Seed(kimWalk, TrainingTargets.Laptop, null,
            [new BehaviourTrainingPlan.SeedBrain(r1Walk, cand, null, "humanoid")], "gs://b", _ => true, bodyType: "humanoid");
        seed.Should().NotBeNull();
        seed!.Kind.Should().Be("archetype");
        seed.Creature.Should().Be("unitree_r1_a5");
        seed.Checkpoint.Should().Be("../behaviour_runs/r1_walk_v3/latest.pt");

        // A stored result is rewritten only when the run folder now says otherwise (a brain evaluated again, 2026-12-05).
        var again = new BehaviourCandidateDto { MeetsContract = true, Corners = new Dictionary<string, bool> { ["push"] = true, ["nominal"] = true } };
        CandidateEvaluator.SameVerdict(cand, again).Should().BeTrue("same tier, flags and environments, in any order");
        again.Corners["push"] = false;
        CandidateEvaluator.SameVerdict(cand, again).Should().BeFalse("an environment it no longer holds");
        again.Corners["push"] = true;
        again.Portable = true;
        CandidateEvaluator.SameVerdict(cand, again).Should().BeFalse();

        // Dynamic laptop pipeline command works for any custom creature/skill
        var pipeCmd = BehaviourTrainingPlan.LaptopPipelineCommand(kimWalk, "kim_walk_run1", seed.Checkpoint, gpu: true);
        pipeCmd.Should().Contain("scripts/global/unite_pipeline.py run --creature kim --skill walk")
            .And.Contain("--device gpu").And.Contain("--resume-from 'docs/unite/behaviour_runs/r1_walk_v3/latest.pt'");

        // GPU support for reward plugins declaring reward_torch(state)
        const string gpuCode = "import torch\ndef reward(env):\n    return {'x': 0.0}\ndef reward_torch(state):\n    return {'x': state['qpos'][:, 2] * 0.0}\n";
        SkillPluginValidator.ValidateCode(gpuCode).Should().BeNull();
        SkillPluginValidator.SupportsGpu(gpuCode).Should().BeTrue();
        var gpuSkill = new UniteSkillDto { Id = "high_kick", Generated = true, SupportsGpu = true };
        TrainingSchedule.GpuSupports("high_kick", [gpuSkill]).Should().BeTrue();
        var cpuSkill = new UniteSkillDto { Id = "cpu_only", Generated = true, SupportsGpu = false };
        TrainingSchedule.GpuSupports("cpu_only", [cpuSkill]).Should().BeFalse();

        // UE5 preset bundling flag and Step 5 VLM rollout critique fields round-trip cleanly via source-generated JSON
        var exportReq = new BrainExportRequest { Repo = "PoBasketballUnreal" };
        exportReq.IncludeUe5Presets.Should().BeTrue();
        var exportRoundTrip = System.Text.Json.JsonSerializer.Deserialize(
            System.Text.Json.JsonSerializer.Serialize(exportReq, GlobalJsonContext.Default.BrainExportRequest),
            GlobalJsonContext.Default.BrainExportRequest);
        exportRoundTrip!.IncludeUe5Presets.Should().BeTrue();

        var skillReq = new GenerateSkillRequest
        {
            Feedback = "Reduce knee locking",
            TelemetrySummary = "PeakTorque=0.92, FailedCorners=[rough]",
            KeyframeDataUrl = "data:image/jpeg;base64,AAAA",
        };
        var skillRoundTrip = System.Text.Json.JsonSerializer.Deserialize(
            System.Text.Json.JsonSerializer.Serialize(skillReq, GlobalJsonContext.Default.GenerateSkillRequest),
            GlobalJsonContext.Default.GenerateSkillRequest);
        skillRoundTrip!.TelemetrySummary.Should().Contain("PeakTorque=0.92");
        skillRoundTrip.KeyframeDataUrl.Should().StartWith("data:image/jpeg");
    }

    private static void Acceptance_RunsForEveryApp_TheInGameTestOnlyForItsCreatures()
    {
        // PoBoxUnreal's in-game self-test plays two R1s: a worm brain gets only accept_app.py (owner, 2026-12-05)
        var box = BrainExportTargets.Find("PoBoxUnreal")!;
        BrainExportTargets.EngineTestCovers(box, "unitree_r1_a5").Should().BeTrue();
        BrainExportTargets.EngineTestCovers(box, "worm3").Should().BeFalse();
        BrainExportTargets.EngineTestCovers(box, "").Should().BeTrue("a brain naming no creature is an R1 one");
        BrainExportTargets.EngineTestCovers(BrainExportTargets.Find("PoRaceUnreal")!, "unitree_r1_a5").Should().BeFalse("no in-game test");
        BrainExportTargets.EngineTestCovers(box with { AcceptCreatures = null }, "worm3").Should().BeTrue("a manifest naming none plays any");
        new BrainExportRequest().RunAccept.Should().BeTrue("proving it works is the default");

        const string verdict = """
            {"app":"PoBoxUnreal","mode":"runtime","brain":"worm3_crawl_v1","accepted":true,"refused":null,
             "checks":[{"name":"lock","ok":true,"detail":"lists worm3"},{"name":"does its skill","ok":true,"detail":"69%"}],
             "skill":"crawl","seconds":8.0,"moved_m":0.638,"progress_frac":0.694,"progress_frac_min":0.5,"clip":"clip.gif"}
            """;
        var at = new DateTimeOffset(2026, 12, 5, 18, 0, 0, TimeSpan.Zero);
        var a = BrainAcceptance.Parse(verdict, "PoBoxUnreal", at)!;
        a.Accepted.Should().BeTrue();
        a.Checks.Select(c => c.Name).Should().Equal("lock", "does its skill");
        (a.MovedMeters, a.ProgressFraction, a.ProgressNeeded, a.HasClip, a.EngineAccepted).Should().Be((0.638, 0.694, 0.5, true, (bool?)null));
        BrainAcceptance.Parse(verdict, "PoBoxUnreal", at, engineAccepted: false)!.Accepted.Should().BeFalse("the in-game test failed it");
        BrainAcceptance.Parse("""{"accepted":false,"refused":"not portable","checks":[]}""", "X", at)!.Refused.Should().Be("not portable");
        BrainAcceptance.Parse("not json", "X", at).Should().BeNull();
        BrainAcceptance.Parse("""{"checks":[]}""", "X", at).Should().BeNull("no verdict");

        // Re-check every brain: recheck_brains.py's status, in the panel's words
        var recheck = BrainRecheck.Parse("""
            {"state":"done","started":"2026-12-05T18:00:00+00:00","finished":"2026-12-05T19:00:00+00:00","total":2,"done":2,
             "counts":{"current":26,"stale":0,"removed":4},
             "results":[{"run":"worm3_old","creature":"worm3","skill":"crawl","state":"stale",
                         "before":{"passed":10,"total":10,"portable":true},"after":{"passed":0,"total":10,"portable":false},"changed":true},
                        {"run":"r1_x","creature":"unitree_r1_a5","skill":"walk","state":"stale","before":{"passed":9,"total":10,"portable":false},
                         "after":null,"changed":false,"error":"boom"}]}
            """, canStart: true);
        (recheck.State, recheck.Done, recheck.UpToDate, recheck.Removed, recheck.CanStart).Should().Be(("done", 2, 26, 4, true));
        recheck.Results[0].Before.Should().Be("10/10 test conditions, portable");
        (recheck.Results[0].After, recheck.Results[0].Changed).Should().Be(("0/10 test conditions", true));
        (recheck.Results[1].After, recheck.Results[1].Error).Should().Be(((string?)null, "boom"));
        BrainRecheck.Parse(null, canStart: false).State.Should().BeNull("never ran");
    }

    [Fact]
    public void BrainExportTests_Group01()
    {
        Step.Run(nameof(Targets_AreOnlyTheUniteConsumerRepos_MatchedExactly), Targets_AreOnlyTheUniteConsumerRepos_MatchedExactly);
        Step.Run(nameof(Targets_ResolveInsideTheirRepo_AndNothingElseResolves), Targets_ResolveInsideTheirRepo_AndNothingElseResolves);
        Step.Run(nameof(StoreIndex_ParsesEntries_AndOnlyAStoredNonLegacyBrainExports), StoreIndex_ParsesEntries_AndOnlyAStoredNonLegacyBrainExports);
        Step.Run(nameof(Results_ListVersionsAndUnversionedCandidates_AndAddTheTraining), Results_ListVersionsAndUnversionedCandidates_AndAddTheTraining);
        Step.Run(nameof(Registry_AddsOnce_UpdatesInPlace_AndKeepsTheFileFormat), Registry_AddsOnce_UpdatesInPlace_AndKeepsTheFileFormat);
        Step.Run(nameof(Curve_KeepsAtMostThePointsAsked_FirstAndLastIncluded), Curve_KeepsAtMostThePointsAsked_FirstAndLastIncluded);
        Step.Run(nameof(Log_SkipsFillerRowsWhereNoEpisodeEnded), Log_SkipsFillerRowsWhereNoEpisodeEnded);
        Step.Run(nameof(Accuracy_IsTheWorstEnvironment), Accuracy_IsTheWorstEnvironment);
        Step.Run(nameof(ManifestDiscovery_And_CrossCreatureSeeding_And_GpuPlugins_Work), ManifestDiscovery_And_CrossCreatureSeeding_And_GpuPlugins_Work);
        Step.Run(nameof(Acceptance_RunsForEveryApp_TheInGameTestOnlyForItsCreatures), Acceptance_RunsForEveryApp_TheInGameTestOnlyForItsCreatures);
    }
}
