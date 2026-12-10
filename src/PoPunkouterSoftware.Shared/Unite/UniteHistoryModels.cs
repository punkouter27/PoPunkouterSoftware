namespace PoPunkouterSoftware.Shared;

/// <summary>What kind of action a History row is (<c>/global/history</c>, owner 2026-12-10).</summary>
public static class HistoryKinds
{
    public const string Training = "training";
    public const string Version = "version";
    public const string Model = "model";
    public const string Skill = "skill";
    public const string Delete = "delete";
    public const string Wipe = "wipe";
    public const string Export = "export";

    /// <summary>Every kind, in the order the page lists them (chart series, filter chips).</summary>
    public static readonly string[] All = [Training, Version, Model, Skill, Export, Delete, Wipe];

    public static string Label(string kind) => kind switch
    {
        Training => "Training",
        Version => "Complete / Improve",
        Model => "Model",
        Skill => "AI skill",
        Delete => "Delete",
        Wipe => "Delete ALL",
        Export => "Export",
        _ => kind,
    };
}

/// <summary>How a History row ended.</summary>
public static class HistoryOutcomes
{
    public const string Ok = "ok";
    public const string Running = "running";
    public const string Stopped = "stopped";
    public const string Failed = "failed";

    public static readonly string[] All = [Ok, Running, Stopped, Failed];

    public static string Label(string outcome) => outcome switch
    {
        Ok => "Done",
        Running => "Running",
        Stopped => "Stopped",
        Failed => "Failed",
        _ => outcome,
    };
}

/// <summary>One action taken in UNITE: a training run, a Complete/Improve, a model build, an AI skill, an export or a delete.</summary>
public sealed class UniteHistoryEntryDto
{
    /// <summary>Stable identity (<c>training:&lt;behaviour&gt;:&lt;run&gt;</c>, …): the same action read from the table and from the log is one row.</summary>
    public string Key { get; set; } = "";
    public DateTimeOffset At { get; set; }
    public DateTimeOffset? EndedAt { get; set; }

    /// <summary>One of <see cref="HistoryKinds"/>.</summary>
    public string Kind { get; set; } = HistoryKinds.Training;

    /// <summary>What happened, in plain words ("Trained on Google Cloud", "Marked Complete v3").</summary>
    public string Action { get; set; } = "";
    public string? BehaviourId { get; set; }
    public string? BehaviourTitle { get; set; }
    public string? Creature { get; set; }
    public string? Skill { get; set; }

    /// <summary><see cref="TrainingTargets"/> (cloud or laptop) when the action ran somewhere.</summary>
    public string? Target { get; set; }

    /// <summary>One of <see cref="HistoryOutcomes"/>.</summary>
    public string Outcome { get; set; } = HistoryOutcomes.Ok;
    public string? RunId { get; set; }
    public long? EnvSteps { get; set; }

    /// <summary>Wall-clock hours (training runs and model builds; a running run counts up to now).</summary>
    public double? Hours { get; set; }

    /// <summary>Estimated Google Cloud cost in USD (cloud training only: hours × the configured rate).</summary>
    public double? CostUsd { get; set; }

    /// <summary>Everything else worth knowing (checkpoint, SHA, brain name, notes), one fact per line.</summary>
    public List<string> Details { get; set; } = [];

    /// <summary>True when the row survives only in the history log (its behaviour or model was deleted).</summary>
    public bool Archived { get; set; }
}

/// <summary>The stat tiles across the top of History, for the selected range.</summary>
public sealed class UniteHistorySummaryDto
{
    public int TotalActions { get; set; }
    public int TrainingRuns { get; set; }
    public int Completes { get; set; }
    public int Running { get; set; }
    public int Finished { get; set; }
    public int Stopped { get; set; }
    public int Failed { get; set; }

    /// <summary>Finished ÷ (finished + stopped + failed); null before any run has ended.</summary>
    public double? SuccessRate { get; set; }
    public double CloudHours { get; set; }
    public double LaptopHours { get; set; }
    public long EnvSteps { get; set; }
    public double? CloudCostUsd { get; set; }

    /// <summary>Median hours from a behaviour's first training run to its first Complete, over the behaviours that got there.</summary>
    public double? MedianHoursToComplete { get; set; }
    public int BehavioursCompleted { get; set; }
}

/// <summary>One point of a time chart: the bucket's start (a date, so the axis thins its own ticks) and a value.</summary>
public sealed class UniteHistoryPointDto
{
    public DateTime Bucket { get; set; }
    public double Value { get; set; }
}

/// <summary>One series of a time chart, dense over the range (empty buckets are zero).</summary>
public sealed class UniteHistorySeriesDto
{
    public string Name { get; set; } = "";
    public List<UniteHistoryPointDto> Points { get; set; } = [];
}

/// <summary>One run in the speed ledger, plotted as steps per second over time.</summary>
public sealed class UniteHistorySpeedPointDto
{
    public DateTime At { get; set; }
    public double StepsPerS { get; set; }
    public string RunId { get; set; } = "";
}

public sealed class UniteHistorySpeedSeriesDto
{
    public string Place { get; set; } = "";
    public List<UniteHistorySpeedPointDto> Points { get; set; } = [];
}

/// <summary><c>GET /api/global/history?days=</c>: every action in the range, newest first, with its stats and charts.</summary>
public sealed class UniteHistoryDto
{
    public DateTimeOffset Generated { get; set; }

    /// <summary>7, 30, 90, or 0 for all time.</summary>
    public int Days { get; set; }

    /// <summary>The range start; null for all time.</summary>
    public DateTimeOffset? Since { get; set; }

    /// <summary><c>day</c> or <c>week</c>: the time charts' bucket size.</summary>
    public string Bucket { get; set; } = "day";

    /// <summary>The Spot VM price behind the cost estimates (USD per hour); null when none is configured.</summary>
    public double? CloudUsdPerHour { get; set; }

    public List<UniteHistoryEntryDto> Entries { get; set; } = [];
    public UniteHistorySummaryDto Summary { get; set; } = new();

    /// <summary>One series per <see cref="HistoryKinds"/> value that occurs (stacked columns).</summary>
    public List<UniteHistorySeriesDto> ActionsOverTime { get; set; } = [];

    /// <summary>Finished, stopped and failed training runs per bucket.</summary>
    public List<UniteHistorySeriesDto> TrainingOutcomes { get; set; } = [];

    /// <summary>Speed ledger runs by place (machine and backend).</summary>
    public List<UniteHistorySpeedSeriesDto> Speed { get; set; } = [];

    /// <summary>Training runs per model, most first (at most six).</summary>
    public List<OpsMetricPoint> TopCreatures { get; set; } = [];

    /// <summary>Training hours per behaviour, most first (at most six).</summary>
    public List<OpsMetricPoint> TopBehaviours { get; set; } = [];

    /// <summary>Why something is missing (table unreachable), in plain words.</summary>
    public string? Note { get; set; }
}
