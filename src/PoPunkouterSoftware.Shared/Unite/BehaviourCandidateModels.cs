namespace PoPunkouterSoftware.Shared;

/// <summary>
/// The UNITE contract requirements a result must meet before it can be marked Complete (U1–U11 in docs/architecture.md), in plain words.
/// U1–U9 are read off the finished run's sidecar, card and 10-environment results; U10 (shared brain store) and U11
/// (run report) are done by Mark Complete itself, so they read "at Complete" until then.
/// </summary>
public static class ContractChecks
{
    public sealed record Check(string Id, string Label, string Rule);

    public static readonly IReadOnlyList<Check> All =
    [
        new("U1", "Trained on its model's own contract", "R1, R24"),
        new("U2", "Speaks the shared interface (131 in, 28 out, same interface hash)", "R6, R7, R11, R13"),
        new("U3", "Plain brain file: plain MLP, pinned opset, no normalisation inside", "R9"),
        new("U4", "Has its sidecar (hashes, opset, MuJoCo version, provenance)", "R10"),
        new("U5", "Brain matches the trainer (ONNX vs trainer actions ≤ 1e-5)", "R12"),
        new("U6", "Trained in the current real-Earth envelope", "R35–R38"),
        new("U7", "Has its training card and log", "R39"),
        new("U8", "Held up in all 10 environments", "R40"),
        new("U9", "Ready: passes the gate of its scope (release tier, ≥ 10M steps)", "R41, R42"),
        new("U10", "Stored in the shared brain store", "R44"),
        new("U11", "Has a plain-language run report", "R45"),
    ];

    public const string Pass = "pass";
    public const string Fail = "fail";

    /// <summary>Done by Mark Complete (U10, U11): not a reason to refuse it.</summary>
    public const string AtComplete = "at-complete";
}

/// <summary>One requirement's result for one candidate.</summary>
public sealed class ContractCheckDto
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string Rule { get; set; } = "";

    /// <summary><see cref="ContractChecks.Pass"/>, <see cref="ContractChecks.Fail"/> or <see cref="ContractChecks.AtComplete"/>.</summary>
    public string State { get; set; } = ContractChecks.Fail;
    public string? Reason { get; set; }
}

/// <summary>A finished run's brain: what the owner watches and may mark Complete.</summary>
public sealed class BehaviourCandidateDto
{
    public string PolicySha256 { get; set; } = "";
    public string RunId { get; set; } = "";
    public string Target { get; set; } = TrainingTargets.Cloud;
    public DateTimeOffset ProducedAt { get; set; }

    /// <summary>UNITE's tier from the card: smoke, dev, release or robot.</summary>
    public string Tier { get; set; } = "";
    public bool Portable { get; set; }

    /// <summary>Where the brain may run (UNITE v4): "portable", "posture" or "app"; null in a result stored before v4 (then <see cref="Portable"/> says it).</summary>
    public string? Scope { get; set; }

    /// <summary>The brain passes the gate of its scope.</summary>
    public bool? Ready { get; set; }
    public bool RobotReady { get; set; }
    public long EnvSteps { get; set; }

    /// <summary>Each of the 10 environments: true = held up (passed), false = failed.</summary>
    public Dictionary<string, bool> Corners { get; set; } = [];

    /// <summary>Optional non-blocking bonus hardening checks (e.g. heavy/rapid shoves, tipping knocks, combo terrain).</summary>
    public Dictionary<string, bool> BonusCorners { get; set; } = [];
    public List<ContractCheckDto> Checks { get; set; } = [];

    /// <summary>True when every check that must pass before Complete (U1–U9) passed.</summary>
    public bool MeetsContract { get; set; }

    /// <summary>The UNITE contract major (R46) the brain was built for; null in a snapshot crawled before it was recorded.</summary>
    public int? ContractMajor { get; set; }

    /// <summary>The major of its model's contract now; the 3D viewer plays the brain only when the two match.</summary>
    public int? CurrentContractMajor { get; set; }

    /// <summary>
    /// The UNITE MAJOR.MINOR of the tools that trained it (the sidecar's <c>unite_version</c>, e.g. "v3.1"); null for a
    /// brain trained before the minor was recorded (2026-12-03), which means v3.0 or earlier.
    /// </summary>
    public string? UniteVersion { get; set; }
}
