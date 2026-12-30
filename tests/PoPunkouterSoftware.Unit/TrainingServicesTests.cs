using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;
using Xunit;

namespace PoPunkouterSoftware.Unit;

public sealed class TrainingServicesTests
{
    private static readonly GlobalCloudJobDto SampleCloudJob = new()
    {
        Id = "bball_queue",
        Repo = "PoBasketball",
        Source = "PoBasketball",
        Cwd = "sim",
        Setup = "uv sync",
        Command = "uv run python -m streetball.queue --hours {hours}",
        Hours = 6,
        TimeoutGraceMinutes = 30,
        SelfLimiting = true,
        Artifacts = ["sim/runs", "docs"],
    };

    private static readonly GlobalCloudJobDto SampleCpuJob = new()
    {
        Id = "boxunreal_stand_cpu",
        Repo = "PoBoxUnreal",
        Source = "PoBoxUnreal",
        ExtraRepos = ["PoPunkouterSoftware/unite"],
        Device = "cpu",
        Cwd = ".",
        Setup = "uv run python training/contract.py --check",
        Command = "uv run python training/ppo.py --run cloud_{run_id} --minutes {minutes} --resume",
        Hours = 6,
        TimeoutGraceMinutes = 15,
        SelfLimiting = true,
        Artifacts = ["training/runs"],
    };

    private static readonly GlobalCloudProfileDto CpuProfile = new()
    {
        MachineTypes = ["c2d-highcpu-8"],
        Zones = ["us-central1-a"],
        ImageFamilies = ["ubuntu-2204-lts"],
        ImageProject = "ubuntu-os-cloud",
        BootDiskSize = "50GB",
    };

    private static readonly GlobalCloudProfileDto GpuProfile = new()
    {
        MachineTypes = ["g2-standard-8"],
        Zones = ["us-central1-a"],
        ImageFamilies = ["common-cu129-ubuntu-2204-nvidia-580"],
        ImageProject = "deeplearning-platform-release",
        BootDiskSize = "150GB",
    };

    private static void BuildStartupScript_GpuJob_WaitsForTheDriverAndClonesWithoutAToken()
    {
        var script = TrainingPayloadBuilder.BuildGcpStartupScript(
            SampleCloudJob,
            "bball_queue_20261129_120000",
            hours: 4.5,
            bucketUri: "gs://demo-jobs/jobs/bball_queue_20261129_120000");

        script.Should().Contain("streetball.queue --hours 4.5");
        script.Should().Contain("'sim/runs' 'docs'");
        script.Should().Contain("nvidia-smi");
        script.Should().Contain("https://github.com/punkouter27/PoBasketball.git");
        script.Should().NotContain("x-access-token", "the Po repos are public, so no secret goes into VM metadata");
        script.Should().Contain("gcloud compute instances delete \"$VM_NAME\"");
        script.Should().NotContain("\r", "the VM runs it with bash");
    }

    private static void BuildStartupScript_CpuJob_ClonesTheExtraRepoAndFillsPlaceholders()
    {
        var script = TrainingPayloadBuilder.BuildGcpStartupScript(
            SampleCpuJob,
            "boxunreal_stand_cpu_20261130_080000",
            hours: 2,
            bucketUri: "gs://demo-jobs/jobs/boxunreal_stand_cpu_20261130_080000");

        script.Should().NotContain("nvidia-smi", "a CPU VM has no GPU to wait for");
        script.Should().Contain("https://github.com/punkouter27/PoBoxUnreal.git");
        script.Should().Contain("'https://github.com/punkouter27/PoPunkouterSoftware.git' \"$WORKDIR/PoPunkouterSoftware\"");
        script.Should().Contain("--run cloud_boxunreal_stand_cpu_20261130_080000 --minutes 120");
        script.Should().Contain("|| finish 93 \"setup failed\"");
    }

    private static void BuildStartupScript_CloudModel_DownloadsItsFilesIntoTheClone()
    {
        var files = new[]
        {
            new TrainingPayloadBuilder.VmFile("unite/creatures/my_spider/contract.json", "https://stpobrains.blob.core.windows.net/creatures/my_spider/files/contract.json?sig=a'b"),
            new TrainingPayloadBuilder.VmFile("unite/creatures/my_spider/meshes/leg.stl", "https://stpobrains.blob.core.windows.net/creatures/my_spider/files/meshes/leg.stl?sig=c"),
        };
        var script = TrainingPayloadBuilder.BuildGcpStartupScript(SampleCpuJob, "r1", 1, "gs://demo-jobs/jobs/r1", files);

        script.Should().Contain("Downloading 2 file(s) of the cloud model");
        script.Should().Contain("mkdir -p \"$WORKDIR/PoBoxUnreal/\"'unite/creatures/my_spider/meshes'");
        script.Should().Contain("-o \"$WORKDIR/PoBoxUnreal/\"'unite/creatures/my_spider/contract.json'");
        script.Should().Contain("'https://stpobrains.blob.core.windows.net/creatures/my_spider/files/contract.json?sig=a'\"'\"'b'", "a link is one shell word");
        script.Should().Contain("|| finish 94 'cloud model download failed: unite/creatures/my_spider/meshes/leg.stl'");
        script.IndexOf("Downloading 2 file(s)", StringComparison.Ordinal).Should()
            .BeGreaterThan(script.IndexOf("git clone", StringComparison.Ordinal), "the files go into the clone")
            .And.BeLessThan(script.IndexOf("Running setup", StringComparison.Ordinal));

        var escape = () => TrainingPayloadBuilder.BuildGcpStartupScript(SampleCpuJob, "r1", 1, "gs://b/jobs/r1",
            [new TrainingPayloadBuilder.VmFile("docs/../../etc/x", "https://a/b")]);
        escape.Should().Throw<ArgumentException>();
        var http = () => TrainingPayloadBuilder.BuildGcpStartupScript(SampleCpuJob, "r1", 1, "gs://b/jobs/r1",
            [new TrainingPayloadBuilder.VmFile("docs/x", "http://a/b")]);
        http.Should().Throw<ArgumentException>();
    }

    private static void ExpandCommand_ReplacesEveryPlaceholder()
    {
        TrainingPayloadBuilder.ExpandCommand("a {hours} b {minutes} c {run_id}", "r1", 1.5)
            .Should().Be("a 1.5 b 90 c r1");
    }

    private static void BuildCreateInstanceJson_CpuJob_IsASpotVmThatDeletesItselfWithoutGpu()
    {
        var json = TrainingPayloadBuilder.BuildCreateInstanceJson(
            "us-central1-a", "po-rl-box-1", "c2d-highcpu-8", CpuProfile, SampleCpuJob, "run_1", "#!/bin/bash", 25200);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        root.GetProperty("machineType").GetString().Should().EndWith("/c2d-highcpu-8");
        root.TryGetProperty("guestAccelerators", out _).Should().BeFalse();
        var scheduling = root.GetProperty("scheduling");
        scheduling.GetProperty("provisioningModel").GetString().Should().Be("SPOT");
        scheduling.GetProperty("instanceTerminationAction").GetString().Should().Be("DELETE");
        scheduling.GetProperty("maxRunDuration").GetProperty("seconds").GetString().Should().Be("25200");
        root.GetProperty("disks")[0].GetProperty("initializeParams").GetProperty("sourceImage").GetString()
            .Should().Be("projects/ubuntu-os-cloud/global/images/family/ubuntu-2204-lts");
        root.GetProperty("labels").GetProperty("po-device").GetString().Should().Be("cpu");
        root.GetProperty("labels").GetProperty("purpose").GetString().Should().Be("rl-training");
        root.GetProperty("metadata").GetProperty("items").GetRawText().Should().NotContain("install-nvidia-driver");
        var scopes = root.GetProperty("serviceAccounts")[0].GetProperty("scopes").EnumerateArray().Select(s => s.GetString()).ToList();
        scopes.Should().NotContain("https://www.googleapis.com/auth/cloud-platform");
        scopes.Should().Contain("https://www.googleapis.com/auth/devstorage.read_write");
    }

    private static void BuildCreateInstanceJson_GpuJob_UsesTheDeepLearningImageAndDriverMetadata()
    {
        var json = TrainingPayloadBuilder.BuildCreateInstanceJson(
            "us-central1-a", "po-rl-bball-1", "g2-standard-8", GpuProfile, SampleCloudJob, "run_1", "#!/bin/bash", 3600);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        root.GetProperty("machineType").GetString().Should().EndWith("/g2-standard-8");
        root.GetProperty("scheduling").GetProperty("onHostMaintenance").GetString().Should().Be("TERMINATE");
        root.GetProperty("metadata").GetProperty("items").GetRawText().Should().Contain("install-nvidia-driver");
        root.GetProperty("labels").GetProperty("po-device").GetString().Should().Be("gpu");
    }

    private static void InstanceName_IsAValidComputeEngineName()
    {
        var name = TrainingPayloadBuilder.InstanceName(SampleCpuJob, new DateTimeOffset(2026, 11, 30, 8, 5, 9, TimeSpan.Zero));

        name.Should().Be("po-rl-boxunreal-stand-cpu-261130-080509");
        name.Should().MatchRegex("^[a-z]([-a-z0-9]{0,61}[a-z0-9])?$");
    }

    private static void BuildStartupScript_AzureUpload_AndArchiveFiles()
    {
        const string sas = "sv=2024-11-04&ss=b&sp=cw&sig=testtoken123";
        var target = new TrainingPayloadBuilder.AzureUploadTarget("https://stpopunkoutersoftware2.blob.core.windows.net/unite-runs", sas);
        var script = TrainingPayloadBuilder.BuildGcpStartupScript(
            SampleCpuJob, "r_az_1", 1, "gs://demo-jobs/jobs/r_az_1", azureUpload: target);

        script.Should().Contain("sync_azure_once()");
        script.Should().Contain("x-ms-blob-type: BlockBlob");
        script.Should().Contain("https://stpopunkoutersoftware2.blob.core.windows.net/unite-runs/r_az_1");
        script.Should().NotContain($"log \"{sas}", "SAS token must never be logged");
        script.Should().NotContain($"echo \"{sas}", "SAS token must never be echoed");

        var badUrl = () => TrainingPayloadBuilder.BuildGcpStartupScript(
            SampleCpuJob, "r_az_1", 1, "gs://demo-jobs/jobs/r_az_1",
            azureUpload: new TrainingPayloadBuilder.AzureUploadTarget("http://insecure.example/c", sas));
        badUrl.Should().Throw<ArgumentException>();
        var badSas = () => TrainingPayloadBuilder.BuildGcpStartupScript(
            SampleCpuJob, "r_az_1", 1, "gs://demo-jobs/jobs/r_az_1",
            azureUpload: new TrainingPayloadBuilder.AzureUploadTarget("https://example.com/c", "sp=cw sig=bad"));
        badSas.Should().Throw<ArgumentException>();

        UniteRunArchive.ReadableFiles.Should().Contain(["colab_status.json", "SUMMARY.txt", "stopped.json"]);
    }

    [Fact]
    public void TrainingServicesTests_Group01()
    {
        Step.Run("BuildStartupScript_GpuJob_WaitsForTheDriverAndClonesWithoutAToken", () => BuildStartupScript_GpuJob_WaitsForTheDriverAndClonesWithoutAToken());
        Step.Run("BuildStartupScript_AzureUpload_AndArchiveFiles", () => BuildStartupScript_AzureUpload_AndArchiveFiles());
    }

    // Slice 6: Mark Complete only for a result that meets the contract; versions count up and freeze the requirements;
    // Improve reopens with new requirements and the next run fine-tunes the Complete version, never starts from scratch.
    private static void Versioning_CompleteFreezesTheNextVersion_AndImproveFineTunesIt()
    {
        var now = new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.Zero);
        var walk = new UniteBehaviourRecord
        {
            Id = "r1_walk",
            Title = "Walk",
            Creature = UniteBehaviourCatalog.R1,
            Skill = "walk",
            Status = BehaviourStatuses.InProgress,
            Requirements = "Walk forward at 0.5 m/s.",
        };
        var good = new BehaviourCandidateDto { PolicySha256 = new string('b', 64), RunId = "r1_walk_a", Target = TrainingTargets.Cloud, MeetsContract = true };
        var bad = new BehaviourCandidateDto
        {
            PolicySha256 = new string('c', 64),
            MeetsContract = false,
            Checks = [new ContractCheckDto { Id = "U8", Label = "Held up in all 10 environments", State = ContractChecks.Fail, Reason = "fell in push" }],
        };

        BehaviourVersioning.CompleteProblem(walk, good).Should().BeNull();
        BehaviourVersioning.CompleteProblem(walk, bad).Should().Contain("U8").And.Contain("fell in push");
        BehaviourVersioning.CompleteProblem(walk, bad, allowDraft: true).Should().BeNull("conforming smoke/dev brains with only U8/U9 failing can be published as drafts for THE PLAYGROUND");
        var brokenU5 = new BehaviourCandidateDto
        {
            PolicySha256 = new string('e', 64),
            MeetsContract = false,
            Checks =
            [
                new ContractCheckDto { Id = "U5", Label = "ONNX parity", State = ContractChecks.Fail, Reason = "diff > 1e-5" },
                new ContractCheckDto { Id = "U9", Label = "Portable", State = ContractChecks.Fail, Reason = "smoke tier" },
            ],
        };
        BehaviourVersioning.CompleteProblem(walk, brokenU5, allowDraft: true).Should().Contain("U5", "U1–U7 failures are never waived even for drafts");
        BehaviourVersioning.CompleteProblem(walk, null).Should().Contain("not one of this behaviour's");
        BehaviourVersioning.CompleteProblem(walk with { Status = BehaviourStatuses.NotTrained }, good).Should().Contain("no training result");
        BehaviourVersioning.CompleteProblem(walk with { Status = BehaviourStatuses.Complete, LatestVersion = 1 }, good).Should().Contain("Improve");

        var v1 = BehaviourVersioning.Freeze(walk, good, now, "r1_walk.html");
        v1.Version.Should().Be(1);
        v1.BrainName.Should().Be("r1_walk_v1");
        v1.Requirements.Should().Be("Walk forward at 0.5 m/s.");
        var done = BehaviourVersioning.Completed(walk, v1, now);
        done.Status.Should().Be(BehaviourStatuses.Complete);
        done.LatestVersion.Should().Be(1);

        BehaviourVersioning.Improve(walk, "x", now).Problem.Should().Contain("Only a Complete behaviour");
        BehaviourVersioning.Improve(done, "  ", now).Problem.Should().Contain("Say what");
        var (improved, _) = BehaviourVersioning.Improve(done, "Walk at 1 m/s on 8° slopes.", now);
        improved!.Status.Should().Be(BehaviourStatuses.InProgress);
        improved.BasedOnVersion.Should().Be(1);
        improved.LatestVersion.Should().Be(1, "v1 stays the exportable version until v2 is Complete");
        var v2 = BehaviourVersioning.Freeze(improved, new BehaviourCandidateDto { PolicySha256 = new string('d', 64), RunId = "r1_walk_b", MeetsContract = true }, now, null);
        (v2.Version, v2.ImprovedFrom, v2.Requirements).Should().Be((2, 1, "Walk at 1 m/s on 8° slopes."));
        BehaviourVersioning.Completed(improved, v2, now).BasedOnVersion.Should().BeNull();

        // The improved run fetches v1's final checkpoint and fine-tunes it (--resume-from), it does not continue v1's schedule.
        var from = BehaviourTrainingPlan.VersionCheckpoint(v1, "gs://demo-jobs");
        from.Should().Be("gs://demo-jobs/jobs/r1_walk_a/unite/cloud_runs/r1_walk_a/latest.pt");
        var job = BehaviourTrainingPlan.CloudJob(improved, null, 2, from);
        TrainingPayloadBuilder.ExpandCommand(job.Command, "r1_walk_b", 2).Should()
            .Contain($"gcloud storage cp --quiet '{from}' ../cloud_runs/r1_walk_b.from.pt")
            .And.Contain("--resume-from ../cloud_runs/r1_walk_b.from.pt").And.NotContain("--continue-from");
        BehaviourTrainingPlan.VersionCheckpoint(new BehaviourVersionDto { RunId = "r1_walk_a", Target = TrainingTargets.Laptop }, "gs://x").Should().Be("../behaviour_runs/r1_walk_a/latest.pt");

        var row = UniteBehaviourStore.VersionToEntity("r1_walk", v1);
        row.RowKey.Should().Be("v-00001");
        UniteBehaviourStore.FromEntity(UniteBehaviourStore.ToEntity(improved))!.BasedOnVersion.Should().Be(1);
    }

    [Fact]
    public void TrainingServicesTests_Group02()
    {
        Step.Run("Versioning_CompleteFreezesTheNextVersion_AndImproveFineTunesIt", () => Versioning_CompleteFreezesTheNextVersion_AndImproveFineTunesIt());
        Step.Run("BuildStartupScript_CpuJob_ClonesTheExtraRepoAndFillsPlaceholders", () => BuildStartupScript_CpuJob_ClonesTheExtraRepoAndFillsPlaceholders());
        Step.Run("BuildStartupScript_CloudModel_DownloadsItsFilesIntoTheClone", () => BuildStartupScript_CloudModel_DownloadsItsFilesIntoTheClone());
        Step.Run("ExpandCommand_ReplacesEveryPlaceholder", () => ExpandCommand_ReplacesEveryPlaceholder());
        Step.Run("BuildCreateInstanceJson_CpuJob_IsASpotVmThatDeletesItselfWithoutGpu", () => BuildCreateInstanceJson_CpuJob_IsASpotVmThatDeletesItselfWithoutGpu());
    }

    // Slice 3: a behaviour's run is built per behaviour (not from the catalog), the same schedule on both targets, and a
    // Continue fetches the stopped run's checkpoint. The VM turns the owner's STOP marker into SIGINT.
    private static void BehaviourPlan_BuildsTheSameScheduleOnBothTargets_AndContinueFetchesTheCheckpoint()
    {
        var walk = new UniteBehaviourRecord { Id = "r1_walk", Title = "Walk", Creature = UniteBehaviourCatalog.R1, Skill = "walk" };
        var uri = BehaviourTrainingPlan.CloudCheckpoint("gs://demo-jobs/", "r1_walk_a");
        uri.Should().Be("gs://demo-jobs/jobs/r1_walk_a/unite/cloud_runs/r1_walk_a/checkpoint.pt");

        var fresh = BehaviourTrainingPlan.CloudJob(walk, null, 99);
        fresh.Id.Should().Be("bhv_r1_walk");
        fresh.Device.Should().Be("cpu");
        fresh.Hours.Should().Be(BehaviourTrainingPlan.MaxHours, "the budget is clamped");
        fresh.Artifacts.Should().Equal("unite/cloud_runs");
        fresh.Command.Should().Contain("--creature unitree_r1_a5 --skill walk")
            .And.Contain($"--iters {TrainingSchedule.Iterations} --num-envs {TrainingSchedule.NumEnvs} --steps {TrainingSchedule.StepsPerEnv}")
            .And.NotContain("--continue-from").And.NotContain("gcloud storage cp");
        fresh.Setup.Should().Contain("mujoco==4.2.0", "the contract's MuJoCo version");
        ((long)TrainingSchedule.Iterations * TrainingSchedule.NumEnvs * TrainingSchedule.StepsPerEnv).Should().BeGreaterThanOrEqualTo(10_000_000,
            "a full schedule must reach the release tier (R41)");

        var resumed = BehaviourTrainingPlan.CloudJob(walk, uri, 3);
        var command = TrainingPayloadBuilder.ExpandCommand(resumed.Command, "r1_walk_b", 3);
        command.Should().Contain($"gcloud storage cp --quiet '{uri}' ../cloud_runs/r1_walk_b.from.pt && ")
            .And.Contain("--continue-from ../cloud_runs/r1_walk_b.from.pt")
            .And.Contain("--out ../cloud_runs/r1_walk_b");

        var script = TrainingPayloadBuilder.BuildGcpStartupScript(resumed, "r1_walk_b", 3, "gs://demo-jobs/jobs/r1_walk_b");
        script.Should().Contain("gcloud storage ls \"$BUCKET_URI/STOP\"").And.Contain("kill -INT \"$TRAINER\"")
            .And.Contain("finish 0 \"stopped by the owner\"").And.Contain("stopped at the time limit");

        var laptop = BehaviourTrainingPlan.LaptopCommand(walk, "r1_walk_c", "../behaviour_runs/r1_walk_b/checkpoint.pt");
        laptop.Should().StartWith("uv run --no-project --python 3.12 --with mujoco==4.2.0")
            .And.Contain("--out '../behaviour_runs/r1_walk_c'")
            .And.Contain("--continue-from '../behaviour_runs/r1_walk_b/checkpoint.pt'");
        BehaviourTrainingPlan.RunId("r1_walk", new DateTimeOffset(2026, 11, 30, 9, 5, 7, TimeSpan.Zero)).Should().Be("r1_walk_20261130_090507");

        // Export now: the stopped run's own checkpoint, exported into its own folder, with no training schedule.
        var export = BehaviourTrainingPlan.LaptopExportCommand(walk, "r1_walk_b");
        export.Should().StartWith("uv run --no-project --python 3.12 --with mujoco==4.2.0")
            .And.Contain("--creature unitree_r1_a5 --skill walk")
            .And.Contain("--export-from '../behaviour_runs/r1_walk_b/checkpoint.pt' --out '../behaviour_runs/r1_walk_b'")
            .And.NotContain("--iters").And.NotContain("--continue-from");

        // A Windows ARM laptop: torch has no win_arm64 wheels, so the x64 Python runs under emulation.
        BehaviourTrainingPlan.LaptopCommand(walk, "r1_walk_c", null, python: BehaviourTrainingPlan.WindowsArm64Python)
            .Should().StartWith("uv run --no-project --python cpython-3.12-windows-x86_64-none --with mujoco==4.2.0");

        // The laptop GPU (MuJoCo Warp): CUDA torch from the cu130 index, 500 iters for posture / 1200 for locomotion
        // (4096 × 24 steps/iter), no CPU workers.
        var gpu = BehaviourTrainingPlan.LaptopCommand(walk, "r1_walk_g", null, gpu: true);
        gpu.Should().Contain("--with mujoco-warp==4.2.0").And.Contain("torch==2.14.1+cu130").And.Contain("download.pytorch.org/whl/cu130")
            .And.Contain("--backend warp").And.Contain("--iters 1200 --num-envs 4096 --steps 24").And.NotContain("--cpu").And.NotContain("--curriculum");
        TrainingSchedule.PlannedIterations(gpu: true, quick: false).Should().Be(500);
        TrainingSchedule.PlannedIterations(gpu: true, quick: false, skill: "walk").Should().Be(TrainingSchedule.GpuLocomotionIterations);
        TrainingSchedule.PlannedIterations(gpu: true, quick: false, skill: "stand", minTrainingHours: 2.0).Should().BeGreaterThan(TrainingSchedule.GpuIterations);
        TrainingSchedule.PlannedIterations(gpu: true, quick: true, skill: "walk", minTrainingHours: 2.0).Should().Be(TrainingSchedule.GpuQuickIterations);
        TrainingSchedule.EstimateRunHours(gpu: true, quick: false, skill: "stand").Should().BeGreaterThan(0.3).And.BeLessThan(0.6);
        TrainingSchedule.EstimateRunHours(gpu: true, quick: false, skill: "walk").Should().BeGreaterThan(0.8).And.BeLessThan(1.3);
        TrainingSchedule.EstimateRunHours(gpu: true, quick: false, skill: "stand", minTrainingHours: 2.5).Should().BeGreaterThanOrEqualTo(2.5);
        TrainingSchedule.EstimateRunHours(gpu: false, quick: false, skill: "stand").Should().BeGreaterThan(1.0);
        TrainingSchedule.PlannedIterations(gpu: false, quick: true).Should().Be(TrainingSchedule.QuickIterations);
        ((long)TrainingSchedule.GpuIterations * TrainingSchedule.GpuNumEnvs * TrainingSchedule.GpuStepsPerEnv).Should().BeGreaterThanOrEqualTo(10_000_000);
        BehaviourTrainingPlan.LaptopCommand(walk, "r1_walk_g", null, quick: true, gpu: true).Should().Contain("--iters 25 ");
        TrainingSchedule.GpuSupports("hold_centre").Should().BeFalse();
        TrainingSchedule.GpuSupports("stand").Should().BeTrue();

        // A fine-tune (--resume-from) trains on the full envelope from iteration 1, and so does the Continue of one.
        BehaviourTrainingPlan.LaptopCommand(walk, "r1_walk_h", null, "../behaviour_runs/r1_walk_v3/latest.pt", gpu: true)
            .Should().Contain("--resume-from '../behaviour_runs/r1_walk_v3/latest.pt' --curriculum full");
        BehaviourTrainingPlan.LaptopCommand(walk, "r1_walk_i", "../behaviour_runs/r1_walk_h/checkpoint.pt", fullCurriculum: true)
            .Should().Contain("--continue-from '../behaviour_runs/r1_walk_h/checkpoint.pt' --curriculum full").And.NotContain("--resume-from");
        TrainingPayloadBuilder.ExpandCommand(BehaviourTrainingPlan.CloudJob(walk, null, 3, "gs://b/jobs/x/latest.pt").Command, "r1_walk_j", 3)
            .Should().Contain("gcloud storage cp --quiet 'gs://b/jobs/x/latest.pt' ../cloud_runs/r1_walk_j.from.pt")
            .And.Contain("--resume-from ../cloud_runs/r1_walk_j.from.pt --curriculum full");

        BehaviourPlan_SeedIsTheBestBrainItCanStartFrom();
    }

    // Step 3 (owner, 2026-12-03): a new run starts from the behaviour's own best brain, else the best brain of the same
    // model (the R1 stand from the walk: unite_train.py --resume-from takes any checkpoint of the creature), only where
    // the checkpoint is, never a brain of an older contract; nothing to start from means scratch.
    private static void BehaviourPlan_SeedIsTheBestBrainItCanStartFrom()
    {
        var stand = new UniteBehaviourRecord { Id = "r1_stand", Title = "Stand", Creature = UniteBehaviourCatalog.R1, Skill = "stand" };
        var walk = stand with { Id = "r1_walk", Title = "Walk", Skill = "walk" };
        var other = stand with { Id = "other_walk", Title = "Walk", Creature = "other_model", Skill = "walk" };
        BehaviourCandidateDto C(string run, string target, int held, int major = 3, int day = 1) => new()
        {
            RunId = run,
            Target = target,
            ProducedAt = new DateTimeOffset(2026, 12, day, 0, 0, 0, TimeSpan.Zero),
            Corners = Enumerable.Range(0, 10).ToDictionary(i => $"c{i}", i => i < held),
            ContractMajor = major,
            CurrentContractMajor = 3,
        };
        UniteBehaviourSession S(string behaviour, string run, string checkpoint) => new()
        {
            BehaviourId = behaviour,
            RunId = run,
            Target = TrainingTargets.Cloud,
            State = SessionStates.Finished,
            Checkpoint = checkpoint,
        };
        var brains = new List<BehaviourTrainingPlan.SeedBrain>
        {
            new(walk, C("r1_walk_v3", TrainingTargets.Laptop, 9), null),
            new(walk, C("r1_walk_backstep_cloud", TrainingTargets.Cloud, 9),
                S("r1_walk", "r1_walk_backstep_cloud", "gs://b/jobs/r1_walk_backstep_cloud/unite/cloud_runs/r1_walk_backstep_cloud/walk/checkpoint.pt")),
            new(walk, C("r1_walk_v1", TrainingTargets.Laptop, 10, major: 1), null),
            new(other, C("other_v3", TrainingTargets.Laptop, 10), null),
        };

        var fromWalk = BehaviourTrainingPlan.Seed(stand, TrainingTargets.Laptop, null, brains, "gs://b")!;
        (fromWalk.Kind, fromWalk.RunId, fromWalk.Skill, fromWalk.CornersHeld).Should().Be(("model", "r1_walk_v3", "walk", 9),
            "no stand brain yet: the walk brain of the same model, not a v1 brain nor another model's");
        fromWalk.Checkpoint.Should().Be("../behaviour_runs/r1_walk_v3/latest.pt");
        BehaviourTrainingPlan.Seed(stand, TrainingTargets.Cloud, null, brains, "gs://b")!.Checkpoint
            .Should().Be("gs://b/jobs/r1_walk_backstep_cloud/unite/cloud_runs/r1_walk_backstep_cloud/walk/latest.pt", "a catalog job's sub-folder");
        BehaviourTrainingPlan.Seed(stand, TrainingTargets.Laptop, null, brains, "gs://b", run => run != "r1_walk_v3")
            .Should().BeNull("a laptop run folder without latest.pt cannot be fine-tuned");

        var colabOnly = new List<BehaviourTrainingPlan.SeedBrain>
        {
            new(walk, C("factory_colab_r1_walk_20261218_093915", TrainingTargets.Cloud, 10),
                S("r1_walk", "factory_colab_r1_walk_20261218_093915", "local/colab/latest.pt")),
        };
        BehaviourTrainingPlan.Seed(stand, TrainingTargets.Cloud, null, colabOnly, "gs://b")
            .Should().BeNull("headless Colab checkpoints are not in GCS so a GCP Spot VM cannot download them");

        brains.Add(new(stand, C("r1_stand_v4", TrainingTargets.Laptop, 9, day: 2), null));
        brains.Add(new(stand, C("r1_stand_scratch", TrainingTargets.Laptop, 6, day: 3), null));
        var own = BehaviourTrainingPlan.Seed(stand, TrainingTargets.Laptop, null, brains, "gs://b")!;
        (own.Kind, own.RunId).Should().Be(("own", "r1_stand_v4"), "the behaviour's own best brain, not its newest");
        BehaviourTrainingPlan.Seed(other with { Id = "other_new" }, TrainingTargets.Cloud, null, brains, "gs://b").Should().BeNull("nothing to start from: scratch");

        var v2 = new BehaviourVersionDto { Version = 2, RunId = "r1_stand_v2run", Target = TrainingTargets.Laptop, Result = C("r1_stand_v2run", TrainingTargets.Laptop, 10) };
        var version = BehaviourTrainingPlan.Seed(stand, TrainingTargets.Laptop, v2, brains, "gs://b")!;
        (version.Kind, version.Version, version.Checkpoint).Should().Be(("version", 2, "../behaviour_runs/r1_stand_v2run/latest.pt"), "Improve trains from its version");

        // Matching baseSkill takes precedence over a newer unrelated same-model brain; get_up trains from scratch; 0-pass skipped.
        var go2Walk = new UniteBehaviourRecord { Id = "go2_walk", Creature = "go2", Skill = "walk", Title = "Walk" };
        var go2Sit = new UniteBehaviourRecord { Id = "go2_sit_down", Creature = "go2", Skill = "sit_down", Title = "Sit down" };
        var go2Trot = new UniteBehaviourRecord { Id = "go2_trotting_pace", Creature = "go2", Skill = "trotting_pace", Title = "Trot forward" };
        var go2GetUp = new UniteBehaviourRecord { Id = "go2_get_up", Creature = "go2", Skill = "get_up", Title = "Get up" };
        var go2ZeroPass = C("go2_trot_zero", TrainingTargets.Laptop, 0);
        go2ZeroPass.Corners = new Dictionary<string, bool> { ["nominal"] = false, ["push"] = false, ["slope"] = false };
        var go2Brains = new List<BehaviourTrainingPlan.SeedBrain>
        {
            new(go2Walk, C("go2_walk_v1", TrainingTargets.Laptop, 5, day: 1), null),
            new(go2Sit, C("go2_sit_v1", TrainingTargets.Laptop, 5, day: 3), null),
            new(go2Trot, go2ZeroPass, null),
        };
        var trotSeed = BehaviourTrainingPlan.Seed(go2Trot, TrainingTargets.Laptop, null, go2Brains, "gs://b", baseSkill: "walk")!;
        (trotSeed.Kind, trotSeed.RunId, trotSeed.Skill).Should().Be(("model", "go2_walk_v1", "walk"),
            "trotting_pace prefers matching base skill 'walk' over newer 'sit_down' and skips 0-pass candidates");
        BehaviourTrainingPlan.Seed(go2GetUp, TrainingTargets.Laptop, null, go2Brains, "gs://b")
            .Should().BeNull("get_up has a conflicting start state and trains from scratch");
    }

    // When Start and Continue are allowed, and which session Continue resumes.
    private static void BehaviourPlan_StartAndContinueRules()
    {
        var t0 = new DateTimeOffset(2026, 11, 30, 8, 0, 0, TimeSpan.Zero);
        var walk = new UniteBehaviourRecord { Id = "r1_walk", Title = "Walk", Creature = UniteBehaviourCatalog.R1, Skill = "walk", Status = BehaviourStatuses.InProgress };
        UniteBehaviourSession S(string run, string target, string state, int minutes, bool ckpt = true) => new()
        {
            BehaviourId = "r1_walk",
            RunId = run,
            Target = target,
            State = state,
            StartedAt = t0.AddMinutes(minutes),
            Checkpoint = $"{run}/checkpoint.pt",
            HasCheckpoint = ckpt,
        };
        var cloud = new BehaviourTrainRequest { Target = TrainingTargets.Cloud };
        var cont = new BehaviourTrainRequest { Target = TrainingTargets.Cloud, Continue = true };

        BehaviourTrainingPlan.StartProblem(walk, [], cloud).Should().BeNull();
        BehaviourTrainingPlan.StartProblem(walk, [], cont).Should().Contain("no stopped Google Cloud session");
        BehaviourTrainingPlan.StartProblem(walk, [], new BehaviourTrainRequest { Target = "colab" }).Should().Contain("Unknown");
        BehaviourTrainingPlan.StartProblem(walk, [], new BehaviourTrainRequest { Target = "mars" }).Should().Contain("Unknown");
        BehaviourTrainingPlan.StartProblem(walk with { Retired = true }, [], cloud).Should().Contain("retired");
        BehaviourTrainingPlan.StartProblem(walk with { Status = BehaviourStatuses.Complete, LatestVersion = 2 }, [], cloud)
            .Should().Contain("Improve").And.Contain("v2");
        BehaviourTrainingPlan.StartProblem(walk, [S("a", TrainingTargets.Laptop, SessionStates.Running, 0)], cloud)
            .Should().Contain("already training", "one run per behaviour, whatever the target");

        var stopped = S("b", TrainingTargets.Cloud, SessionStates.Stopped, 10);
        BehaviourTrainingPlan.ContinueSource([S("a", TrainingTargets.Cloud, SessionStates.Stopped, 0), stopped], TrainingTargets.Cloud)
            .Should().Be(stopped, "the newest session of the target");
        BehaviourTrainingPlan.ContinueSource([stopped, S("c", TrainingTargets.Cloud, SessionStates.Finished, 20)], TrainingTargets.Cloud)
            .Should().BeNull("a finished run is a result, not something to continue");
        BehaviourTrainingPlan.ContinueSource([S("d", TrainingTargets.Cloud, SessionStates.Failed, 0)], TrainingTargets.Cloud)!.RunId
            .Should().Be("d", "a reclaimed VM's last synced checkpoint can be continued");
        BehaviourTrainingPlan.ContinueSource([S("e", TrainingTargets.Cloud, SessionStates.Failed, 0, ckpt: false)], TrainingTargets.Cloud)
            .Should().BeNull();
        BehaviourTrainingPlan.ContinueSource([stopped, S("f", TrainingTargets.Cloud, SessionStates.Failed, 30, ckpt: false)], TrainingTargets.Cloud)
            .Should().Be(stopped, "a continue whose VM never started must not hide the stopped run it was continuing (seen live 2026-12-01)");

        // The VM insert answers 200 at once; quota errors arrive on the operation (seen live: QUOTA_EXCEEDED).
        var failed = TrainingPayloadBuilder.ReadOperation(
            """{"status":"DONE","selfLink":"https://x/op1","error":{"errors":[{"code":"QUOTA_EXCEEDED","message":"Quota 'CPUS_ALL_REGIONS' exceeded. Limit: 12.0 globally."}]}}""");
        failed.Should().Be((true, "Quota 'CPUS_ALL_REGIONS' exceeded. Limit: 12.0 globally.", "QUOTA_EXCEEDED", "https://x/op1"));
        TrainingPayloadBuilder.IsQuotaError(failed.Code).Should().BeTrue();
        TrainingPayloadBuilder.IsQuotaError("ZONE_RESOURCE_POOL_EXHAUSTED").Should().BeFalse("no capacity in one zone: try the next");
        TrainingPayloadBuilder.ReadOperation("""{"status":"RUNNING","selfLink":"https://x/op2"}""").Should().Be((false, null, null, "https://x/op2"));
        TrainingPayloadBuilder.ReadOperation("not json").Should().Be((false, null, null, null));
        BehaviourTrainingPlan.ContinueSource([stopped], TrainingTargets.Laptop).Should().BeNull("a checkpoint lives where it was trained");
        var laptopStopped = S("g", TrainingTargets.Laptop, SessionStates.Stopped, 40);
        BehaviourTrainingPlan.ExportSource([stopped, laptopStopped]).Should().Be(laptopStopped);
        BehaviourTrainingPlan.ExportSource([stopped]).Should().BeNull("cloud runs are not exported early");
        BehaviourTrainingPlan.ExportSource([laptopStopped, S("h", TrainingTargets.Cloud, SessionStates.Running, 50)])
            .Should().BeNull("nothing exports while a run trains");
        BehaviourTrainingPlan.StartProblem(walk, [stopped], cont).Should().BeNull();

        var row = UniteBehaviourStore.SessionToEntity(stopped with { Note = "Stopped with a checkpoint.", EndedAt = t0.AddHours(1), ContinuedFrom = "a" });
        row.RowKey.Should().StartWith(UniteBehaviourStore.SessionPrefix);
        UniteBehaviourStore.SessionFromEntity(row).Should().Be(stopped with { Note = "Stopped with a checkpoint.", EndedAt = t0.AddHours(1), ContinuedFrom = "a" });
        string.CompareOrdinal(UniteBehaviourStore.SessionRowKey(t0.AddMinutes(1)), UniteBehaviourStore.SessionRowKey(t0))
            .Should().BeNegative("newer sessions sort first");
        row["State"] = "exploded";
        UniteBehaviourStore.SessionFromEntity(row)!.State.Should().Be(SessionStates.Failed);
    }

    private static string RepoFile(params string[] parts) => RepoPaths.At(parts);

    // Slice 4: a finished run's files → a candidate with the UNITE checks, on a real R1 smoke run (Fixtures/r1_smoke_run,
    // made by unite_train.py --smoke) and the real R1 contract. A smoke run is conforming but can never be Complete.
    private static void Candidate_RealSmokeRun_ConformsButIsNotPortable_AndReleaseShapedRunsMeetTheContract()
    {
        string Fixture(string f) => File.ReadAllText(RepoFile("tests", "PoPunkouterSoftware.Unit", "Fixtures", "r1_smoke_run", f));
        var contract = CandidateEvaluator.ReadContract(File.ReadAllText(RepoFile("unite", "creatures", "unitree_r1_a5", "contract.json")))!;
        contract.NObs.Should().Be(131);
        contract.NAction.Should().Be(28);
        // U6 follows the envelope file (v6 since 2026-12-18, compatible with v4 and v5), not a fixed number; unreadable falls back to 2.
        CandidateEvaluator.ReadEnvelopeVersion(File.ReadAllText(RepoFile("unite", "training-envelope.json"))).Should().BeGreaterThanOrEqualTo(6);
        CandidateEvaluator.ReadEnvelopeVersion(null).Should().Be(2);

        var session = new UniteBehaviourSession
        {
            BehaviourId = "r1_walk",
            RunId = "r1_walk_smoke",
            Target = TrainingTargets.Laptop,
            State = SessionStates.Finished,
            StartedAt = DateTimeOffset.UnixEpoch,
            Checkpoint = "x",
        };
        var at = new DateTimeOffset(2026, 12, 1, 1, 0, 0, TimeSpan.Zero);
        string State(BehaviourCandidateDto c, string id) => c.Checks.Single(x => x.Id == id).State;

        var smokeSidecar = System.Text.Json.Nodes.JsonNode.Parse(Fixture("policy.json"))!;
        smokeSidecar["interface_sha256"] = contract.InterfaceSha256;
        smokeSidecar["interface_sha256_16"] = contract.InterfaceSha256[..16];
        var smokeSidecarJson = smokeSidecar.ToJsonString();

        var smoke = CandidateEvaluator.Evaluate(session, at, smokeSidecarJson, Fixture("policy.training.json"), Fixture("eval.json"), contract)!;
        smoke.PolicySha256.Should().HaveLength(64);
        smoke.Tier.Should().Be("smoke");
        smoke.Corners.Should().HaveCount(10);
        smoke.Checks.Select(c => c.Id).Should().Equal(ContractChecks.All.Select(c => c.Id));
        foreach (var id in new[] { "U1", "U2", "U3", "U4", "U5", "U6", "U7" })
            State(smoke, id).Should().Be(ContractChecks.Pass, id);
        smoke.Checks.Single(c => c.Id == "U8").Reason.Should().Contain("1 episode(s)").And.Contain("20", "R40 needs 20 episodes per environment");
        smoke.Checks.Single(c => c.Id == "U9").Reason.Should().Contain("smoke is never portable");
        State(smoke, "U10").Should().Be(ContractChecks.AtComplete);
        smoke.MeetsContract.Should().BeFalse();
        // R46: the fixture was trained under UNITE v1 (MuJoCo 4.0.0, no contract_version); the R1 contract is v4 now, so the
        // pages mark it "retrain to play" and offer no Watch in 3D. A v3 sidecar (or one naming its major) plays.
        (smoke.ContractMajor, smoke.CurrentContractMajor).Should().Be((1, 4));
        UniteContractMajors.Problem(smoke.ContractMajor, smoke.CurrentContractMajor).Should().Be("Built for UNITE v1 — re-certify to play");
        UniteContractMajors.FromSidecar(null, "4.1.0").Should().Be(3);
        UniteContractMajors.FromSidecar(2, "4.0.0").Should().Be(2);
        UniteContractMajors.FromSidecar(null, null).Should().Be(1);
        UniteContractMajors.Plays(null, 2).Should().BeTrue("a snapshot crawled before majors were recorded stays playable");
        // U1 checks the behaviour's own model: an R1 brain is not a G1 behaviour's brain.
        CandidateEvaluator.Evaluate(session, at, Fixture("policy.json"), Fixture("policy.training.json"), Fixture("eval.json"), contract, "g1")!
            .Checks.Single(c => c.Id == "U1").Reason.Should().Contain("(g1)");

        // The same run shaped like a release run: portable sidecar, 20 episodes everywhere → meets the contract.
        var sidecar = System.Text.Json.Nodes.JsonNode.Parse(smokeSidecarJson)!;
        sidecar["portable"] = true;
        sidecar["tier"] = "release";
        sidecar["not_portable_reasons"] = new System.Text.Json.Nodes.JsonArray();
        CandidateEvaluator.Evaluate(session, at, sidecar.ToJsonString(), Fixture("policy.training.json"), Fixture("eval.json"), contract)!
            .Should().Match<BehaviourCandidateDto>(c => c.Scope == "portable" && c.Ready == true, "a v3 sidecar is read the old way");
        var eval = System.Text.Json.Nodes.JsonNode.Parse(Fixture("eval.json"))!.AsObject();
        foreach (var (_, corner) in eval)
            corner!["episodes"] = 20;
        var release = CandidateEvaluator.Evaluate(session, at, sidecar.ToJsonString(), Fixture("policy.training.json"), eval.ToJsonString(), contract)!;
        release.MeetsContract.Should().BeTrue(string.Join("; ", release.Checks.Where(c => c.State == ContractChecks.Fail).Select(c => $"{c.Id}: {c.Reason}")));

        // UNITE v4: an app brain (131 + 17 inputs) passes U2 with its scene's extra block and U9 by ready in its
        // scope, never by portable; the same 148 inputs without a scene are not the contract's interface.
        var app = System.Text.Json.Nodes.JsonNode.Parse(sidecar.ToJsonString())!;
        app["n_obs"] = contract.NObs + 17;
        app["portable"] = false;
        app["scope"] = "app";
        app["ready"] = true;
        app["app_scene"] = new System.Text.Json.Nodes.JsonObject
        {
            ["id"] = "pobasketballunreal_dribble",
            ["app"] = "PoBasketballUnreal",
            ["n_extra"] = 17,
        };
        BehaviourCandidateDto AppCandidate() =>
            CandidateEvaluator.Evaluate(session, at, app.ToJsonString(), Fixture("policy.training.json"), eval.ToJsonString(), contract)!;
        State(AppCandidate(), "U2").Should().Be(ContractChecks.Pass);
        State(AppCandidate(), "U9").Should().Be(ContractChecks.Pass);
        app["ready"] = false;
        AppCandidate().Checks.Single(c => c.Id == "U9").Reason.Should().Contain("PoBasketballUnreal");
        app.AsObject().Remove("app_scene");
        State(AppCandidate(), "U2").Should().Be(ContractChecks.Fail);

        // v4 sidecars say scope + ready: a posture brain is judged by ready, and the badge words follow the scope.
        var v4 = System.Text.Json.Nodes.JsonNode.Parse(sidecar.ToJsonString())!;
        v4["scope"] = "portable";
        v4["ready"] = false;
        v4["portable"] = true;
        v4["not_ready_reasons"] = new System.Text.Json.Nodes.JsonArray("eval push: falls_per_min 4 > 1.0");
        var notReady = CandidateEvaluator.Evaluate(session, at, v4.ToJsonString(), Fixture("policy.training.json"), eval.ToJsonString(), contract)!;
        (notReady.Scope, notReady.Ready).Should().Be(("portable", false));
        notReady.Checks.Single(c => c.Id == "U9").Reason.Should().Contain("falls_per_min");
        var v6Contract = contract with { EnvelopeVersion = 6 };
        v4["envelope_version"] = 4;
        State(CandidateEvaluator.Evaluate(session, at, v4.ToJsonString(), Fixture("policy.training.json"), eval.ToJsonString(), v6Contract)!, "U6")
            .Should().Be(ContractChecks.Pass, "v4 brains share the exact physical envelope with v6");
        v4["envelope_version"] = 5;
        State(CandidateEvaluator.Evaluate(session, at, v4.ToJsonString(), Fixture("policy.training.json"), eval.ToJsonString(), v6Contract)!, "U6")
            .Should().Be(ContractChecks.Pass, "v5 brains share the exact physical envelope with v6");
        v4["envelope_version"] = 3;
        State(CandidateEvaluator.Evaluate(session, at, v4.ToJsonString(), Fixture("policy.training.json"), eval.ToJsonString(), v6Contract)!, "U6")
            .Should().Be(ContractChecks.Fail);

        // Two-tier v6 U8 check: virtual models pass U8 with 5/5 game-world corners; physical R1 still requires 10/10.
        var virtualEval = new System.Text.Json.Nodes.JsonObject();
        foreach (var k in new[] { "nominal", "friction_lo", "push", "slope", "rough" })
            virtualEval[k] = eval[k]!.DeepClone();
        var virtualSidecar = System.Text.Json.Nodes.JsonNode.Parse(sidecar.ToJsonString())!;
        virtualSidecar["creature"] = "grandma";
        State(CandidateEvaluator.Evaluate(session, at, virtualSidecar.ToJsonString(), Fixture("policy.training.json"), virtualEval.ToJsonString(), v6Contract, "grandma")!, "U8")
            .Should().Be(ContractChecks.Pass, "virtual/game models use the 5-corner game-world standard");
        State(CandidateEvaluator.Evaluate(session, at, sidecar.ToJsonString(), Fixture("policy.training.json"), virtualEval.ToJsonString(), v6Contract, UniteBehaviourCatalog.R1)!, "U8")
            .Should().Be(ContractChecks.Fail, "physical R1 still requires all 10 hardware corners");
        UniteBrainScope.Describe("portable", true, false).Should().Be("Portable, ready");
        UniteBrainScope.Describe("posture", true, true, "gantry").Should().Be("Gantry posture, ready for the robot");
        UniteBrainScope.Describe("app", true, false, null, "PoBasketballUnreal").Should().Be("App brain (PoBasketballUnreal), ready");
        UniteBrainScope.Of(null, null, true).Should().Be(("portable", true), "a v3 index entry has no scope");

        eval["push"]!["pass"] = false;
        CandidateEvaluator.Evaluate(session, at, sidecar.ToJsonString(), Fixture("policy.training.json"), eval.ToJsonString(), contract)!
            .Checks.Single(c => c.Id == "U8").Reason.Should().Be("failed in push");
        sidecar["interface_sha256"] = new string('0', 64);
        State(CandidateEvaluator.Evaluate(session, at, sidecar.ToJsonString(), Fixture("policy.training.json"), Fixture("eval.json"), contract)!, "U2")
            .Should().Be(ContractChecks.Fail);
        CandidateEvaluator.Evaluate(session, at, null, Fixture("policy.training.json"), Fixture("eval.json"), contract)
            .Should().BeNull("no sidecar means the export guard never passed: there is no brain to name");

        var row = UniteBehaviourStore.CandidateToEntity("r1_walk", smoke);
        row.RowKey.Should().Be(UniteBehaviourStore.CandidatePrefix + smoke.PolicySha256);
        UniteBehaviourStore.CandidateFromEntity(row)!.Checks.Should().BeEquivalentTo(smoke.Checks);

        // Headless Google Colab GPU runs are parsed from colab_meta.json + colab_status.json for site adoption.
        var colabMeta = """{"creature":"audience_worm3","skill":"crawl_patrol","slug":"audience_worm3_crawl_patrol","warp_iters":2000}""";
        var colabDone = """{"status":"finished","exit_code":0,"gpu":"NVIDIA L4","started_at":"2026-12-17T18:23:56Z","ended_at":"2026-12-17T18:45:00Z"}""";
        var parsedDone = BehaviourRunAdoption.ReadColabRun(colabMeta, colabDone, hasCard: true);
        parsedDone.Should().NotBeNull();
        parsedDone!.Identity.Should().Be(new BehaviourRunAdoption.RunIdentity("audience_worm3", "crawl_patrol"));
        parsedDone.Subfolder.Should().Be("audience_worm3_crawl_patrol");
        parsedDone.Planned.Should().Be(2000);
        parsedDone.State.Should().Be(SessionStates.Finished);
        var colabFailed = """{"status":"finished","exit_code":1,"last_line":"Error: Could not allocate a Colab GPU."}""";
        BehaviourRunAdoption.ReadColabRun(colabMeta, colabFailed, hasCard: false)!.State.Should().Be(SessionStates.Failed);
        var colabRunning = """{"status":"running","gpu":"Tesla T4","last_line":"iter 400/2000"}""";
        BehaviourRunAdoption.ReadColabRun(colabMeta, colabRunning, hasCard: false)!.State.Should().Be(SessionStates.Running);
    }

    [Fact]
    public void TrainingServicesTests_Group03()
    {
        Step.Run("BuildCreateInstanceJson_GpuJob_UsesTheDeepLearningImageAndDriverMetadata", () => BuildCreateInstanceJson_GpuJob_UsesTheDeepLearningImageAndDriverMetadata());
        Step.Run("InstanceName_IsAValidComputeEngineName", () => InstanceName_IsAValidComputeEngineName());
        Step.Run("BehaviourPlan_BuildsTheSameScheduleOnBothTargets_AndContinueFetchesTheCheckpoint", () => BehaviourPlan_BuildsTheSameScheduleOnBothTargets_AndContinueFetchesTheCheckpoint());
        Step.Run("BehaviourPlan_StartAndContinueRules", () => BehaviourPlan_StartAndContinueRules());
        Step.Run("Candidate_RealSmokeRun_ConformsButIsNotPortable_AndReleaseShapedRunsMeetTheContract", () => Candidate_RealSmokeRun_ConformsButIsNotPortable_AndReleaseShapedRunsMeetTheContract());
        Step.Run("Progress_ReadsTheTrainLog_AndTimesTheRestAtThisSessionsPace", () => Progress_ReadsTheTrainLog_AndTimesTheRestAtThisSessionsPace());
        Step.Run("ExtendedMetrics_ExtractsAllEightMetrics_AndComputesRollingWindows", () => ExtendedMetrics_ExtractsAllEightMetrics_AndComputesRollingWindows());
    }

    // The progress grid: a continued run's log starts at iteration 501; the pace and the time left are this session's.
    private static void Progress_ReadsTheTrainLog_AndTimesTheRestAtThisSessionsPace()
    {
        var stand = new UniteBehaviourRecord { Id = "r1_stand", Title = "Stand (balance)", Creature = UniteBehaviourCatalog.R1, Skill = "stand" };
        var session = new UniteBehaviourSession
        {
            BehaviourId = "r1_stand",
            RunId = "r1_stand_b",
            Target = TrainingTargets.Cloud,
            Checkpoint = "gs://x/checkpoint.pt",
            StartedAt = new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.Zero),
        };
        const string log = "iter,env_steps,wall_s,mean_return,mean_ep_len_s,fall_rate,r_alive\n" +
                           "501,1282560,0.5,100.0,5.0,10.0,0.5\n" +
                           "1000,2560000,250.0,700.5,14.2,2.3,0.6\n" +
                           "1001,2562";

        var row = BehaviourProgress.Build(stand, session, log);

        row.Iteration.Should().Be(1000, "a half-written last line is skipped");
        row.EnvSteps.Should().Be(2_560_000);
        row.Percent.Should().Be(25.6);
        row.EpisodeSeconds.Should().Be(14.2);
        row.FallsPerMinute.Should().Be(2.3);
        row.EtaMinutes.Should().Be(Math.Round((3910 - 1000) * 250.0 / 500 / 60, 1), "500 iterations took 250 s in this session");

        BehaviourProgress.Build(stand, session with { State = SessionStates.Finished }, log).EtaMinutes.Should().BeNull();
        // the run's own --iters (a GPU run: 102) sets the percent, not the CPU default of 3910
        BehaviourProgress.PlannedIterations("python -u unite_train.py --backend warp --iters 102 --num-envs 4096").Should().Be(102);
        BehaviourProgress.PlannedIterations("no iters here").Should().BeNull();
        BehaviourProgress.Build(stand, session, null, "unite_train.py --iters 102").Iterations.Should().Be(102);
        BehaviourProgress.Build(stand, session, log, "unite_train.py --iters 102").Iterations.Should().Be(1000); // never below the iteration reached
        // the session's recorded --iters wins (a cloud run has no launch.txt: r1_walk_backstep_cloud ran 2500, not 3910)
        BehaviourProgress.Build(stand, session with { PlannedIterations = 2000 }, log, "unite_train.py --iters 102").Percent.Should().Be(50);
        // a finished run never shows under 100% (a fine-tune that ended at its own schedule, a pipeline's last chunk)
        BehaviourProgress.Build(stand, session with { State = SessionStates.Finished }, log).Percent.Should().Be(100);
        BehaviourProgress.Build(stand, session with { State = SessionStates.Finished }, null).Percent.Should().Be(100);
        var empty = BehaviourProgress.Build(stand, session, null);
        empty.Iteration.Should().BeNull();
        empty.Percent.Should().BeNull();
        BehaviourProgress.ReadLog("iter,env_steps\n").Should().BeNull("a header alone is no progress yet");
    }

    private static void ExtendedMetrics_ExtractsAllEightMetrics_AndComputesRollingWindows()
    {
        var crab = new UniteBehaviourRecord { Id = "crab_bob", Title = "Victory Bob", Creature = "armored_racing_crab", Skill = "bob_dance" };
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var session = new UniteBehaviourSession
        {
            BehaviourId = crab.Id,
            RunId = "crab_bob_r1",
            Target = TrainingTargets.Laptop,
            Checkpoint = "gs://x/checkpoint.pt",
            State = SessionStates.Finished,
            StartedAt = now.AddMinutes(-20),
            EndedAt = now.AddMinutes(-10),
            PlannedIterations = 500,
        };
        const string log =
            "iter,env_steps,wall_s,mean_return,mean_ep_len_s,fall_rate,r_alive,r_upright,r_action_l2,r_action_rate,r_task_bob,action_std\n" +
            "1,98304,3.5,80.0,0.48,0.0,0.6,0.5,-0.1,-0.15,0.3,0.75\n" +
            "500,49152000,600.0,3760.9,15.0,0.0,0.6,0.5,-0.67,-0.10,1.54,0.38\n";
        const string evalJson = """
            {
              "nominal": { "episodes": 20, "falls_per_min": 0.0, "lin_vel_err_mps": 0.02, "peak_torque_frac": 0.35, "joint_limit_hits_per_min": 0.0, "pass": true },
              "latency_max": { "episodes": 20, "falls_per_min": 0.6, "lin_vel_err_mps": 0.38, "peak_torque_frac": 0.68, "joint_limit_hits_per_min": 0.4, "pass": false }
            }
            """;

        var result = new BehaviourResultDto
        {
            BehaviourId = crab.Id,
            BehaviourTitle = crab.Title,
            Creature = crab.Creature,
            Skill = crab.Skill,
            FinishedAt = now.AddMinutes(-10),
            Result = new BehaviourCandidateDto { RunId = session.RunId, EnvSteps = 49_152_000, PolicySha256 = "abc" },
        };
        BehaviourResults.AddTraining(result, session, log);
        BehaviourResults.AddAccuracy(result, evalJson);

        result.Metrics.Should().NotBeNull();
        result.Metrics!.PeakTorquePct.Should().Be(68.0);
        result.Metrics.JointSlamsPerMin.Should().Be(0.4);
        result.Metrics.SmoothnessPct.Should().Be(80.0);
        result.Metrics.ActionStd.Should().Be(0.38);
        result.Metrics.ConfidencePct.Should().Be(62.0);
        result.Metrics.CurriculumPercent.Should().Be(100.0);
        result.Metrics.PracticeHours.Should().Be(273.1);
        result.Metrics.WallMinutes.Should().Be(10.0);
        result.Metrics.TopGain!.Label.Should().Be("Bob");
        result.Metrics.TopDrag!.Label.Should().Be("Motor effort");
        result.Metrics.WorstCornerKey.Should().Be("latency_max");
        result.Metrics.WorstCornerLabel.Should().Be("Delayed");
        result.Metrics.WorstCornerPassed.Should().BeFalse();

        // Mid-run curriculum ramp (35% of schedule -> halfway through mild_dr -> 25%)
        var mid = BehaviourProgress.Build(crab, session with { State = SessionStates.Running, EndedAt = null, PlannedIterations = 1000 },
            "iter,env_steps,wall_s,mean_return,mean_ep_len_s,fall_rate,r_action_rate,action_std\n1,100,1.0,10,1.0,1.0,-0.25,0.6\n350,350000,120.0,500,10.0,1.2,-0.1,0.4\n");
        mid.Metrics!.CurriculumPercent.Should().Be(25.0);
        mid.Metrics.CurriculumStage.Should().Be("Ramping (mild)");

        // 24h / 7d / All-time rollups across 3 runs at different ages
        var weekOld = new BehaviourResultDto
        {
            BehaviourId = "crab_walk",
            Creature = crab.Creature,
            FinishedAt = now.AddDays(-3),
            EpisodeSeconds = 12.0,
            FallsPerMinute = 1.0,
            FinalReturn = 1500.0,
            Result = new BehaviourCandidateDto { RunId = "r_week", EnvSteps = 18_000_000 },
            Metrics = new TrainingMetricDetailsDto { PeakTorquePct = 52.0, JointSlamsPerMin = 0.0, SmoothnessPct = 90.0, ConfidencePct = 70.0, CurriculumPercent = 100.0, PracticeHours = 100.0, WorstCornerLabel = "5° slope" },
        };
        var monthOld = new BehaviourResultDto
        {
            BehaviourId = "crab_stand",
            Creature = crab.Creature,
            FinishedAt = now.AddDays(-20),
            EpisodeSeconds = 15.0,
            FallsPerMinute = 0.0,
            FinalReturn = 2000.0,
            Result = new BehaviourCandidateDto { RunId = "r_old", EnvSteps = 36_000_000 },
            Metrics = new TrainingMetricDetailsDto { PeakTorquePct = 40.0, JointSlamsPerMin = 0.0, SmoothnessPct = 94.0, ConfidencePct = 85.0, CurriculumPercent = 100.0, PracticeHours = 200.0, WorstCornerLabel = "5° slope" },
        };

        var rollup = TrainingMetricsRollup.Build([result, weekOld, monthOld], null, now, crab.Creature);
        rollup.Day1.RunCount.Should().Be(1);
        rollup.Day1.PeakTorquePct.Should().Be(68.0);
        rollup.Day1.TotalPracticeHours.Should().Be(273.1);
        rollup.Days7.RunCount.Should().Be(2);
        rollup.Days7.PeakTorquePct.Should().Be(60.0);
        rollup.Days7.TotalPracticeHours.Should().Be(373.1);
        rollup.AllTime.RunCount.Should().Be(3);
        rollup.AllTime.TotalPracticeHours.Should().Be(573.1);
        rollup.AllTime.WorstCornerLabel.Should().Be("5° slope");

        // Chronological improvement series: every graph is oriented so UP always means improvement
        rollup.AllTimeSeries.RunCount.Should().Be(3);
        rollup.AllTimeSeries.StayUp.Select(p => p.Value).Should().Equal(15.0, 12.0, 15.0);
        // Stability: 0 falls/min -> 100%, 1 fall/min -> 91.7%, 0 falls/min -> 100%
        rollup.AllTimeSeries.Stability[0].Value.Should().BeGreaterThan(rollup.AllTimeSeries.Stability[1].Value);
        // Motor headroom: lower peak torque (40%) -> higher graph value (60%) than higher torque (68% -> 32%)
        rollup.AllTimeSeries.MotorHeadroom.Select(p => p.Value).Should().Equal(60.0, 48.0, 32.0);
        // Joint safety: 0 slams -> 100%, 0.4 slams -> 96%
        rollup.AllTimeSeries.JointSafety.Select(p => p.Value).Should().Equal(100.0, 100.0, 96.0);
        // Cumulative practice hours climbs chronologically: 200 -> 300 -> 573.1
        rollup.AllTimeSeries.CumulativePracticeHours.Select(p => p.Value).Should().Equal(200.0, 300.0, 573.1);
    }

    [Fact]
    public async Task UniteBehaviourStore_RefusesAzurite_AndDefaultsToCloudTableStorage()
    {
        TableClientProvider.IsLocalEmulator("UseDevelopmentStorage=true").Should().BeTrue();
        TableClientProvider.IsLocalEmulator("http://127.0.0.1:10002/devstoreaccount1").Should().BeTrue();
        TableClientProvider.IsLocalEmulator("http://localhost:10002/devstoreaccount1").Should().BeTrue();
        TableClientProvider.IsLocalEmulator("https://stpopunkoutersoftware2.table.core.windows.net").Should().BeFalse();

        // Even when Development sets AzureTableStorage:ConnectionString=UseDevelopmentStorage=true,
        // UniteBehaviourStore resolves the shared cloud endpoint so all laptops access the same table.
        var devConfig = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureTableStorage:ConnectionString"] = "UseDevelopmentStorage=true",
                ["AzureTableStorage:Endpoint"] = "",
            })
            .Build();
        UniteBehaviourStore.ResolveCloudEndpoint(devConfig)
            .Should().Be("https://stpopunkoutersoftware2.table.core.windows.net");

        // An explicit local emulator override is refused (never connects to Azurite).
        var badConfig = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UniteBehaviours:Endpoint"] = "http://127.0.0.1:10002/devstoreaccount1",
            })
            .Build();
        using var store = new UniteBehaviourStore(Microsoft.Extensions.Logging.Abstractions.NullLogger<UniteBehaviourStore>.Instance, badConfig);
        (await store.ListAsync()).Should().BeNull("Azurite must be refused for UNITE training storage");
    }

    /// <summary>
    /// The trainer's skill catalog (unite/tasks/catalog.json, embedded): which body types
    /// each skill fits; a behaviour described as something new Needs code and cannot start until its plug-in exists.
    /// </summary>
    [Fact]
    public void BehaviourSkills_catalog_fit_and_needs_code()
    {
        BehaviourSkills.Catalog.Select(s => s.Id).Should().Contain(["stand", "walk", "hold_centre", "footwork", "crawl", "arm_wave"])
            .And.OnlyHaveUniqueItems();
        BehaviourSkills.Catalog.Should().OnlyContain(s => BehaviourIds.IsValid(s.Id) && s.BodyTypes.Count > 0 && s.Label.Length > 0);

        BehaviourSkills.Fits("walk", "quadruped").Should().BeTrue();
        BehaviourSkills.Fits("footwork", "quadruped").Should().BeFalse();
        BehaviourSkills.Fits("walk", null).Should().BeTrue("an unknown body type is not held against a skill");

        BehaviourSkills.NewSkillId("Juggle 3 balls!").Should().Be("juggle_3_balls");
        BehaviourSkills.NewSkillId("Stand", "unitree_r1_a5").Should().Be("unitree_r1_a5_stand", "a new behaviour never takes a built-in skill");
        BehaviourSkills.NewSkillId("Kneel", "grandma", [new UniteSkillDto { Id = "kneel" }, new UniteSkillDto { Id = "grandma_kneel" }])
            .Should().Be("grandma_kneel_2", "nor another behaviour's generated one");

        BehaviourSkills.NeedsCode("walk").Should().BeFalse();
        BehaviourSkills.NeedsCode("juggle_3_balls").Should().BeTrue();
        TrainingSchedule.GpuSupports("juggle_3_balls").Should().BeTrue("only a plug-in that exists is CPU-only");

        var cloud = new BehaviourTrainRequest { Target = TrainingTargets.Cloud };
        var juggle = new UniteBehaviourRecord { Id = "r1_juggle", Title = "Juggle", Creature = UniteBehaviourCatalog.R1, Skill = "juggle_3_balls" };
        BehaviourTrainingPlan.StartProblem(juggle, [], cloud).Should().Contain("needs code");
        BehaviourTrainingPlan.StartProblem(juggle with { Skill = "footwork" }, [], cloud, "humanoid").Should().BeNull();
        BehaviourTrainingPlan.StartProblem(juggle with { Skill = "footwork" }, [], cloud, "worm").Should().Contain("not a skill for a worm");

        var projected = UniteBehaviourCatalog.Project([juggle, juggle with { Id = "r1_walk2", Skill = "walk" }], []);
        projected.Single(b => b.Id == "r1_juggle").NeedsCode.Should().BeTrue();
        projected.Single(b => b.Id == "r1_walk2").NeedsCode.Should().BeFalse();

        // AI-generated dynamic skill: validated, merges into BehaviourSkills, unblocks StartProblem, forces CPU, and injects --skill-spec.
        var rawJson = """
            ```json
            {
              "label": "juggle in place",
              "base": "stand",
              "body_types": ["humanoid"],
              "words": ["juggle"],
              "command": { "vx": [0.0, 0.0], "still_prob": 1.0 },
              "code": "import math\n\ndef reward(env):\n    return {'rhythm': math.exp(-0.1)}\n"
            }
            ```
            """;
        var (gen, err) = SkillPluginValidator.ParseAndValidate(
            rawJson, "juggle_3_balls", "Juggle", "humanoid", "juggle three balls", "gpt-5.4-nano", DateTimeOffset.UtcNow);
        err.Should().BeNull();
        gen.Should().NotBeNull();
        gen!.CodeSha256.Should().HaveLength(64);
        var dyn = new[] { gen.ToSkillDto() };

        BehaviourSkills.NeedsCode("juggle_3_balls", dyn).Should().BeFalse();
        BehaviourSkills.IsPlugin("juggle_3_balls", dyn).Should().BeTrue();
        TrainingSchedule.GpuSupports("juggle_3_balls", dyn).Should().BeFalse("AI-generated plug-ins run on CPU");
        BehaviourTrainingPlan.StartProblem(juggle, [], cloud, "humanoid", dyn).Should().BeNull();
        BehaviourTrainingPlan.StartProblem(juggle, [], cloud, "worm", dyn).Should().Contain("not a skill for a worm");

        var dynProjected = UniteBehaviourCatalog.Project([juggle], [], dyn).Single();
        dynProjected.NeedsCode.Should().BeFalse();
        dynProjected.IsGeneratedSkill.Should().BeTrue();

        var cloudJob = BehaviourTrainingPlan.CloudJob(juggle, null, 2.0, generatedSkill: gen);
        cloudJob.Command.Should().Contain("--skill-spec ../cloud_runs/{run_id}_skill/skill.json").And.Contain("base64 -d");
        var laptopCmd = BehaviourTrainingPlan.LaptopCommand(juggle, "r1_juggle_run", null, skillSpecPath: "../behaviour_runs/r1_juggle_run/skill_spec.json");
        laptopCmd.Should().Contain("--skill-spec '../behaviour_runs/r1_juggle_run/skill_spec.json'");

        // Safety gate rejects dangerous imports / calls / dunders.
        SkillPluginValidator.ValidateCode("import os\ndef reward(env):\n    return {'x': 1.0}\n").Should().Contain("os");
        SkillPluginValidator.ValidateCode("def reward(env):\n    return {'x': eval('1')}\n").Should().Contain("eval");
        SkillPluginValidator.ValidateCode("def reward(env):\n    return {'x': env.__class__}\n").Should().Contain("Dunder");
        SkillPluginValidator.ValidateCode("def other(env):\n    return {'x': 1.0}\n").Should().Contain("def reward");
    }

    [Fact]
    public void HardenExtraTime_Schedule_Catalog_Store_And_TrainerArgs()
    {
        // IsPostureSkill distinguishes posture (stand/supine) from standing/locomotion/custom skills.
        TrainingSchedule.IsPostureSkill("air_step").Should().BeTrue();
        TrainingSchedule.IsPostureSkill("supine_leg_cycle").Should().BeTrue();
        TrainingSchedule.IsPostureSkill("arm_wave").Should().BeTrue();
        TrainingSchedule.IsPostureSkill("walk").Should().BeFalse();
        TrainingSchedule.IsPostureSkill("stand").Should().BeFalse();
        TrainingSchedule.IsPostureSkill("hold_centre").Should().BeFalse();
        TrainingSchedule.IsPostureSkill("custom_spider_walk").Should().BeFalse();

        // ResolveLocalRate prefers matching creature runs median, then fastest place median, else null.
        var speed = new GlobalSpeedDto
        {
            Places =
            [
                new() { Name = "laptop", Backend = "warp", Kind = "laptop", MedianStepsPerS = 68_000 },
                new() { Name = "cloud", Backend = "cpu", Kind = "cloud", MedianStepsPerS = 5_000 },
                new() { Name = "pc", Backend = "cpu", Kind = "pc", MedianStepsPerS = 3_200 },
            ],
            Runs =
            [
                new() { Place = "laptop", Backend = "warp", Creature = "audience_spider8", StepsPerS = 50_000 },
                new() { Place = "laptop", Backend = "warp", Creature = "audience_spider8", StepsPerS = 60_000 },
                new() { Place = "laptop", Backend = "warp", Creature = "audience_spider8", StepsPerS = 70_000 },
            ],
        };
        var (spiderRate, spiderSrc) = TrainingSchedule.ResolveLocalRate(speed, "audience_spider8", gpu: true);
        spiderRate.Should().Be(60_000);
        spiderSrc.Should().Be("recorded audience_spider8 speed");

        var (otherGpuRate, otherGpuSrc) = TrainingSchedule.ResolveLocalRate(speed, "other_bot", gpu: true);
        otherGpuRate.Should().Be(68_000);
        otherGpuSrc.Should().Be("laptop median");

        var (cpuRate, cpuSrc) = TrainingSchedule.ResolveLocalRate(speed, "other_bot", gpu: false);
        cpuRate.Should().Be(3_200);
        cpuSrc.Should().Be("pc median");

        TrainingSchedule.ResolveLocalRate(null, "audience_spider8", gpu: true).Should().Be((null, null));

        // Round-trip through Catalog (Create / Edit / Project) and Table Storage mapping (ToEntity / FromEntity).
        var now = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var req = new UniteBehaviourEditRequest
        {
            Id = "spider_walk_hard",
            Creature = "audience_spider8",
            Skill = "walk",
            Title = "Walk",
            Requirements = "Walk forward without falling",
            MinTrainingHours = 4.0,
        };
        req.HardenExtraTime.Should().BeTrue("new requests default to hardening extra hours");

        var created = UniteBehaviourCatalog.Create(req, now);
        created.HardenExtraTime.Should().BeTrue();
        UniteBehaviourCatalog.Project([created], []).Single().HardenExtraTime.Should().BeTrue();

        var entityTrue = UniteBehaviourStore.ToEntity(created);
        UniteBehaviourStore.FromEntity(entityTrue)!.HardenExtraTime.Should().BeTrue();

        req.HardenExtraTime = false;
        var (edited, editProblem) = UniteBehaviourCatalog.Edit(created, req, now.AddMinutes(1));
        editProblem.Should().BeNull();
        edited!.HardenExtraTime.Should().BeFalse();
        var entityFalse = UniteBehaviourStore.ToEntity(edited);
        UniteBehaviourStore.FromEntity(entityFalse)!.HardenExtraTime.Should().BeFalse();

        entityFalse.Remove("HardenExtraTime");
        UniteBehaviourStore.FromEntity(entityFalse)!.HardenExtraTime.Should().BeFalse("missing column defaults to false");

        // TrainerArgs / LaptopCommand / CloudJob emit --harden --harden-after only when enabled, scaled, non-quick, non-posture.
        var hardenWalk = created with { MinTrainingHours = 4.0, HardenExtraTime = true };
        var gpuArgs = BehaviourTrainingPlan.TrainerArgs(hardenWalk, "../out", null, gpu: true, stepsPerSecond: 60_000);
        gpuArgs.Should().Contain("--harden --harden-after 1200");
        BehaviourTrainingPlan.LaptopCommand(hardenWalk, "run1", null, gpu: true, stepsPerSecond: 60_000)
            .Should().Contain("--harden --harden-after 1200");

        var cloudJob = BehaviourTrainingPlan.CloudJob(hardenWalk with { MinTrainingHours = 6.0 }, null, 6.0, stepsPerSecond: 2_000);
        cloudJob.Command.Should().Contain("--harden --harden-after 3910");

        BehaviourTrainingPlan.TrainerArgs(hardenWalk with { HardenExtraTime = false }, "../out", null, gpu: true, stepsPerSecond: 60_000)
            .Should().NotContain("--harden");
        BehaviourTrainingPlan.TrainerArgs(hardenWalk with { MinTrainingHours = null }, "../out", null, gpu: true, stepsPerSecond: 60_000)
            .Should().NotContain("--harden");
        BehaviourTrainingPlan.TrainerArgs(hardenWalk, "../out", null, quick: true, gpu: true, stepsPerSecond: 60_000)
            .Should().NotContain("--harden");
        BehaviourTrainingPlan.TrainerArgs(hardenWalk with { Skill = "air_step" }, "../out", null, gpu: true, stepsPerSecond: 60_000)
            .Should().NotContain("--harden");
    }

    [Fact]
    public void CandidateEvaluator_ReadsBonusCorners_WithoutBlockingContract()
    {
        var session = new UniteBehaviourSession
        {
            BehaviourId = "spider_walk",
            RunId = "spider_walk_r1",
            Target = TrainingTargets.Laptop,
            State = SessionStates.Finished,
            StartedAt = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero),
            Checkpoint = "gs://x/checkpoint.pt",
        };
        var contract = new CandidateEvaluator.ContractFacts("abcd1234", 107, 24, 6, 4);
        var sidecar = """
            {
              "policy_sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
              "creature": "audience_spider8",
              "interface_sha256": "abcd1234",
              "n_obs": 107,
              "n_action": 24,
              "opset": 17,
              "mujoco": "4.1.0",
              "status": "conforming",
              "scope": "portable",
              "ready": true,
              "portable": true,
              "tier": "release",
              "envelope_version": 6,
              "training_card": "policy.training.json"
            }
            """;
        string Card(bool tipKnockPass) => $$"""
            {
              "tier": "release",
              "trainer": { "env_steps": 12000000, "ort_vs_torch_max_abs_diff": 1e-7 },
              "eval": {
                "bonus_corners": {
                  "shove_hard": { "episodes": 20, "pass": true },
                  "shove_rapid": { "episodes": 20, "pass": true },
                  "tip_knock": { "episodes": 20, "pass": {{(tipKnockPass ? "true" : "false")}} },
                  "slip_shove": { "episodes": 20, "pass": false },
                  "rough_slope_shove": { "episodes": 20, "pass": false }
                }
              }
            }
            """;
        var evalJson = """
            {
              "nominal": { "episodes": 20, "pass": true },
              "friction_lo": { "episodes": 20, "pass": true },
              "push": { "episodes": 20, "pass": true },
              "slope": { "episodes": 20, "pass": true },
              "rough": { "episodes": 20, "pass": true }
            }
            """;

        var cand = CandidateEvaluator.Evaluate(session, session.StartedAt, sidecar, Card(tipKnockPass: false), evalJson, contract, "audience_spider8")!;
        cand.MeetsContract.Should().BeTrue("failing bonus checks must never block required 5/5 contract pass");
        cand.Checks.Single(c => c.Id == "U8").State.Should().Be(ContractChecks.Pass);
        cand.BonusCorners.Should().HaveCount(5);
        cand.BonusCorners["shove_hard"].Should().BeTrue();
        cand.BonusCorners["tip_knock"].Should().BeFalse();

        var candImproved = CandidateEvaluator.Evaluate(session, session.StartedAt, sidecar, Card(tipKnockPass: true), evalJson, contract, "audience_spider8")!;
        CandidateEvaluator.SameVerdict(cand, candImproved).Should().BeFalse("bonus corner flips must be detected");
        CandidateEvaluator.SameVerdict(cand, cand).Should().BeTrue();
    }

    [Fact]
    public void BehaviourInheritance_ResolvesMultiHopChain_RespectsParentOverride_AndHardensStandBase()
    {
        // Canonical inheritance chains: Stand -> Walk -> Run/Walk Slow/Footwork; Stand -> Hold Centre/Slap Strike; Get Up -> scratch.
        BehaviourTrainingPlan.ResolveInheritanceChain("stand").Should().BeEmpty();
        BehaviourTrainingPlan.ResolveInheritanceChain("get_up").Should().BeEmpty();
        BehaviourTrainingPlan.ResolveInheritanceChain("getup").Should().BeEmpty();
        BehaviourTrainingPlan.IsScratchOnlySkill("getup").Should().BeTrue();
        BehaviourTrainingPlan.ResolveInheritanceChain("walk").Should().Equal("stand");
        BehaviourTrainingPlan.ResolveInheritanceChain("hold_centre").Should().Equal("stand");
        BehaviourTrainingPlan.ResolveInheritanceChain("slap_strike").Should().Equal("stand");
        BehaviourTrainingPlan.ResolveInheritanceChain("run").Should().Equal("stand", "walk");
        BehaviourTrainingPlan.ResolveInheritanceChain("walk_slow").Should().Equal("stand", "walk");
        BehaviourTrainingPlan.ResolveInheritanceChain("footwork").Should().Equal("stand", "walk");

        // Explicit ParentSkill override: "none" forces scratch; explicit parent builds its chain cleanly.
        BehaviourTrainingPlan.ResolveInheritanceChain("run", explicitParent: "none").Should().BeEmpty();
        BehaviourTrainingPlan.ResolveInheritanceChain("custom_wave", explicitParent: "stand").Should().Equal("stand");
        BehaviourTrainingPlan.ResolveInheritanceChain("custom_sprint", explicitParent: "walk").Should().Equal("stand", "walk");

        // ParentSkill round-trips through Table Storage mapping and EditRequest validation.
        var stand = new UniteBehaviourRecord { Id = "r1_stand", Title = "Stand", Creature = UniteBehaviourCatalog.R1, Skill = "stand" };
        var wave = stand with { Id = "r1_wave", Title = "Wave Hand", Skill = "wave_hand", ParentSkill = "stand" };
        UniteBehaviourStore.FromEntity(UniteBehaviourStore.ToEntity(wave))!.ParentSkill.Should().Be("stand");

        var validator = new UniteBehaviourEditRequestValidator();
        validator.Validate(new UniteBehaviourEditRequest
        {
            Id = "r1_wave", Creature = UniteBehaviourCatalog.R1, Skill = "wave_hand",
            Title = "Wave Hand", Requirements = "Wave right hand while balancing", ParentSkill = "stand",
        }).IsValid.Should().BeTrue();
        validator.Validate(new UniteBehaviourEditRequest
        {
            Id = "r1_wave", Creature = UniteBehaviourCatalog.R1, Skill = "wave_hand",
            Title = "Wave Hand", Requirements = "Wave right hand while balancing", ParentSkill = "none",
        }).IsValid.Should().BeTrue();
        validator.Validate(new UniteBehaviourEditRequest
        {
            Id = "r1_wave", Creature = UniteBehaviourCatalog.R1, Skill = "wave_hand",
            Title = "Wave Hand", Requirements = "Wave right hand while balancing", ParentSkill = "BAD/ID!",
        }).IsValid.Should().BeFalse();

        // Seed selection follows inheritance chain priority (direct parent > grandparent) and honors ParentSkill = "none".
        var walk = stand with { Id = "r1_walk", Title = "Walk", Skill = "walk" };
        var run = stand with { Id = "r1_run", Title = "Run", Skill = "run" };
        var runScratch = run with { ParentSkill = "none" };
        BehaviourCandidateDto Cand(string runId, int held) => new()
        {
            RunId = runId,
            Target = TrainingTargets.Laptop,
            ProducedAt = new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero),
            Corners = Enumerable.Range(0, 10).ToDictionary(i => $"c{i}", i => i < held),
            ContractMajor = 4,
            CurrentContractMajor = 4,
        };
        var standAndWalk = new List<BehaviourTrainingPlan.SeedBrain>
        {
            new(stand, Cand("r1_stand_v1", 10), null),
            new(walk, Cand("r1_walk_v1", 9), null),
        };
        BehaviourTrainingPlan.Seed(run, TrainingTargets.Laptop, null, standAndWalk, "gs://b")!.Skill
            .Should().Be("walk", "direct parent Walk beats grandparent Stand even with 1 fewer corner");
        BehaviourTrainingPlan.Seed(run, TrainingTargets.Laptop, null, [standAndWalk[0]], "gs://b")!.Skill
            .Should().Be("stand", "falls back to grandparent Stand when Walk is not trained yet");
        BehaviourTrainingPlan.Seed(runScratch, TrainingTargets.Laptop, null, standAndWalk, "gs://b")
            .Should().BeNull("explicit ParentSkill='none' prevents cross-skill warm-starting");

        // Stand base runs automatically enable disturbance hardening (--harden) on full schedules.
        var standArgs = BehaviourTrainingPlan.TrainerArgs(stand, "../out", continueFrom: null, quick: false, gpu: false);
        standArgs.Should().Contain("--harden --harden-after ");
        var quickStandArgs = BehaviourTrainingPlan.TrainerArgs(stand, "../out", continueFrom: null, quick: true, gpu: true);
        quickStandArgs.Should().NotContain("--harden");
    }
}
