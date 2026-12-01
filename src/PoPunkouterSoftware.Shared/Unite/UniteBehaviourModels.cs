using FluentValidation;

namespace PoPunkouterSoftware.Shared;

/// <summary>
/// The owner-set lifecycle of a UNITE behaviour (docs/prd.md §4). Only the owner moves a behaviour to
/// <see cref="Complete"/>; <see cref="InProgress"/> starts when training first produces a result.
/// </summary>
public static class BehaviourStatuses
{
    public const string NotTrained = "not-trained";
    public const string InProgress = "in-progress";
    public const string Complete = "complete";

    /// <summary>In page order: done first, then what is moving, then what has not started.</summary>
    public static readonly IReadOnlyList<string> All = [Complete, InProgress, NotTrained];

    public static string Label(string? status) => status switch
    {
        Complete => "Complete",
        InProgress => "In progress",
        _ => "Not trained",
    };
}

/// <summary>What <c>GET /api/global/behaviours</c> returns: the R1 behaviour workshop list.</summary>
public sealed class UniteBehaviourListDto
{
    public List<UniteBehaviourDto> Behaviours { get; set; } = [];

    /// <summary>
    /// False when the behaviour table could not be reached: the list is then the seed from the last crawl,
    /// and nothing the owner changes can be saved until storage is back.
    /// </summary>
    public bool Saved { get; set; }

    /// <summary>When the crawl that supplied the evidence (badges, corners, brain counts) ran.</summary>
    public DateTimeOffset? Crawled { get; set; }
}

/// <summary>One behaviour: the owner's record (status, requirements, versions) joined to the crawl's evidence.</summary>
public sealed class UniteBehaviourDto
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Creature { get; set; } = "";
    public string Skill { get; set; } = "";
    public string Description { get; set; } = "";
    public int Importance { get; set; }

    /// <summary>One of <see cref="BehaviourStatuses"/>.</summary>
    public string Status { get; set; } = BehaviourStatuses.NotTrained;

    /// <summary>What the version being trained must do; frozen into each version when it is marked Complete.</summary>
    public string Requirements { get; set; } = "";

    /// <summary>The newest Complete version number, or null when none has been approved yet.</summary>
    public int? LatestVersion { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>UNITE's own tier for the best brain found (none, dev, release, portable, robot-ready): shown as a badge.</summary>
    public string Tier { get; set; } = "none";

    /// <summary>The best brain the crawl found for this skill, in the store or a run folder; null when none.</summary>
    public GlobalUniteSkillEvidenceDto? Best { get; set; }
    public int StoreBrains { get; set; }
    public int LocalRuns { get; set; }
}

/// <summary>
/// A behaviour id (and a skill name) is a lowercase slug such as <c>r1_walk</c>. The id is the table's partition key,
/// so this also keeps it out of the characters Table Storage forbids in a key (<c>/ \ # ?</c>).
/// </summary>
public static class BehaviourIds
{
    public const int MaxLength = 64;

    public static bool IsValid(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= MaxLength && char.IsAsciiLetterLower(id[0])
        && id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '-');
}

/// <summary>
/// The add / edit form's body (<c>POST /api/global/behaviours</c>, <c>PUT /api/global/behaviours/{id}</c>).
/// The creature is taken only when the behaviour is created (empty = the Unitree R1) and never changes.
/// </summary>
public sealed class UniteBehaviourEditRequest
{
    public string Id { get; set; } = "";

    /// <summary>
    /// The UNITE creature (model) it trains, set once when it is created; empty means the Unitree R1
    /// (<c>unitree_r1_a5</c>). It cannot change afterwards.
    /// </summary>
    public string Creature { get; set; } = "";

    /// <summary>The trainer's <c>--skill</c> name; changeable only while nothing has been trained.</summary>
    public string Skill { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public int Importance { get; set; } = 5;

    /// <summary>What this version must do. Frozen into the version when it is marked Complete.</summary>
    public string Requirements { get; set; } = "";
}

/// <summary>The same rules in the form (inline messages) and the endpoint (400), so the two cannot drift.</summary>
public sealed class UniteBehaviourEditRequestValidator : AbstractValidator<UniteBehaviourEditRequest>
{
    public const int MaxTitle = 80;
    public const int MaxDescription = 1000;
    public const int MaxRequirements = 2000;

    public UniteBehaviourEditRequestValidator()
    {
        RuleFor(x => x.Id)
            .Must(BehaviourIds.IsValid)
            .WithMessage($"Use a short lowercase id like r1_walk: letters, digits, _ or -, starting with a letter, at most {BehaviourIds.MaxLength}.");
        RuleFor(x => x.Creature)
            .Must(c => string.IsNullOrEmpty(c) || BehaviourIds.IsValid(c))
            .WithMessage("Pick a UNITE model.");
        RuleFor(x => x.Skill)
            .Must(BehaviourIds.IsValid)
            .WithMessage("Use the trainer's skill name, lowercase, e.g. walk or hold_centre.");
        RuleFor(x => x.Title)
            .Must(t => !string.IsNullOrWhiteSpace(t)).WithMessage("Give it a title.")
            .MaximumLength(MaxTitle).WithMessage($"Keep the title to {MaxTitle} characters.");
        RuleFor(x => x.Importance)
            .InclusiveBetween(1, 10).WithMessage("Importance is 1 to 10.");
        RuleFor(x => x.Description)
            .MaximumLength(MaxDescription).WithMessage($"Keep the description to {MaxDescription} characters.");
        RuleFor(x => x.Requirements)
            .Must(r => !string.IsNullOrWhiteSpace(r)).WithMessage("Say what this behaviour must do: it is what you judge it against.")
            .MaximumLength(MaxRequirements).WithMessage($"Keep the requirements to {MaxRequirements} characters.");
    }
}
