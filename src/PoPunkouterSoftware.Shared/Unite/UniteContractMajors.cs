namespace PoPunkouterSoftware.Shared;

/// <summary>
/// UNITE contract majors (RULES.md R46): a brain loads only under the major it was built for, so a brain built for an
/// older major is shown as "re-certify to play" and never offered to the 3D viewer. The crawler
/// (<c>scripts/global/build_global_data.py</c>) and the viewer's worker (<c>js/unite/unite-worker.js</c>) apply the
/// same rule: the sidecar's <c>contract_version</c>, else its MuJoCo pin (4.0.0 = v1; 4.1.0 = v3, the newest major on that pin), else v1.
/// </summary>
public static class UniteContractMajors
{
    private static readonly Dictionary<string, int> MajorByMujoco = new(StringComparer.Ordinal)
    {
        ["4.0.0"] = 1,
        ["4.1.0"] = 3, // v2 and v3 share MuJoCo 4.1.0; both record contract_version, so a pin-only sidecar is the older-looking one
    };

    /// <summary>The major a sidecar says its brain was built for.</summary>
    public static int FromSidecar(int? contractVersion, string? mujoco) =>
        contractVersion is > 0 ? contractVersion.Value
        : mujoco is not null && MajorByMujoco.TryGetValue(mujoco, out var major) ? major
        : 1;

    /// <summary>True when the brain can play under the body's contract (unknown on either side counts as playable).</summary>
    public static bool Plays(int? brainMajor, int? contractMajor) =>
        brainMajor is null || contractMajor is null || brainMajor == contractMajor;

    /// <summary>
    /// The badge for a brain that cannot play: "Built for UNITE v3 — re-certify to play". The fix is
    /// <c>recheck_brains.py migrate</c> (a re-certification under the current major); retraining is the fallback.
    /// </summary>
    public static string RetrainText(int brainMajor) => $"Built for UNITE v{brainMajor} — re-certify to play";

    /// <summary><see cref="RetrainText"/> when the brain cannot play under the contract, else null.</summary>
    public static string? Problem(int? brainMajor, int? contractMajor) =>
        Plays(brainMajor, contractMajor) ? null : RetrainText(brainMajor!.Value);
}
