using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// The owner's record of one behaviour as stored in the <c>UniteBehaviours</c> table (docs/architecture.md, R1 behaviour workshop, row <c>meta</c>).
/// Evidence (tiers, corners, brain counts) is not stored here: it is joined from the crawl on every read.
/// </summary>
public sealed record UniteBehaviourRecord
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Creature { get; init; }
    public required string Skill { get; init; }
    public string Description { get; init; } = "";
    public int Importance { get; init; }
    public string Status { get; init; } = BehaviourStatuses.NotTrained;
    public string Requirements { get; init; } = "";
    public double? MinTrainingHours { get; init; }
    public string? ParentSkill { get; init; }
    public bool HardenExtraTime { get; init; }
    public bool UseSuperMimic { get; init; }
    public bool UseLoRaPeft { get; init; }
    public bool UseAmpStyle { get; init; }
    public bool Queued { get; init; } = true;
    public int? LatestVersion { get; init; }

    /// <summary>Set by Improve: the Complete version the next one starts from (its checkpoint); cleared at Complete.</summary>
    public int? BasedOnVersion { get; init; }
    public bool Retired { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}
