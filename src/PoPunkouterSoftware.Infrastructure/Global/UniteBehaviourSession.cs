using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// One training session as stored in the behaviour's partition (row <c>session-&lt;reverse ticks&gt;</c>, newest first).
/// </summary>
public sealed record UniteBehaviourSession
{
    public required string BehaviourId { get; init; }
    public required string RunId { get; init; }

    /// <summary>One of <see cref="TrainingTargets"/>.</summary>
    public required string Target { get; init; }

    /// <summary>One of <see cref="SessionStates"/>.</summary>
    public string State { get; init; } = SessionStates.Running;
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    public string? ContinuedFrom { get; init; }

    /// <summary>Where the run's checkpoint is: a <c>gs://</c> URI (cloud) or a path under the repo (laptop).</summary>
    public required string Checkpoint { get; init; }
    public bool HasCheckpoint { get; init; }
    public string? Note { get; init; }

    /// <summary>The iterations the run was started for (its <c>--iters</c>; a Continue keeps its source's), when recorded.</summary>
    public int? PlannedIterations { get; init; }

    /// <summary>The brain it fine-tunes (a run id, or <c>v2</c> for a Complete version); null for a run from scratch.</summary>
    public string? StartedFrom { get; init; }

    public BehaviourSessionDto ToDto() => new()
    {
        RunId = RunId,
        Target = Target,
        State = State,
        StartedAt = StartedAt,
        EndedAt = EndedAt,
        ContinuedFrom = ContinuedFrom,
        HasCheckpoint = HasCheckpoint,
        Note = Note,
        PlannedIterations = PlannedIterations,
        StartedFrom = StartedFrom,
    };
}
