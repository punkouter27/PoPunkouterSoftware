using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Auto-publishes a 100%-passing candidate as Complete when Software Factory is in GO mode
/// (<c>Paused == false &amp;&amp; AutoCreate == true</c>). Manual runs wait for the owner to click Mark Complete in 3D Watch.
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

    /// <summary>True when Software Factory is in GO mode (unpaused with automated creation/completion enabled).</summary>
    public async Task<bool> IsFactoryGoAsync(CancellationToken ct)
    {
        try
        {
            FactoryControls.Snapshot? controls = null;
            if (local.RepoRoot is { } root)
                controls = FactoryControls.Read(root);
            else if (factoryCloud.IsEnabled && await factoryCloud.ReadControlsAsync(ct) is { } node)
                controls = FactoryControls.Parse(node);
            return controls is { Paused: false, AutoCreate: true };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not determine Software Factory GO state for auto-publish");
            return false;
        }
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
                if (!await IsFactoryGoAsync(CancellationToken.None))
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
                if (local.RepoRoot is { } root)
                {
                    FactoryPriorities.RemoveBehaviour(root, record.Id, record.Creature, record.Skill, now);
                    if (factoryCloud.IsEnabled)
                        _ = factoryCloud.PublishPrioritiesAsync(root, now, CancellationToken.None);
                }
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
