using System.Text.Json;
using System.Text.Json.Serialization;

namespace PoPunkouterSoftware.Shared;

// ─── Station readings ───────────────────────────────────────────────────────

public sealed class GlobalReadinessFileDto
{
    public Dictionary<string, GlobalReadinessEntryDto> Apps { get; set; } = [];
}

public sealed class GlobalReadinessEntryDto
{
    public string? Stage { get; set; }
    public string? Notes { get; set; }
    public Dictionary<string, bool> Checklist { get; set; } = [];
}

public sealed class GlobalTrainJobsFileDto
{
    public List<GlobalTrainJobDto> Jobs { get; set; } = [];
}

public sealed class GlobalTrainJobDto
{
    public string? Id { get; set; }
    public string? Repo { get; set; }
    public string? Label { get; set; }
    public string? Cwd { get; set; }
    public string? Device { get; set; }
    public bool SelfLimiting { get; set; }
    public List<string> Requires { get; set; } = [];
    public string? BehaviorId { get; set; }
    public string? Command { get; set; }
    public double? DefaultHours { get; set; }
    public string? Source { get; set; }
    public string? After { get; set; }
    public string? StopFile { get; set; }

    /// <summary>
    /// True when the job trains the UNITE way: a UNITE creature, the shared 131/28 interface and the
    /// real-Earth envelope, so the brain it makes can become portable (usable in every app without
    /// retraining). False marks a legacy-format job whose brains only its own app can use.
    /// </summary>
    public bool Unite { get; set; }

    /// <summary>
    /// The <see cref="Requires"/> paths that were absent on the owner's PC at the last crawl.
    /// Null when the crawl has not checked this job (no <c>queue.json</c> yet).
    /// </summary>
    public List<string>? Missing { get; set; }
}

/// <summary>
/// <c>/api/global/queue</c>: the training jobs from <c>config/train_jobs.json</c>, each with
/// the crawl's verdict on whether it could start (<c>queue.json</c>), plus whether this host
/// can run local training directly and whether Google Cloud training is configured.
/// </summary>
public sealed class GlobalQueueDto
{
    public DateTimeOffset? Generated { get; set; }
    public List<GlobalTrainJobDto> Jobs { get; set; } = [];

    /// <summary>The jobs <c>scripts/gcp/cloud_jobs.json</c> can run on a Google Cloud Spot VM (CPU or GPU).</summary>
    public List<GlobalCloudJobDto> CloudJobs { get; set; } = [];

    /// <summary>Project, bucket and the CPU/GPU VM profiles from <c>cloud_jobs.json</c> <c>defaults</c>.</summary>
    public GlobalCloudSettingsDto? CloudSettings { get; set; }

    /// <summary>The RL triage list (<c>config/behaviors.json</c>), most urgent first.</summary>
    public List<GlobalBehaviorDto> Behaviors { get; set; } = [];
}

public sealed class GlobalBehaviorDto
{
    public string Id { get; set; } = "";
    public string Repo { get; set; } = "";
    public string Behavior { get; set; } = "";
    public int Importance { get; set; }
    public int Quality { get; set; }

    /// <summary>importance × (100 − quality) / 10, rounded (the old GPU queue's ranking).</summary>
    public int Urgency { get; set; }
    public string? EstTime { get; set; }
    public bool QuickWin { get; set; }
    public string? GameRole { get; set; }
    public string? CurrentState { get; set; }
    public string? NextAction { get; set; }
}

public sealed class GlobalCloudJobDto
{
    public string Id { get; set; } = "";
    public string? Label { get; set; }
    public string? Repo { get; set; }
    public string? Source { get; set; }

    /// <summary><c>cpu</c> or <c>gpu</c>: which VM profile in <see cref="GlobalCloudSettingsDto.Profiles"/> runs it.</summary>
    public string Device { get; set; } = "gpu";

    /// <summary><c>Repo/path</c> entries cloned beside the main repo (e.g. <c>PoPunkouterSoftware/docs/unite</c>).</summary>
    public List<string> ExtraRepos { get; set; } = [];
    public string? Cwd { get; set; }
    public string? Setup { get; set; }
    public string? Command { get; set; }
    public double? Hours { get; set; }
    public int? TimeoutGraceMinutes { get; set; }
    public bool SelfLimiting { get; set; }
    public string? StopFile { get; set; }
    public List<string> Artifacts { get; set; } = [];
}

/// <summary>The <c>defaults</c> block of <c>scripts/gcp/cloud_jobs.json</c>.</summary>
public sealed class GlobalCloudSettingsDto
{
    public string? Project { get; set; }
    public string? Bucket { get; set; }
    public string? BucketLocation { get; set; }

    /// <summary>False while the project has no GPU quota: GPU jobs are listed but do not launch.</summary>
    public bool GpuEnabled { get; set; }
    public string? GpuNote { get; set; }
    public double? MaxRunDurationHours { get; set; }

    /// <summary>VM profiles keyed by device (<c>cpu</c>, <c>gpu</c>).</summary>
    public Dictionary<string, GlobalCloudProfileDto> Profiles { get; set; } = [];
}

/// <summary>One VM profile: the machine types and zones to try in order, and the boot image.</summary>
public sealed class GlobalCloudProfileDto
{
    public string? Instance { get; set; }
    public List<string> MachineTypes { get; set; } = [];
    public List<string> Zones { get; set; } = [];
    public List<string> ImageFamilies { get; set; } = [];
    public string? ImageProject { get; set; }
    public string? BootDiskSize { get; set; }
    public double? ApproxUsdPerHour { get; set; }
}

/// <summary>Result of a local or cloud training action.</summary>
public sealed class TrainActionResponse
{
    public bool Ok { get; set; }
    public string Output { get; set; } = "";
    public string? RunId { get; set; }
    public string? Mode { get; set; }

    /// <summary>Mark Complete: the name of the brain it put in the shared brain store.</summary>
    public string? BrainName { get; set; }

    /// <summary>Mark Complete: true when that brain was also copied into The Playground.</summary>
    public bool InPlayground { get; set; }
}

public sealed class GlobalRlRepoFactDto
{
    public GlobalBenchmarkDto? Benchmark { get; set; }
    public int OnnxTotalFound { get; set; }
    public int OnnxShippedCount { get; set; }
    public int MjcfCount { get; set; }
    public List<string> YamlConfigs { get; set; } = [];
    public List<string> RewardConfigs { get; set; } = [];
    public List<GlobalMediaItemDto> Visuals { get; set; } = [];
}

public sealed class GlobalBenchmarkDto
{
    public DateTimeOffset? When { get; set; }
    public bool Ok { get; set; }
    public string? MachineGpu { get; set; }
    public string? Trainer { get; set; }
    public string? Script { get; set; }
    public int? NumEnvs { get; set; }
    public int? Horizon { get; set; }
    public List<int> Net { get; set; } = [];
    public double? StepTimeMs { get; set; }
    public double? EnvStepsPerS { get; set; }
    /// <summary>python/torch/mujoco/... values, which the crawler writes as strings or numbers.</summary>
    public Dictionary<string, System.Text.Json.JsonElement> Versions { get; set; } = [];
    public int? TotalBenchmarkRuns { get; set; }
}

public sealed class GlobalRlTimelineEntryDto
{
    public string? Timestamp { get; set; }
    public int TotalShippedOnnx { get; set; }
    public int TotalAllOnnx { get; set; }

    [JsonPropertyName("updated_7d_onnx")]
    public int Updated7dOnnx { get; set; }
    public int PeakSps { get; set; }
    public int AvgSps { get; set; }
    public int EstTotalHours { get; set; }
    public double EstTotalStepsB { get; set; }
    public Dictionary<string, int> PerRepoOnnx { get; set; } = [];
    public Dictionary<string, int> PerRepoSps { get; set; } = [];
}

