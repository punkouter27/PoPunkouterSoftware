using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Mark Complete and Improve (docs/architecture.md, R1 behaviour workshop, PRD D3/D4), with no I/O. The owner decides a result is good; these rules
/// decide whether it is allowed (the UNITE contract) and what changes.
/// </summary>
public static class BehaviourVersioning
{
    /// <summary>Checks waived when <c>allowDraft</c> is set (conforming smoke/dev brains published for THE PLAYGROUND).</summary>
    private static readonly HashSet<string> DraftWaivedChecks = new(StringComparer.OrdinalIgnoreCase) { "U8", "U9" };

    /// <summary>Why <paramref name="candidate"/> cannot become the next version of <paramref name="b"/>, or null.</summary>
    public static string? CompleteProblem(UniteBehaviourRecord b, BehaviourCandidateDto? candidate, bool allowDraft = false)
    {
        if (b.Retired)
            return $"{b.Title} is retired.";
        if (b.Status != BehaviourStatuses.InProgress)
            return b.Status == BehaviourStatuses.Complete
                ? $"{b.Title} is already Complete (v{b.LatestVersion}). Improve it to work on the next version."
                : $"{b.Title} has no training result yet.";
        if (candidate is null)
            return "That result is not one of this behaviour's finished runs.";
        if (!candidate.MeetsContract)
        {
            var blocking = candidate.Checks
                .Where(c => c.State == ContractChecks.Fail && (!allowDraft || !DraftWaivedChecks.Contains(c.Id)))
                .Select(c => $"{c.Id} {c.Label}: {c.Reason}")
                .ToList();
            if (!allowDraft || candidate.Checks.Count == 0 || blocking.Count > 0)
            {
                var failed = blocking.Count > 0
                    ? blocking
                    : candidate.Checks.Where(c => c.State == ContractChecks.Fail).Select(c => $"{c.Id} {c.Label}: {c.Reason}").ToList();
                return "This result does not meet the UNITE contract yet, so it cannot be Complete:\n" + string.Join("\n", failed);
            }
        }

        return null;
    }

    /// <summary>The next version number: one more than the newest, starting at 1.</summary>
    public static int NextVersion(UniteBehaviourRecord b) => (b.LatestVersion ?? 0) + 1;

    /// <summary>The shared-store name of a version, e.g. <c>r1_walk_v3</c>.</summary>
    public static string BrainName(string behaviourId, int version) => $"{behaviourId}_v{version}";

    /// <summary>The frozen version for <paramref name="candidate"/>.</summary>
    public static BehaviourVersionDto Freeze(UniteBehaviourRecord b, BehaviourCandidateDto candidate, DateTimeOffset now, string? reportPath) => new()
    {
        Version = NextVersion(b),
        PolicySha256 = candidate.PolicySha256,
        BrainName = BrainName(b.Id, NextVersion(b)),
        RunId = candidate.RunId,
        Target = candidate.Target,
        Requirements = b.Requirements,
        ApprovedAt = now,
        ImprovedFrom = b.BasedOnVersion,
        Result = candidate,
        ReportPath = reportPath,
    };

    /// <summary>The behaviour once <paramref name="version"/> is Complete.</summary>
    public static UniteBehaviourRecord Completed(UniteBehaviourRecord b, BehaviourVersionDto version, DateTimeOffset now) =>
        b with { Status = BehaviourStatuses.Complete, LatestVersion = version.Version, BasedOnVersion = null, UpdatedAt = now };

    /// <summary>
    /// Improve: back to In progress with new requirements for the next version, training from the Complete version's
    /// checkpoint. The Complete version stays listed and exportable until the next one is Complete.
    /// </summary>
    public static (UniteBehaviourRecord? Record, string? Problem) Improve(UniteBehaviourRecord b, string requirements, DateTimeOffset now)
    {
        if (b.Retired)
            return (null, $"{b.Title} is retired.");
        if (b.Status != BehaviourStatuses.Complete || b.LatestVersion is null)
            return (null, $"Only a Complete behaviour can be improved; {b.Title} is {BehaviourStatuses.Label(b.Status)}.");
        if (string.IsNullOrWhiteSpace(requirements))
            return (null, "Say what the next version must do.");
        if (requirements.Length > UniteBehaviourEditRequestValidator.MaxRequirements)
            return (null, $"Keep the requirements to {UniteBehaviourEditRequestValidator.MaxRequirements} characters.");

        return (b with
        {
            Status = BehaviourStatuses.InProgress,
            Requirements = requirements.Trim(),
            BasedOnVersion = b.LatestVersion,
            Queued = true,
            UpdatedAt = now,
        }, null);
    }

    /// <summary>
    /// Cancels an open Improve cycle, restoring the behaviour to <c>Complete</c> on its existing <see cref="UniteBehaviourRecord.LatestVersion"/>.
    /// </summary>
    public static (UniteBehaviourRecord? Record, string? Problem) CancelImprove(UniteBehaviourRecord b, DateTimeOffset now)
    {
        if (b.Retired)
            return (null, $"{b.Title} is retired.");
        if (b.Status != BehaviourStatuses.InProgress || b.LatestVersion is not > 0)
            return (null, $"{b.Title} does not have an open Improve cycle to cancel.");

        return (b with
        {
            Status = BehaviourStatuses.Complete,
            BasedOnVersion = null,
            Queued = false,
            UpdatedAt = now,
        }, null);
    }
}
