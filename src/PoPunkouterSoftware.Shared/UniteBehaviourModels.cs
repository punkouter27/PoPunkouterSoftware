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
