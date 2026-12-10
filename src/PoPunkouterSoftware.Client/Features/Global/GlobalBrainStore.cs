using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>The /global/brains page's logic, kept out of the markup so the Unit tier can test it.</summary>
public static class GlobalBrainStore
{
    /// <summary>The creature the page opens on: the owner's physical robot is a Unitree R1.</summary>
    public const string DefaultCreature = UniteCreatures.R1;

    /// <summary>Where <c>brains.py fetch</c> puts a brain inside the target repo (UNITE R52).</summary>
    public const string DestinationFolder = "unite/brains";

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

    /// <summary>Plain-English name of an evaluation corner ("friction_lo" → "Slippery").</summary>
    public static string CornerLabel(string corner) => corner switch
    {
        "nominal" => "Calm",
        "friction_lo" => "Slippery",
        "friction_hi" => "High grip",
        "payload_hi" => "Heavy load",
        "motor_weak" => "Weak motors",
        "latency_max" => "Delayed",
        "slope" => "8° slope",
        "push" => "Side push",
        "rough" => "Rough floor",
        "obs_noise" or "sensor_noise" => "Sensor noise",
        _ => corner.Length > 0 ? char.ToUpperInvariant(corner[0]) + corner[1..].Replace('_', ' ') : corner,
    };

    /// <summary>Badge tone of a training session state (running, finished, stopped, anything else failed).</summary>
    public static StatusTone SessionTone(string state) => state switch
    {
        SessionStates.Running => StatusTone.Info,
        SessionStates.Finished => StatusTone.Good,
        SessionStates.Stopped => StatusTone.Warn,
        _ => StatusTone.Bad,
    };

    /// <summary>One finished run's identity on Steps 5 and 6: behaviour, version and brain hash.</summary>
    public static string ResultKey(BehaviourResultDto r) => $"{r.BehaviourId}:{r.Version}:{r.Result.PolicySha256}";

    public static string ShortSha(string? sha) => TextFormat.ShortSha(sha);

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

    /// <summary>The best brain's reach in plain words, for the "Brain: …" badge (Step 2 and the training panel).</summary>
    public static string SkillLabel(string? status) => status switch
    {
        "robot-ready" => "ready for the real robot",
        "portable" => "works in every app",
        "release" => "only in the app that trained it",
        "dev" => "test version only",
        _ => "none in the store yet",
    };

    /// <summary>The badge's tooltip: what that reach means (RULES.md R41, portable brains).</summary>
    public static string SkillHint(string? status) => status switch
    {
        "robot-ready" => "Its best brain passed every test environment and the hardware checks: it may run on the physical R1.",
        "portable" => "Its best brain passed all 10 test environments, so every UNITE app can load it unchanged (portable).",
        "release" => "Its best brain is released but did not pass every test environment, so only the app that trained it loads it.",
        "dev" => "Only a development brain so far: no app loads it yet.",
        _ => "No brain for it is in the shared brain store yet. A run that is training or waiting to be marked Complete is on UNITE Home.",
    };

    /// <summary>A trainer skill id in words: <c>supine_leg_cycle</c> becomes "Supine leg cycle".</summary>
    public static string SkillName(string id) =>
        string.IsNullOrEmpty(id) ? id : char.ToUpperInvariant(id[0]) + id[1..].Replace('_', ' ');

    /// <summary>Legacy brains are evidence only: every loader refuses them, so the page offers no copy.</summary>
    public static bool CanCopy(GlobalStoreBrainDto brain) => brain.Status != "legacy" && brain.PolicySha256.Length == 64;

    /// <summary>The command the helper runs, for "Copy command" (run from the PoPunkouterSoftware folder).</summary>
    public static string FetchCommand(string sha, string? target) =>
        $"python docs\\unite\\tools\\brains.py fetch {sha} --out ..\\{(string.IsNullOrEmpty(target) ? "<TargetRepo>" : target)}\\{DestinationFolder}";
}
