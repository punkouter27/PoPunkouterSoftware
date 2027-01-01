using FluentValidation;

namespace PoPunkouterSoftware.Shared;

/// <summary>
/// Body of <c>POST /api/global/training/runs</c> (loopback only): a run started from the command line
/// (<c>unite_pipeline.py</c>, <c>gcp_queue.py</c>) records itself as a session of the behaviour that trains its creature and
/// skill, so Step 4 shows it while it trains and Step 5 when it is done.
/// </summary>
public sealed class TrainingRunRegisterRequest
{
    /// <summary>The run's folder name: <c>unite/behaviour_runs/&lt;run&gt;</c> (laptop) or <c>jobs/&lt;run&gt;</c> in the bucket (cloud).</summary>
    public string RunId { get; set; } = "";

    /// <summary>One of <see cref="TrainingTargets"/>.</summary>
    public string Target { get; set; } = TrainingTargets.Laptop;

    /// <summary>Optional exact behaviour id (needed when multiple RL Matrix variants share the same creature and skill).</summary>
    public string? BehaviourId { get; set; }

    /// <summary>The trainer's <c>--creature</c> and <c>--skill</c>: they pick the behaviour.</summary>
    public string Creature { get; set; } = "";
    public string Skill { get; set; } = "";

    /// <summary>One of <see cref="SessionStates"/>; Running when the run starts or a chunk ends.</summary>
    public string State { get; set; } = SessionStates.Running;

    /// <summary>Cloud only: the folder below <c>cloud_runs/&lt;run&gt;/</c> the job writes to (<c>walk</c>), if any.</summary>
    public string? Subfolder { get; set; }

    /// <summary>When the run started (default: now).</summary>
    public DateTimeOffset? StartedAt { get; set; }

    /// <summary>Who started it, for the session's note (<c>unite_pipeline.py</c>, <c>gcp_queue.py</c>).</summary>
    public string? Source { get; set; }

    /// <summary>The trainer's <c>--iters</c> (a pipeline chunk's length), so Step 4's percent is of the run's own schedule.</summary>
    public int? Iterations { get; set; }
}

public sealed class TrainingRunRegisterRequestValidator : AbstractValidator<TrainingRunRegisterRequest>
{
    public TrainingRunRegisterRequestValidator()
    {
        RuleFor(x => x.RunId)
            .Must(id => !string.IsNullOrEmpty(id) && id.Length <= 100 && (char.IsAsciiLetterLower(id[0]) || char.IsAsciiDigit(id[0]))
                        && id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '-'))
            .WithMessage("A run id is lowercase letters, digits, _ or -, at most 100.");
        RuleFor(x => x.Target).Must(TrainingTargets.IsKnown).WithMessage("Target is laptop or cloud.");
        RuleFor(x => x.Creature).Must(BehaviourIds.IsValid).WithMessage("Give the trainer's --creature.");
        RuleFor(x => x.Skill).Must(BehaviourIds.IsValid).WithMessage("Give the trainer's --skill.");
        RuleFor(x => x.State)
            .Must(s => s is SessionStates.Running or SessionStates.Stopped or SessionStates.Finished or SessionStates.Failed)
            .WithMessage("State is running, stopped, finished or failed.");
        RuleFor(x => x.Subfolder)
            .Must(s => string.IsNullOrEmpty(s) || BehaviourIds.IsValid(s))
            .WithMessage("The sub-folder is one lowercase name, like walk.");
        RuleFor(x => x.Source).MaximumLength(40);
        RuleFor(x => x.Iterations).InclusiveBetween(1, 1_000_000).When(x => x.Iterations is not null)
            .WithMessage("Iterations is the trainer's --iters: 1 to 1,000,000.");
    }
}

/// <summary>What registering or adopting did: one line per run.</summary>
public sealed class TrainingRunAdoptResultDto
{
    /// <summary>Runs that got a session now (or whose session moved).</summary>
    public List<string> Adopted { get; set; } = [];

    /// <summary>Runs already recorded.</summary>
    public List<string> Known { get; set; } = [];

    /// <summary>Runs left out, each with why (no matching behaviour, not a UNITE brain, ...).</summary>
    public List<string> Skipped { get; set; } = [];
}
