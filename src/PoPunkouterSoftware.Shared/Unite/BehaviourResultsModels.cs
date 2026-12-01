namespace PoPunkouterSoftware.Shared;

/// <summary>
/// Where "Export to repo" may put a brain from the shared brain store: only the UNITE consumer repos, each with its own
/// brain folder. The client sends a repo name; the folder comes from this list, never from the request.
/// </summary>
public static class BrainExportTargets
{
    /// <summary>A consumer repo and the folder (relative to it, forward slashes) where <c>brains.py fetch</c> writes.</summary>
    public sealed record Target(string Repo, string Folder);

    public static readonly IReadOnlyList<Target> All =
    [
        new("PoBoxUnreal", "data/models"),
        new("PoRaceUnreal", "data/models"),
        new("PoSlapUnreal", "data/models"),

        // PoRobotTrain loads UNITE brains trained elsewhere from logs/unite/<name>/ (docs/agent_reference.md), git-ignored.
        new("PoRobotTrain", "logs/unite"),
    ];

    /// <summary>The target named exactly <paramref name="repo"/> (case-sensitive, as the folders are named), or null.</summary>
    public static Target? Find(string? repo) =>
        string.IsNullOrEmpty(repo) ? null : All.FirstOrDefault(t => string.Equals(t.Repo, repo, StringComparison.Ordinal));

    /// <summary>
    /// The absolute brain folder for <paramref name="repo"/> beside this repo in <paramref name="workspaceRoot"/>, or null when
    /// the repo is not a target. The path is built only from the list above, and checked to stay inside that repo.
    /// </summary>
    public static string? ResolveFolder(string workspaceRoot, string? repo)
    {
        if (Find(repo) is not { } target || string.IsNullOrWhiteSpace(workspaceRoot))
            return null;

        var repoRoot = Path.GetFullPath(Path.Combine(workspaceRoot, target.Repo));
        var folder = Path.GetFullPath(Path.Combine([repoRoot, .. target.Folder.Split('/')]));
        return folder.StartsWith(repoRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? folder : null;
    }
}

/// <summary>Body of <c>POST /api/global/brains/{name}/export-to-repo</c>: the target repo's name, nothing else.</summary>
public sealed class BrainExportRequest
{
    public string Repo { get; set; } = "";
}

/// <summary>A repo "Export to repo" can write to, as the Results page lists it.</summary>
public sealed class BrainExportTargetDto
{
    public string Repo { get; set; } = "";
    public string Folder { get; set; } = "";
}

/// <summary><c>GET /api/global/results</c>: every finished brain across the behaviours, newest first.</summary>
public sealed class BehaviourResultsDto
{
    public DateTimeOffset Generated { get; set; }
    public List<BehaviourResultDto> Results { get; set; } = [];

    /// <summary>True on the PC: Mark Complete publishes to the shared brain store from there.</summary>
    public bool CanComplete { get; set; }

    /// <summary>True on the PC: Export to repo writes into the repos beside this one.</summary>
    public bool CanExport { get; set; }
    public List<BrainExportTargetDto> Targets { get; set; } = [];

    /// <summary>Why the list may be short (the behaviour table unreachable, logs this host cannot read).</summary>
    public string? Note { get; set; }
}

/// <summary>One finished brain: a Complete version, or a finished run's candidate not yet marked Complete.</summary>
public sealed class BehaviourResultDto
{
    public string BehaviourId { get; set; } = "";
    public string BehaviourTitle { get; set; } = "";
    public string Creature { get; set; } = "";
    public string Skill { get; set; } = "";

    /// <summary>The behaviour's status (<see cref="BehaviourStatuses"/>), for whether Mark Complete applies.</summary>
    public string BehaviourStatus { get; set; } = BehaviourStatuses.NotTrained;

    /// <summary>The Complete version number, or null for a candidate.</summary>
    public int? Version { get; set; }

    /// <summary>The brain store name (<c>&lt;behaviour&gt;_v&lt;N&gt;</c>), for a Complete version.</summary>
    public string? BrainName { get; set; }

    /// <summary>True when <see cref="BrainName"/> is in the shared brain store index, so it can be exported.</summary>
    public bool InStore { get; set; }

    /// <summary>The brain as it was checked: tier, 10 environments, contract checks, env steps, run.</summary>
    public BehaviourCandidateDto Result { get; set; } = new();

    /// <summary>The requirements it was approved against (a version) or is being trained for (a candidate).</summary>
    public string Requirements { get; set; } = "";
    public DateTimeOffset FinishedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }

    /// <summary>The run's wall-clock training time, from its session, when known.</summary>
    public double? DurationMinutes { get; set; }
    public double? FinalReturn { get; set; }
    public double? FallsPerMinute { get; set; }
    public double? EpisodeSeconds { get; set; }

    /// <summary>Mean return over training, at most <c>BehaviourProgress.CurvePoints</c> points; empty when the log is not readable here.</summary>
    public List<double> Curve { get; set; } = [];

    /// <summary>True when this candidate may be marked Complete now (it meets the contract and the behaviour is In progress).</summary>
    public bool CanMarkComplete { get; set; }
    public string? ReportPath { get; set; }
}
