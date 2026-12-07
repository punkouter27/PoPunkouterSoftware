using System.Text.Json;
using System.Text.Json.Serialization;

namespace PoPunkouterSoftware.Shared;

// ─── Responses assembled by the API ─────────────────────────────────────────

public sealed class GlobalSummaryDto
{
    public DateTimeOffset? Generated { get; set; }
    public string? Stamp { get; set; }
    public bool UsedGh { get; set; }
    public int RepoCount { get; set; }
    public int RlCount { get; set; }
    public int BrainCount { get; set; }
    public int ShippedBrainCount { get; set; }
    public int ModelCount { get; set; }
    public int CiFailing { get; set; }
    public int DirtyRepos { get; set; }
    public long DiskBytes { get; set; }
    public long ReclaimableBytes { get; set; }
    public int LessonsCount { get; set; }
    public int CreaturesCount { get; set; }
    public int JobsReady { get; set; }
    public int JobsTotal { get; set; }
    public int ShippedBrainsRl { get; set; }
    public int PeakSps { get; set; }
    public string? RlRecordedAt { get; set; }
    public DateTimeOffset? UniteGenerated { get; set; }
    public int MediaCount { get; set; }
}

public sealed class GlobalReadinessDto
{
    public List<GlobalReadinessAppDto> Apps { get; set; } = [];
}

public sealed class GlobalReadinessAppDto
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public bool IsRl { get; set; }
    public string Stage { get; set; } = "";
    public string Suggested { get; set; } = "";
    public string Why { get; set; } = "";
    public string Effective { get; set; } = "";
    public bool StageIsSet { get; set; }
    public string? Notes { get; set; }
    public string? LiveUrl { get; set; }
    public string? Ci { get; set; }
    public bool HasTests { get; set; }
    public double? DaysSinceCommit { get; set; }
    public int Dirty { get; set; }
    public int Done { get; set; }
    public int Total { get; set; }
    public List<GlobalChecklistItemDto> Checklist { get; set; } = [];

    /// <summary>Captures in the repo's SCREENSHOTS folder (feeds the "has a capture reel" suggestion).</summary>
    public int MediaCount { get; set; }
}

public sealed class GlobalChecklistItemDto
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public bool Done { get; set; }

    /// <summary>Tri-state as readiness.json holds it: true (yes), false (no), null (not answered).</summary>
    public bool? Value { get; set; }
}

public sealed class GlobalRlDto
{
    public List<GlobalRlRepoViewDto> Repos { get; set; } = [];
    public List<GlobalRlTimelineEntryDto> History { get; set; } = [];
    public int ShippedBrains { get; set; }
    public int AllBrains { get; set; }
    public int PeakSps { get; set; }
    public int AvgSps { get; set; }
    public int EstHours { get; set; }
    public double EstStepsB { get; set; }
    public int Updated7d { get; set; }
    public string? RecordedAt { get; set; }

    /// <summary>What to train next: the triage list (<c>config/behaviors.json</c>), most urgent first.</summary>
    public List<GlobalBehaviorDto> TrainNext { get; set; } = [];
}

public sealed class GlobalRlRepoViewDto
{
    public string Name { get; set; } = "";
    public int Shipped { get; set; }
    public int Found { get; set; }
    public int Mjcf { get; set; }
    public int RewardConfigs { get; set; }
    public int YamlConfigs { get; set; }
    public int Visuals { get; set; }
    public GlobalBenchmarkDto? Benchmark { get; set; }
    public string? Stack { get; set; }
    public bool InFleet { get; set; }

    /// <summary>Shipped policies in the fleet crawl, counted as the vault counts them (critics and run output excluded).</summary>
    public int VaultBrains { get; set; }

    /// <summary>The newest of those policies, or null when the repo has none.</summary>
    public string? LatestBrain { get; set; }
    public DateTimeOffset? LatestBrainModified { get; set; }

    /// <summary>The latest brain's <see cref="GlobalUniteStatus"/>.</summary>
    public string LatestBrainUnite { get; set; } = GlobalUniteStatus.None;
}

// ─── Hub (the Central Station home page) ─────────────────────────────────────

/// <summary>
/// <c>/api/global/home</c>: everything the old <c>GLOBAL/index.html</c> showed beyond the summary
/// counts — freshness, the "needs attention" list, the latest benchmark attempt, the change since
/// the previous crawl, the trend over time, and the RL data-quality flags and benchmark context.
/// </summary>
public sealed class GlobalHomeDto
{
    public DateTimeOffset? FleetGenerated { get; set; }
    public DateTimeOffset? RlRecorded { get; set; }
    public List<GlobalAttentionDto> Attention { get; set; } = [];
    public GlobalBenchmarkRunDto? Benchmark { get; set; }
    public GlobalTrendPointDto Now { get; set; } = new();
    public GlobalTrendPointDto? Previous { get; set; }
    public List<GlobalTrendPointDto> Trend { get; set; } = [];
    public List<GlobalRlFlagDto> Flags { get; set; } = [];
    public List<GlobalRlRepoViewDto> Benchmarks { get; set; } = [];
    public int JobsReady { get; set; }
    public int JobsTotal { get; set; }
}

public sealed class GlobalAttentionDto
{
    /// <summary><c>fix</c> (broken now), <c>check</c>, or <c>info</c>.</summary>
    public string Severity { get; set; } = "info";
    public string Text { get; set; } = "";
    public string Href { get; set; } = "/global";
}

/// <summary>Fleet totals at one crawl (one line of <c>history/station_timeline.jsonl</c>).</summary>
public sealed class GlobalTrendPointDto
{
    public DateTimeOffset? When { get; set; }
    public int Brains { get; set; }
    public long DiskBytes { get; set; }
    public int Dirty { get; set; }
    public int CiFailing { get; set; }
}

public sealed class GlobalRlFlagDto
{
    public string Repo { get; set; } = "";
    public string Why { get; set; } = "";
}

/// <summary><c>benchmark_last.json</c>: the newest benchmark attempt from <c>run_benchmarks.ps1</c>.</summary>
public sealed class GlobalBenchmarkRunDto
{
    public string Stamp { get; set; } = "";
    public List<GlobalBenchmarkResultDto> Results { get; set; } = [];
}

public sealed class GlobalBenchmarkResultDto
{
    public string Repo { get; set; } = "";
    public string Result { get; set; } = "";
    public int Seconds { get; set; }
    public string? Detail { get; set; }
}

