namespace PoPunkouterSoftware.Shared;

/// <summary><c>/api/global/training/progress</c>: every UNITE behaviour run, laptop and cloud, newest first.</summary>
public sealed class BehaviourProgressDto
{
    public DateTimeOffset Generated { get; set; }
    public List<BehaviourRunProgressDto> Runs { get; set; } = [];

    /// <summary>Why some runs show no numbers (a cloud log this host cannot read, a laptop run seen from Azure).</summary>
    public string? Note { get; set; }
}

/// <summary>One training run and where its log says it is.</summary>
public sealed class BehaviourRunProgressDto
{
    public string BehaviourId { get; set; } = "";
    public string BehaviourTitle { get; set; } = "";

    /// <summary>The UNITE creature the behaviour trains (its model), for the stepper's ?model= filter.</summary>
    public string Creature { get; set; } = "";
    public string Skill { get; set; } = "";
    public string RunId { get; set; } = "";

    /// <summary>One of <see cref="TrainingTargets"/>.</summary>
    public string Target { get; set; } = "";

    /// <summary>One of <see cref="SessionStates"/>.</summary>
    public string State { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }

    /// <summary>The last iteration in the log, or null when the log is not readable yet.</summary>
    public int? Iteration { get; set; }

    /// <summary>The run's own schedule: the session's recorded <c>--iters</c>, else its launch.txt, else <see cref="TrainingSchedule.Iterations"/>.</summary>
    public int Iterations { get; set; }
    public long? EnvSteps { get; set; }
    public double? Percent { get; set; }

    /// <summary>Minutes left at this session's pace; only while running.</summary>
    public double? EtaMinutes { get; set; }

    /// <summary>Mean episode length (s): how long the robot stays up, out of a 15 s training episode.</summary>
    public double? EpisodeSeconds { get; set; }
    public double? FallsPerMinute { get; set; }
    public double? MeanReturn { get; set; }
    public TrainingMetricDetailsDto? Metrics { get; set; }
    public string? Note { get; set; }
}
