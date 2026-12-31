namespace PoPunkouterSoftware.Shared;

/// <summary>Row categories shown on 0 · UNITE Home (<c>/global/home</c>).</summary>
public static class UniteInventoryCategories
{
    public const string Model = "model";
    public const string GeneratedObject = "generated";
    public const string Behaviour = "behaviour";
    public const string Training = "training";
    public const string Brain = "brain";
    public const string Skill = "skill";

    public static string Label(string category) => category switch
    {
        Model => "Model",
        GeneratedObject => "Generated object",
        Behaviour => "Behaviour",
        Training => "Training run",
        Brain => "Brain",
        Skill => "AI skill",
        _ => category,
    };
}

/// <summary>Live inventory of everything that exists in UNITE right now (0 · UNITE Home).</summary>
public sealed class UniteInventoryDto
{
    public DateTimeOffset Generated { get; set; }
    public bool IsLocalPc { get; set; }
    public int AppsScanned { get; set; }

    public int ModelCount { get; set; }
    public int GeneratedObjectCount { get; set; }
    public int BehaviourCount { get; set; }
    public int RunningTrainingCount { get; set; }
    public int TrainingRunCount { get; set; }
    public int OrphanRunCount { get; set; }
    public int PublishedBrainCount { get; set; }
    public int DeployedBrainCount { get; set; }
    public int SkillCount { get; set; }

    public List<UniteInventoryItemDto> Items { get; set; } = [];
    public string? Note { get; set; }
}

/// <summary>One item in the 0 · UNITE Home grid (model, generated object, behaviour, training run, published brain, or AI skill).</summary>
public sealed class UniteInventoryItemDto
{
    public string Category { get; set; } = "";
    public string CategoryLabel { get; set; } = "";
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string ModelId { get; set; } = "";
    public string BehaviourId { get; set; } = "";
    public string PolicySha256 { get; set; } = "";
    public string? ParentSha256 { get; set; }
    public string? Skill { get; set; }
    public bool InStore { get; set; }

    /// <summary>
    /// The brain in the shared brain store that belongs to this row: the brain's own name on a brain row, the latest
    /// Complete version's brain on a behaviour row, the brain a run produced on a run row. Empty when there is none.
    /// </summary>
    public string PublishedBrain { get; set; } = "";

    /// <summary>The policy hash of <see cref="PublishedBrain"/>, to tell whether this row's own brain is the published one.</summary>
    public string PublishedSha256 { get; set; } = "";

    /// <summary>True when <see cref="PublishedBrain"/> has a copy in The Playground.</summary>
    public bool InPlayground { get; set; }

    public string Status { get; set; } = "";

    /// <summary>Severity badge tone slug: <c>good</c>, <c>info</c>, <c>warn</c>, <c>bad</c> or <c>muted</c>.</summary>
    public string Tone { get; set; } = "muted";

    /// <summary>10-corner eval pass/fail map when available (for inline corner dots and corner-targeted 3D playback).</summary>
    public Dictionary<string, bool> Corners { get; set; } = [];

    /// <summary>Optional non-blocking bonus hardening check pass/fail map when evaluated.</summary>
    public Dictionary<string, bool> BonusCorners { get; set; } = [];

    /// <summary>True when this behaviour is configured to use extra training hours for push &amp; shove hardening.</summary>
    public bool HardenExtraTime { get; set; }

    /// <summary>Ordered inheritance chain of ancestor behaviour/skill names from root base to direct parent (e.g. Stand → Walk for Run).</summary>
    public List<string> BaseBehaviours { get; set; } = [];

    /// <summary>Optional explicit parent skill override (null = auto, "none" = from scratch, or a skill id).</summary>
    public string? ParentSkill { get; set; }

    /// <summary>True when other behaviours on the same model inherit from this behaviour (e.g. Stand or Walk).</summary>
    public bool IsBaseSkill { get; set; }

    /// <summary>True when this behaviour is trained from scratch (recovery skill like Get Up or explicit "none").</summary>
    public bool FromScratch { get; set; }

    /// <summary>Names of behaviours on the same model that inherit directly from this behaviour.</summary>
    public List<string> ChildBehaviours { get; set; } = [];

    /// <summary>Live training metrics for active/recent runs.</summary>
    public string TrainingTarget { get; set; } = "";
    public double? ProgressPercent { get; set; }
    public long? EnvSteps { get; set; }
    public double? EpisodeSeconds { get; set; }
    public double? FallsPerMinute { get; set; }
    public double? EtaMinutes { get; set; }

    /// <summary>Wall-clock training duration in seconds for the latest finished run (from speed.json or session timestamps).</summary>
    public double? TrainingDurationSeconds { get; set; }

    public List<string> DeployedTo { get; set; } = [];
    public Dictionary<string, string> DeployedShas { get; set; } = [];
    /// <summary>Explicit integer version number (v1, v2, ...) for models (1 + skin refinements/updates) and behaviors/brains.</summary>
    public int Version { get; set; }
    /// <summary>Per-repo deployed version number so UNITE and target projects know when an export is behind.</summary>
    public Dictionary<string, int> DeployedVersions { get; set; } = [];
    /// <summary>Repos where this model or behavior is deployed at an older version or stale hash.</summary>
    public List<string> OutdatedIn { get; set; } = [];
    /// <summary>Headless-Blender / skinned mesh detail level (0 = primitive shapes only, 1+ = skinned mesh level).</summary>
    public int MeshDetailLevel { get; set; }
    public bool CloudMeshAhead { get; set; }
    public string Where { get; set; } = "";
    public string Details { get; set; } = "";
    public DateTimeOffset? UpdatedAt { get; set; }
    public string? Href { get; set; }
    public string? ActionLabel { get; set; }
}

/// <summary>
/// Badge text and severity tone for a training run row. Finished runs whose evaluated test conditions all failed
/// (e.g. 0/7) get a warning "No pass" badge rather than green "Finished" so passing runs stand out immediately.
/// </summary>
public static class UniteRunStatus
{
    public static (string Status, string Tone) Resolve(string state, double? progressPercent,
        IReadOnlyDictionary<string, bool>? corners)
    {
        if (state == SessionStates.Running)
        {
            var label = progressPercent is { } pct
                ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Running · {pct:0}%")
                : SessionStates.Label(state);
            return (label, "info");
        }

        if (state == SessionStates.Finished)
        {
            if (corners is { Count: > 0 } && corners.Values.All(pass => !pass))
                return ("No pass", "warn");
            return ("Finished", "good");
        }

        return state switch
        {
            SessionStates.Stopped => ("Stopped", "warn"),
            SessionStates.Failed => ("Failed", "bad"),
            _ => (SessionStates.Label(state), "muted"),
        };
    }

    /// <summary>
    /// Badge text and severity tone for a behaviour row: distinguishes a failed run with no evaluated candidate
    /// (such as a Spot VM reclaim) from generic "In progress".
    /// </summary>
    public static (string Status, string Tone) ResolveBehaviour(
        bool retired,
        bool hasRunning,
        string behaviourStatus,
        string? latestSessionState,
        string? latestSessionNote,
        bool hasCandidate)
    {
        if (retired)
            return ("Retired", "muted");
        if (hasRunning)
            return ("Training now", "info");
        if (behaviourStatus == BehaviourStatuses.Complete)
            return ("Complete", "good");
        if (behaviourStatus == BehaviourStatuses.InProgress)
        {
            if (!hasCandidate && latestSessionState == SessionStates.Failed)
            {
                var spot = !string.IsNullOrWhiteSpace(latestSessionNote)
                    && latestSessionNote.Contains("Spot reclaim", StringComparison.OrdinalIgnoreCase);
                return (spot ? "Failed · Spot reclaimed" : "Failed", "bad");
            }
            return ("In progress", "warn");
        }
        return ("Not trained", "muted");
    }
}
