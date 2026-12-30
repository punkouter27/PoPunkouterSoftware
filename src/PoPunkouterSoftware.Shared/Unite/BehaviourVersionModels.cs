namespace PoPunkouterSoftware.Shared;

/// <summary>
/// A Complete version: frozen when the owner marked a result Complete (PRD D3, rules 3–5). Never edited or deleted;
/// <see cref="Version"/> counts up per behaviour and is never reused.
/// </summary>
public sealed class BehaviourVersionDto
{
    public int Version { get; set; }
    public string PolicySha256 { get; set; } = "";

    /// <summary>The name it has in the shared brain store (<c>&lt;behaviour&gt;_v&lt;N&gt;</c>).</summary>
    public string BrainName { get; set; } = "";
    public string RunId { get; set; } = "";
    public string Target { get; set; } = TrainingTargets.Cloud;

    /// <summary>The requirements it was approved against, frozen.</summary>
    public string Requirements { get; set; } = "";
    public DateTimeOffset ApprovedAt { get; set; }

    /// <summary>The version this one improved, when it came from Improve.</summary>
    public int? ImprovedFrom { get; set; }

    /// <summary>The result as it was checked (tier, environments, contract checks) when it was approved.</summary>
    public BehaviourCandidateDto Result { get; set; } = new();

    /// <summary>The run report page (R45), relative to the site, when it was written.</summary>
    public string? ReportPath { get; set; }
}

/// <summary>Body of <c>POST /api/global/behaviours/{id}/complete</c>.</summary>
public sealed class BehaviourCompleteRequest
{
    public string PolicySha256 { get; set; } = "";

    /// <summary>
    /// When true, allows publishing a conforming <c>smoke</c>/<c>dev</c> brain whose U1–U7 contract checks all pass
    /// even when U8 (10-corner eval) or U9 (release portability) has not passed yet, so it can be tried in THE PLAYGROUND.
    /// </summary>
    public bool AllowDraft { get; set; }
}

/// <summary>Body of <c>POST /api/global/behaviours/{id}/improve</c>: what the next version must do.</summary>
public sealed class BehaviourImproveRequest
{
    public string Requirements { get; set; } = "";
}

/// <summary>Body of <c>POST /api/global/behaviours/adopt-improve</c>: adopt a CLI-published brain as v1 and open v2 for improvement.</summary>
public sealed class BehaviourAdoptImproveRequest
{
    public string Creature { get; set; } = "";
    public string Skill { get; set; } = "";
    public string BrainName { get; set; } = "";
    public string PolicySha256 { get; set; } = "";
    public string Requirements { get; set; } = "";
}
