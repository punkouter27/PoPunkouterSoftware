using PoPunkouterSoftware.Api;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Integration;

public sealed class BehaviourAutoPublisherTests
{
    [Fact]
    public void IsStaleForAutoPublish_RejectsAlreadyPublishedAndPreImproveCandidates()
    {
        var t0 = new DateTimeOffset(2026, 12, 30, 22, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddMinutes(10);
        var t2 = t0.AddMinutes(25);

        var v1 = new BehaviourVersionDto
        {
            Version = 1,
            PolicySha256 = "aaa111",
            BrainName = "racing_panther_run_v1",
            ApprovedAt = t0.AddMinutes(1),
        };
        var improving = new UniteBehaviourRecord
        {
            Id = "racing_panther_run",
            Title = "Run",
            Creature = "racing_panther",
            Skill = "run",
            Status = BehaviourStatuses.InProgress,
            LatestVersion = 1,
            BasedOnVersion = 1,
            UpdatedAt = t1,
        };

        // Same hash as v1 -> stale even if timestamp were newer.
        var duplicateHash = new BehaviourCandidateDto { PolicySha256 = "aaa111", ProducedAt = t2, MeetsContract = true };
        BehaviourAutoPublisher.IsStaleForAutoPublish(improving, duplicateHash, [v1]).Should().BeTrue();

        // Different hash, but produced BEFORE Improve was opened -> stale.
        var oldCandidate = new BehaviourCandidateDto { PolicySha256 = "bbb222", ProducedAt = t0.AddMinutes(5), MeetsContract = true };
        BehaviourAutoPublisher.IsStaleForAutoPublish(improving, oldCandidate, [v1]).Should().BeTrue();

        // Brand-new hash produced AFTER Improve was opened -> fresh and eligible!
        var freshCandidate = new BehaviourCandidateDto { PolicySha256 = "ccc333", ProducedAt = t2, MeetsContract = true };
        BehaviourAutoPublisher.IsStaleForAutoPublish(improving, freshCandidate, [v1]).Should().BeFalse();

        // First-ever version (BasedOnVersion is null, no prior versions) -> fresh!
        var firstVersionRecord = improving with { LatestVersion = null, BasedOnVersion = null };
        BehaviourAutoPublisher.IsStaleForAutoPublish(firstVersionRecord, oldCandidate, []).Should().BeFalse();

        // In-progress with LatestVersion > 0 (even if BasedOnVersion was cleared) still rejects pre-reopen candidate.
        var reopenedWithoutBasedOn = improving with { BasedOnVersion = null };
        BehaviourAutoPublisher.IsStaleForAutoPublish(reopenedWithoutBasedOn, oldCandidate, [v1]).Should().BeTrue();

        // CancelImprove restores an open Improve cycle back to Complete on its existing LatestVersion.
        var (cancelled, cancelProblem) = BehaviourVersioning.CancelImprove(improving, t2);
        cancelProblem.Should().BeNull();
        cancelled.Should().NotBeNull();
        cancelled!.Status.Should().Be(BehaviourStatuses.Complete);
        cancelled.LatestVersion.Should().Be(1);
        cancelled.BasedOnVersion.Should().BeNull();
        cancelled.Queued.Should().BeFalse();

        // Cannot cancel when already Complete or when no published version exists.
        BehaviourVersioning.CancelImprove(cancelled, t2).Record.Should().BeNull();
        BehaviourVersioning.CancelImprove(firstVersionRecord, t2).Record.Should().BeNull();
    }
}
