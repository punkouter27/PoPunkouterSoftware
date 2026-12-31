using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Auto-publishes any 100%-passing candidate (5/5 virtual or 10/10 physical checks) as Complete automatically,
/// without requiring manual "Mark Complete" clicks or Software Factory AutoCreate mode.
/// </summary>
public sealed class BehaviourAutoPublisher(
    UniteBehaviourStore store,
    BehaviourPublisher publisher,
    PlaygroundStore playground,
    LocalTrainingService local,
    UniteFactoryCloudStore factoryCloud,
    TimeProvider clock,
    FactoryCheckRunner checks,
    IHubContext<RefreshHub> hub,
    ILogger<BehaviourAutoPublisher> logger)
{
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.Ordinal);

    /// <summary>True when auto-completion of passing candidates is allowed (always enabled when publisher is available).</summary>
    public Task<bool> IsFactoryGoAsync(CancellationToken ct) => Task.FromResult(publisher.IsAvailable);

    /// <summary>
    /// True when <paramref name="candidate"/> was already published as a previous version or produced before the
    /// current Improve cycle opened — preventing Improve from immediately re-publishing the prior version's brain.
    /// </summary>
    public static bool IsStaleForAutoPublish(
        UniteBehaviourRecord record,
        BehaviourCandidateDto candidate,
        IReadOnlyList<BehaviourVersionDto> versions)
    {
        if (versions.Any(v => string.Equals(v.PolicySha256, candidate.PolicySha256, StringComparison.OrdinalIgnoreCase)))
            return true;

        if (record.BasedOnVersion is not null || (record.Status == BehaviourStatuses.InProgress && record.LatestVersion is > 0))
        {
            if (candidate.ProducedAt < record.UpdatedAt)
                return true;
            if (versions.Count > 0 && candidate.ProducedAt <= versions.Max(v => v.ApprovedAt))
                return true;
        }

        return false;
    }

    /// <summary>Schedules a non-blocking auto-publish check for <paramref name="behaviourId"/> / <paramref name="policySha256"/>.</summary>
    public void TryAutoPublishInBackground(string behaviourId, string policySha256)
    {
        if (!publisher.IsAvailable || string.IsNullOrWhiteSpace(behaviourId) || string.IsNullOrWhiteSpace(policySha256))
            return;
        if (!_inFlight.TryAdd(behaviourId, 0))
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (!publisher.IsAvailable)
                    return;

                var (_, record, etag) = await store.GetAsync(behaviourId, CancellationToken.None);
                if (record is null || record.Retired || record.Status == BehaviourStatuses.Complete)
                    return;

                var candidate = (await store.ListCandidatesAsync(behaviourId, CancellationToken.None))?
                    .Where(c => string.Equals(c.PolicySha256, policySha256, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(c => c.MeetsContract)
                    .ThenByDescending(c => c.ProducedAt)
                    .FirstOrDefault();
                if (candidate is not { MeetsContract: true }
                    || BehaviourVersioning.CompleteProblem(record, candidate, allowDraft: false) is not null)
                {
                    return;
                }

                var versions = await store.ListVersionsAsync(behaviourId, CancellationToken.None) ?? [];
                // Never auto-complete an Improve cycle from an already-published or pre-Improve candidate:
                // only a newly trained policy produced after Improve was opened can become the next version.
                if (IsStaleForAutoPublish(record, candidate, versions))
                    return;

                var next = BehaviourVersioning.NextVersion(record);
                var published = await publisher.PublishAsync(record, candidate, next, versions.FirstOrDefault(), CancellationToken.None);
                if (!published.Ok)
                {
                    logger.LogWarning("GO-mode auto-publish failed for {BehaviourId} ({Sha}): {Output}", behaviourId, policySha256, published.Output);
                    return;
                }

                var now = clock.GetUtcNow();
                var version = BehaviourVersioning.Freeze(record, candidate, now, published.ReportPath);
                if (await store.AddVersionAsync(behaviourId, version, CancellationToken.None) != UniteBehaviourWrite.Ok)
                    return;

                await store.ReplaceAsync(BehaviourVersioning.Completed(record, version, now), etag, CancellationToken.None);
                if (factoryCloud.IsEnabled)
                    await factoryCloud.RemovePriorityBehaviourAsync(record.Id, record.Creature, record.Skill, now, CancellationToken.None);
                if (local.RepoRoot is { } root)
                    FactoryPriorities.RemoveBehaviour(root, record.Id, record.Creature, record.Skill, now);
                checks.CheckSoon();
                _ = playground.ExportBrainAsync(version.BrainName, CancellationToken.None);
                _ = hub.Clients.All.SendAsync("TrainingUpdated", new { behaviourId, version = version.BrainName, autoPublished = true });
                logger.LogInformation("GO-mode auto-published {BehaviourId} v{Version} as {Brain}", behaviourId, next, version.BrainName);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "GO-mode auto-publish threw for {BehaviourId}", behaviourId);
            }
            finally
            {
                _inFlight.TryRemove(behaviourId, out _);
            }
        }, CancellationToken.None);
    }
}
