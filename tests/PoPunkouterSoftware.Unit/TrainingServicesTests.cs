using System.Text.Json;
using FluentAssertions;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;
using Xunit;

namespace PoPunkouterSoftware.Unit;

public sealed class TrainingServicesTests
{
    private static readonly GlobalTrainJobDto SampleLocalJob = new()
    {
        Id = "bball_queue",
        Repo = "PoBasketball",
        Cwd = "PoBasketball/sim",
        Command = "uv run python -m streetball.queue --hours {hours}",
        SelfLimiting = true,
        Device = "gpu",
        DefaultHours = 6,
        Requires = ["PoBasketball/sim/.venv"],
    };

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

    private static void BuildQueuePayload_UsesCatalogCommandAndClampsHours()
    {
        var req = new LocalTrainRequest
        {
            Name = "my queue!!",
            CoolTemp = 120,
            GapMin = 10,
            Jobs = [new LocalHelperQueueItem { Id = "bball_queue", Hours = 99 }],
        };

        var (json, summary, error) = TrainingPayloadBuilder.BuildLocalQueuePayload(req, [SampleLocalJob]);

        error.Should().BeNull();
        summary.Should().Be("1 job(s), 24 h");
        using var doc = JsonDocument.Parse(json!);
        doc.RootElement.GetProperty("name").GetString().Should().Be("my_queue__");
        doc.RootElement.GetProperty("cool_temp").GetInt32().Should().Be(95);
        var job = doc.RootElement.GetProperty("jobs")[0];
        job.GetProperty("command").GetString().Should().Be(SampleLocalJob.Command);
        job.GetProperty("hours").GetDouble().Should().Be(24.0);
    }

    private static void BuildQueuePayload_RejectsUnknownJobId()
    {
        var req = new LocalTrainRequest
        {
            Jobs = [new LocalHelperQueueItem { Id = "evil_injected_job", Hours = 1 }],
        };

        var (json, _, error) = TrainingPayloadBuilder.BuildLocalQueuePayload(req, [SampleLocalJob]);

        json.Should().BeNull();
        error.Should().Contain("evil_injected_job");
    }

    private static readonly GlobalCloudJobDto SampleCpuJob = new()
    {
        Id = "boxunreal_stand_cpu",
        Repo = "PoBoxUnreal",
        Source = "PoBoxUnreal",
        ExtraRepos = ["PoPunkouterSoftware/docs/unite"],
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

    [Fact]
    public void TrainingServicesTests_Group01()
    {
        BuildQueuePayload_UsesCatalogCommandAndClampsHours();
        BuildQueuePayload_RejectsUnknownJobId();
        BuildStartupScript_GpuJob_WaitsForTheDriverAndClonesWithoutAToken();
    }

    [Fact]
    public void TrainingServicesTests_Group02()
    {
        BuildStartupScript_CpuJob_ClonesTheExtraRepoAndFillsPlaceholders();
        ExpandCommand_ReplacesEveryPlaceholder();
        BuildCreateInstanceJson_CpuJob_IsASpotVmThatDeletesItselfWithoutGpu();
    }

    [Fact]
    public void TrainingServicesTests_Group03()
    {
        BuildCreateInstanceJson_GpuJob_UsesTheDeepLearningImageAndDriverMetadata();
        InstanceName_IsAValidComputeEngineName();
    }

}
