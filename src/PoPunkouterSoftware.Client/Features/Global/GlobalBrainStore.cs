using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>The /global/brains page's logic, kept out of the markup so the Unit tier can test it.</summary>
public static class GlobalBrainStore
{
    /// <summary>The creature the page opens on: the owner's physical robot is a Unitree R1.</summary>
    public const string DefaultCreature = "unitree_r1_a5";

    /// <summary>Where the helper's <c>brain_fetch</c> puts a brain inside the target repo.</summary>
    public const string DestinationFolder = "unite_brains";

    /// <summary>Brains of one creature (empty = all), optionally portable only; portable first, then newest.</summary>
    public static List<GlobalStoreBrainDto> Filter(IEnumerable<GlobalStoreBrainDto> brains, string creature, bool portableOnly) =>
        brains
            .Where(b => creature.Length == 0 || string.Equals(b.Creature, creature, StringComparison.Ordinal))
            .Where(b => !portableOnly || b.Portable)
            .OrderByDescending(b => b.Portable)
            .ThenBy(b => b.Status == "legacy")
            .ThenByDescending(b => b.Published ?? "", StringComparer.Ordinal)
            .ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>The creature choices: every creature in the store, the default one first even when it has no brains.</summary>
    public static List<string> Creatures(IEnumerable<GlobalStoreBrainDto> brains) =>
        brains.Select(b => b.Creature)
            .Append(DefaultCreature)
            .Where(c => c.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(c => c == DefaultCreature ? 0 : 1)
            .ThenBy(c => c, StringComparer.Ordinal)
            .ToList();

    public static string ShortSha(string? sha) => string.IsNullOrEmpty(sha) ? "–" : sha[..Math.Min(12, sha.Length)];

    /// <summary>"7/10", or null when no eval was found on the PC.</summary>
    public static string? Corners(int? passed, int? total) =>
        passed is { } p && total is { } t && t > 0 ? $"{p}/{t}" : null;

    public static StatusTone CornersTone(int? passed, int? total) => (passed, total) switch
    {
        ({ } p, { } t) when t > 0 && p >= t => StatusTone.Good,
        ({ } p, { } t) when t > 0 && p * 2 >= t => StatusTone.Warn,
        ({ }, { } t) when t > 0 => StatusTone.Bad,
        _ => StatusTone.Muted,
    };

    /// <summary>The tone of a store tier (dev, release, robot, smoke, legacy).</summary>
    public static StatusTone TierTone(string? tier) => tier switch
    {
        "robot" => StatusTone.Good,
        "release" => StatusTone.Info,
        "legacy" => StatusTone.Bad,
        _ => StatusTone.Muted,
    };

    /// <summary>The tone of a backlog skill status (none, dev, release, portable, robot-ready).</summary>
    public static StatusTone SkillTone(string? status) => status switch
    {
        "robot-ready" or "portable" => StatusTone.Good,
        "release" => StatusTone.Info,
        "dev" => StatusTone.Warn,
        _ => StatusTone.Bad,
    };

    /// <summary>The tone of the owner's behaviour status (Complete, In progress, Not trained).</summary>
    public static StatusTone BehaviourTone(string? status) => status switch
    {
        BehaviourStatuses.Complete => StatusTone.Good,
        BehaviourStatuses.InProgress => StatusTone.Info,
        _ => StatusTone.Muted,
    };

    public static string SkillLabel(string? status) => status switch
    {
        "robot-ready" => "robot-ready",
        "portable" => "portable",
        "release" => "release (not portable)",
        "dev" => "dev only",
        _ => "no brain yet",
    };

    /// <summary>Legacy brains are evidence only: every loader refuses them, so the page offers no copy.</summary>
    public static bool CanCopy(GlobalStoreBrainDto brain) => brain.Status != "legacy" && brain.PolicySha256.Length == 64;

    /// <summary>The command the helper runs, for "Copy command" (run from the PoPunkouterSoftware folder).</summary>
    public static string FetchCommand(string sha, string? target) =>
        $"python docs\\unite\\tools\\brains.py fetch {sha} --out ..\\{(string.IsNullOrEmpty(target) ? "<TargetRepo>" : target)}\\{DestinationFolder}";
}
