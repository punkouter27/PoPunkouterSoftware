using System.Text.Json;
using System.Text.Json.Serialization;

namespace PoPunkouterSoftware.Shared;

// ─── Station readings ───────────────────────────────────────────────────────

public sealed class GlobalLessonsFileDto
{
    public int Count { get; set; }
    public List<GlobalLessonDto> Lessons { get; set; } = [];
}

public sealed class GlobalLessonDto
{
    public string? Id { get; set; }
    public string Repo { get; set; } = "";
    public List<string> Repos { get; set; } = [];
    public string? File { get; set; }
    public int Line { get; set; }
    public string? Heading { get; set; }
    public string Kind { get; set; } = "trap";
    public string Text { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public bool Manual { get; set; }

    /// <summary>Every place the same bullet was found (a lesson shared by several repos has several).</summary>
    public List<GlobalLessonSourceDto> Sources { get; set; } = [];
}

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

public sealed class GlobalVaultGoldFileDto
{
    /// <summary>
    /// Brain path → note. The old station wrote <c>true</c>; the vault page writes a note string
    /// ("starred 2026-11-27"). <c>false</c> and <c>null</c> mean "not starred".
    /// </summary>
    public Dictionary<string, System.Text.Json.JsonElement> Gold { get; set; } = [];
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
/// <c>/api/global/run-reports</c>: the plain-language before/after report of each training run
/// (UNITE R45), newest first, from <c>App_Data/global/reports/runs/index.json</c>, which
/// <c>docs/unite/tools/run_report.py</c> writes.
/// </summary>
public sealed class GlobalRunReportsDto
{
    public List<GlobalRunReportDto> Reports { get; set; } = [];
}

/// <summary>One run report: which brain, and whether it meets the UNITE framework.</summary>
public sealed class GlobalRunReportDto
{
    public string? Slug { get; set; }
    public string? Title { get; set; }
    public string? Brain { get; set; }
    public string? App { get; set; }
    public string? Creature { get; set; }
    public string? Skill { get; set; }
    public string? Date { get; set; }

    /// <summary>All six UNITE checks pass: the brain can be used in every app without retraining.</summary>
    public bool Unite { get; set; }

    public bool Portable { get; set; }
    public int Passed { get; set; }
    public int Conditions { get; set; }
    public string? Verdict { get; set; }
    public string? Before { get; set; }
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

    /// <summary>
    /// Trainer scripts the crawl found in the sibling Po repos (read-only scan), each marked with
    /// whether a catalog job already runs it.
    /// </summary>
    public List<GlobalDiscoveredTrainerDto> Discovered { get; set; } = [];

    /// <summary>The RL triage list (<c>config/behaviors.json</c>), most urgent first.</summary>
    public List<GlobalBehaviorDto> Behaviors { get; set; } = [];

    /// <summary>The newest overnight queue runs on the PC (<c>scripts/global/.local/runs</c>), newest first.</summary>
    public List<GlobalQueueRunDto> PastRuns { get; set; } = [];

    /// <summary>True only when the web app is running locally on the owner's PC with the sibling workspace present.</summary>
    public bool LocalTrainingAvailable { get; set; }

    /// <summary>
    /// How cloud training will run: <c>gcp-api</c> (service-account key), <c>gcloud-login</c>
    /// (local PC, the owner's gcloud login), or <c>unconfigured</c>.
    /// </summary>
    public string CloudTrainingMode { get; set; } = "unconfigured";

    /// <summary>The configured Google Cloud project id, when known.</summary>
    public string? CloudProject { get; set; }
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

public sealed class GlobalQueueRunDto
{
    public string Stamp { get; set; } = "";
    public string? Queue { get; set; }

    /// <summary>False when the run left no summary.json (still running, or stopped early).</summary>
    public bool HasSummary { get; set; }
    public List<GlobalQueueRunJobDto> Jobs { get; set; } = [];

    /// <summary>The last lines of queue.log.</summary>
    public List<string> Log { get; set; } = [];
}

public sealed class GlobalQueueRunJobDto
{
    public string? Id { get; set; }
    public string? Repo { get; set; }
    public string? Outcome { get; set; }
    public int Minutes { get; set; }
    public double Hours { get; set; }
    public List<string> NewOnnx { get; set; } = [];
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

/// <summary>A trainer script the crawl found in a Po repo.</summary>
public sealed class GlobalDiscoveredTrainerDto
{
    public string Repo { get; set; } = "";

    /// <summary>Path relative to the repo, forward slashes.</summary>
    public string Path { get; set; } = "";

    /// <summary><c>cloud launcher</c>, <c>queue runner</c> or <c>trainer</c>.</summary>
    public string Kind { get; set; } = "";

    /// <summary>True when a local or cloud catalog job already runs this file.</summary>
    public bool InCatalog { get; set; }
    public List<string> JobIds { get; set; } = [];
}

/// <summary>Request body for <c>POST /api/global/train/local</c> (only works when running locally).</summary>
public sealed class LocalTrainRequest
{
    public string Name { get; set; } = "tonight";
    public int CoolTemp { get; set; } = 70;
    public int GapMin { get; set; } = 5;
    public bool RefreshAfter { get; set; } = true;
    public bool Dry { get; set; }
    public bool SaveOnly { get; set; }
    public List<LocalHelperQueueItem> Jobs { get; set; } = [];
}

/// <summary>Request body for <c>POST /api/global/train/cloud</c> (always available via GCP Compute Engine).</summary>
public sealed class CloudTrainRequest
{
    /// <summary><c>run</c>, <c>status</c>, or <c>stop</c>.</summary>
    public string Action { get; set; } = "run";
    public string? JobId { get; set; }
    public double? Hours { get; set; }
    public bool Dry { get; set; }
}

/// <summary>Result of a local or cloud training action.</summary>
public sealed class TrainActionResponse
{
    public bool Ok { get; set; }
    public string Output { get; set; } = "";
    public string? RunId { get; set; }
    public string? Mode { get; set; }
}

/// <summary>Live state reported by a local queue or a Google Cloud training VM.</summary>
public sealed class TrainingRunStatusDto
{
    public string Id { get; set; } = "";
    public string Location { get; set; } = "";
    public string Job { get; set; } = "";
    public string Status { get; set; } = "";
    public string? StartedUtc { get; set; }
    public string? JobStartedUtc { get; set; }
    public double? PlannedHours { get; set; }
    public string? Detail { get; set; }
    public string? Log { get; set; }
}

/// <summary>Live monitor data; errors distinguish unavailable sources from an empty list.</summary>
public sealed class TrainingMonitorDto
{
    public List<TrainingRunStatusDto> Runs { get; set; } = [];
    public string? LocalMessage { get; set; }
    public string? CloudMessage { get; set; }
}

/// <summary>On-disk state written by the local queue runner.</summary>
public sealed class LocalTrainingStateDto
{
    public string RunId { get; set; } = "";
    public string Status { get; set; } = "";
    public string Queue { get; set; } = "";
    public int ProcessId { get; set; }
    public DateTimeOffset ProcessStartedUtc { get; set; }
    public string? StartedUtc { get; set; }
    public string? Job { get; set; }
    public string? Log { get; set; }
    public string? JobStartedUtc { get; set; }
    public double? PlannedHours { get; set; }
    public bool Dry { get; set; }
}

/// <summary><c>/api/global/standards</c>: the prose under <c>docs/global-standards</c>.</summary>
public sealed class GlobalStandardsDto
{
    public DateTimeOffset? Generated { get; set; }
    public List<GlobalStandardDocDto> Documents { get; set; } = [];
}

public sealed class GlobalStandardDocDto
{
    public string Path { get; set; } = "";
    public string Title { get; set; } = "";
    public string Group { get; set; } = "";
    public string Markdown { get; set; } = "";
}

/// <summary>
/// One request from a /global page to the helper on the owner's PC
/// (<c>scripts/global/local_helper.py</c>, <c>POST http://127.0.0.1:5050/api/action</c>).
/// The page only names things (a repo, job ids, hours); the helper owns every command.
/// </summary>
public sealed class LocalHelperRequest
{
    public string Action { get; set; } = "";
    public string? Repo { get; set; }
    public string? Job { get; set; }
    public string? Name { get; set; }
    public string? Brain { get; set; }
    public string? Target { get; set; }
    public string? Dest { get; set; }
    public string? Command { get; set; }
    public string? Id { get; set; }
    public double? Hours { get; set; }
    public bool? Dry { get; set; }
    public bool? Push { get; set; }

    /// <summary>With <see cref="Push"/>: commit and push the snapshot as it is (config edits), without crawling.</summary>
    public bool? NoCrawl { get; set; }

    /// <summary><c>save_config</c>: <c>readiness</c> or <c>vault_gold</c>.</summary>
    public string? Arg { get; set; }

    /// <summary><c>save_config</c>: the whole file, as the page edited it.</summary>
    public System.Text.Json.JsonElement? Data { get; set; }
    public int? CoolTemp { get; set; }
    public int? GapMin { get; set; }
    public bool? RefreshAfter { get; set; }
    public List<LocalHelperQueueItem>? Jobs { get; set; }
    public List<string>? Repos { get; set; }
}

public sealed class LocalHelperQueueItem
{
    public string Id { get; set; } = "";
    public double Hours { get; set; }
}

public sealed class LocalHelperResult
{
    public bool Ok { get; set; }
    public bool Authorized { get; set; }
    public string? Output { get; set; }

    /// <summary>Id of a background job the helper started; poll it with <c>job_status</c>.</summary>
    public string? Job { get; set; }
    public bool? Done { get; set; }
}

/// <summary>One line of <c>history/station_timeline.jsonl</c>.</summary>
public sealed class GlobalTimelineEntryDto
{
    public DateTimeOffset? When { get; set; }
    public string? Stamp { get; set; }
    public Dictionary<string, GlobalTimelineRepoDto> Repos { get; set; } = [];
}

public sealed class GlobalTimelineRepoDto
{
    public long? Bytes { get; set; }
    public Dictionary<string, long> Cats { get; set; } = [];
    public int? Dirty { get; set; }
    public int? CommitsTotal { get; set; }
    public string? LastHash { get; set; }
    public int? Onnx { get; set; }
    public List<string> OnnxShas { get; set; } = [];
    public int? Media { get; set; }
    public string? Ci { get; set; }
    public bool DiskStale { get; set; }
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

