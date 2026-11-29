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

    [Fact]
    public void BuildQueuePayload_UsesCatalogCommandAndClampsHours()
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

    [Fact]
    public void BuildQueuePayload_RejectsUnknownJobId()
    {
        var req = new LocalTrainRequest
        {
            Jobs = [new LocalHelperQueueItem { Id = "evil_injected_job", Hours = 1 }],
        };

        var (json, _, error) = TrainingPayloadBuilder.BuildLocalQueuePayload(req, [SampleLocalJob]);

        json.Should().BeNull();
        error.Should().Contain("evil_injected_job");
    }

    [Fact]
    public void BuildStartupScript_SubstitutesHoursAndRedactsTokenOnDryRun()
    {
        var script = TrainingPayloadBuilder.BuildGcpStartupScript(
            SampleCloudJob,
            "bball_queue_20261129_120000",
            hours: 4.5,
            bucketUri: "gs://demo-po-rl-runs/jobs/bball_queue_20261129_120000",
            githubToken: "ghp_super_secret_token",
            redactToken: true);

        script.Should().Contain("streetball.queue --hours 4.5");
        script.Should().Contain("sim/runs docs");
        script.Should().Contain("sudo shutdown -h +1");
        script.Should().NotContain("ghp_super_secret_token");
    }

    [Fact]
    public void BuildCreateInstanceJson_ConfiguresSpotL4WithMaxDuration()
    {
        var json = TrainingPayloadBuilder.BuildCreateInstanceJson(
            "us-east4-a",
            "po-rl-runner",
            "#!/usr/bin/env bash\necho hi",
            maxRunDurationSeconds: 25200);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        root.GetProperty("machineType").GetString().Should().EndWith("/g2-standard-8");
        root.GetProperty("scheduling").GetProperty("provisioningModel").GetString().Should().Be("SPOT");
        root.GetProperty("scheduling").GetProperty("instanceTerminationAction").GetString().Should().Be("STOP");
        root.GetProperty("scheduling").GetProperty("maxRunDuration").GetProperty("seconds").GetString().Should().Be("25200");
        root.GetProperty("guestAccelerators")[0].GetProperty("acceleratorType").GetString().Should().EndWith("/nvidia-l4");
    }
}
