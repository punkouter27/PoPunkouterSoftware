namespace PoPunkouterSoftware.Shared;

/// <summary>
/// <c>brains.json</c> (crawler step <c>brains</c>, <c>scripts/global/build_brains.py</c>) and
/// <c>/api/global/brains</c>: the UNITE brain store index (R44), the UNITE run folders found on the
/// PC, and the R1 skills backlog with each skill's status computed by the crawl.
/// </summary>
public sealed class GlobalBrainsDto
{
    public DateTimeOffset? Generated { get; set; }

    /// <summary>The entries of <c>docs/unite/brains.json</c> at crawl time (blob path left out).</summary>
    public List<GlobalStoreBrainDto> Brains { get; set; } = [];

    /// <summary>UNITE sidecars found in the run folders <c>unite_skills.json</c> names, newest first.</summary>
    public List<GlobalBrainRunDto> Runs { get; set; } = [];

    /// <summary>The R1 skills backlog (<c>config/unite_skills.json</c>), most important first.</summary>
    public List<GlobalUniteSkillDto> Skills { get; set; } = [];

    /// <summary>Po git repos from the fleet crawl: where "Copy into repo" may put a brain. Filled by the API.</summary>
    public List<string> TargetRepos { get; set; } = [];
}

public sealed class GlobalStoreBrainDto
{
    public string Name { get; set; } = "";

    /// <summary>The repo (or <c>UNITE</c>) that trained it.</summary>
    public string App { get; set; } = "";
    public string Creature { get; set; } = "";
    public string? Skill { get; set; }

    /// <summary>The tier: dev, release, robot, smoke or legacy.</summary>
    public string Status { get; set; } = "";
    public bool Portable { get; set; }

    /// <summary>UNITE v4: portable / posture / app, and whether it passed that scope's gate; null in a v3 index entry (read <see cref="Portable"/>).</summary>
    public string? Scope { get; set; }
    public bool? Ready { get; set; }
    public bool RobotReady { get; set; }
    public string PolicySha256 { get; set; } = "";
    public int? EnvelopeVersion { get; set; }
    public string? Published { get; set; }
    public string? Note { get; set; }
    public List<string> Files { get; set; } = [];

    /// <summary>10-corner envelope eval, when the brain's run folder is on the PC; null when unknown.</summary>
    public int? CornersPassed { get; set; }
    public int? CornersTotal { get; set; }
    public List<string> FailingCorners { get; set; } = [];

    /// <summary>The local sidecar the corner counts came from (workspace-relative), when found.</summary>
    public string? RunPath { get; set; }

    /// <summary>The UNITE contract major (R46) the brain was built for; null in a snapshot crawled before it was recorded.</summary>
    public int? ContractMajor { get; set; }

    /// <summary>The major of its creature's contract now; a brain of another major is refused by every v2 loader.</summary>
    public int? CurrentContractMajor { get; set; }

    /// <summary>Published from the Azure site: listed in the brain store's own index, not yet in git's brains.json.</summary>
    public bool Cloud { get; set; }
}

public sealed class GlobalBrainRunDto
{
    public string Path { get; set; } = "";
    public string Repo { get; set; } = "";
    public string Name { get; set; } = "";
    public string Creature { get; set; } = "";
    public string? Skill { get; set; }
    public string Tier { get; set; } = "";
    public bool Portable { get; set; }
    public bool RobotReady { get; set; }
    public string PolicySha256 { get; set; } = "";
    public int? CornersPassed { get; set; }
    public int? CornersTotal { get; set; }
    public List<string> FailingCorners { get; set; } = [];

    /// <summary>True when the same policy hash is in the brain store.</summary>
    public bool InStore { get; set; }
    public string? Modified { get; set; }
}

public sealed class GlobalUniteSkillDto
{
    public string Id { get; set; } = "";
    public string Creature { get; set; } = "";
    public string Skill { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public int Importance { get; set; }

    /// <summary>
    /// True for a skill of the hand-edited backlog (<c>config/unite_skills.json</c>); false for a creature + skill the
    /// crawl found a brain or run for that the backlog does not list (any non-R1 model). Only backlog skills are seeded
    /// as behaviours; both give a behaviour its brain evidence. A snapshot from before the field reads as backlog.
    /// </summary>
    public bool Backlog { get; set; } = true;

    /// <summary>Trainer jobs, each marked <c>local</c> (train_jobs.json), <c>cloud</c> (cloud_jobs.json) or <c>missing</c>.</summary>
    public List<GlobalUniteSkillJobDto> Jobs { get; set; } = [];

    /// <summary>none, dev, release, portable or robot-ready.</summary>
    public string Status { get; set; } = "none";

    /// <summary>The evidence the status rests on; null when there is none.</summary>
    public GlobalUniteSkillEvidenceDto? Best { get; set; }
    public string NextAction { get; set; } = "";
    public int StoreBrains { get; set; }
    public int LocalRuns { get; set; }
}

public sealed class GlobalUniteSkillJobDto
{
    public string Id { get; set; } = "";
    public string Catalog { get; set; } = "missing";
}

public sealed class GlobalUniteSkillEvidenceDto
{
    public string Name { get; set; } = "";
    public string PolicySha256 { get; set; } = "";

    /// <summary><c>store</c> (brains.json) or <c>run</c> (a run folder on the PC, not published).</summary>
    public string Source { get; set; } = "";
    public string Tier { get; set; } = "";
    public bool Portable { get; set; }
    public bool RobotReady { get; set; }
    public bool InStore { get; set; }
    public int? CornersPassed { get; set; }
    public int? CornersTotal { get; set; }
    public List<string> FailingCorners { get; set; } = [];
    public string? Path { get; set; }
    public string? Date { get; set; }
}
