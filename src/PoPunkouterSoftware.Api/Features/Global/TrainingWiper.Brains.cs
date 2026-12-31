using System.Text.Json;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

public sealed partial class TrainingWiper
{
    /// <summary>Reads the live published brain store index (<c>unite/brains.json</c>, or sandbox index).</summary>
    private List<BrainStoreIndex.Entry> ReadPublishedBrains()
    {
        if (local.RepoRoot is not { } root)
            return [];
        var path = UniteSandbox.IsEnabled
            ? UniteSandbox.BrainsIndexPath
            : Path.Combine(UnitePaths.UniteDir(root), "brains.json");
        if (!File.Exists(path))
            return [];
        try
        {
            return BrainStoreIndex.Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            logger.LogWarning(ex, "Could not read published brain index {Path}", path);
            return [];
        }
    }

    /// <summary>
    /// Removes every entry in <paramref name="candidates"/> that is NOT deployed to any sibling UNITE app,
    /// calling <c>brains.py remove</c> and refreshing <c>App_Data/global/brains.json</c>.
    /// </summary>
    private async Task RemovePublishedBrainsAsync(List<BrainStoreIndex.Entry> candidates, DeployedUniteAssets deployed,
        TrainingDeleteResultDto result, CancellationToken ct)
    {
        if (candidates.Count == 0)
            return;
        if (deployed.AppsScanned == 0)
        {
            result.Notes.Add("Brains were kept because no sibling UNITE apps were found beside this repo.");
            return;
        }

        var kept = new List<(BrainStoreIndex.Entry Brain, IReadOnlyList<string> Apps)>();
        var toRemove = new List<BrainStoreIndex.Entry>();
        foreach (var brain in candidates)
        {
            var apps = deployed.AppsUsingBrain(brain.PolicySha256, brain.Name);
            if (apps.Count > 0)
                kept.Add((brain, apps));
            else
                toRemove.Add(brain);
        }

        if (toRemove.Count > 0)
        {
            var repo = local.RepoRoot!;
            var tools = UnitePaths.ToolsDir(repo);
            var args = new List<string> { "brains.py", "remove" };
            if (UniteSandbox.IsEnabled)
                args.Add("--local-only");
            args.AddRange(toRemove.Select(b => string.IsNullOrWhiteSpace(b.PolicySha256) ? b.Name : b.PolicySha256));

            var (ok, output) = await UniteToolRunner.RunAsync(tools, UniteToolRunner.UvArgs(), args, logger, ct);
            if (ok)
            {
                result.Brains.AddRange(toRemove.Select(b => b.Name));
                if (!UniteSandbox.IsEnabled)
                {
                    var (refreshed, refreshOut) = await UniteToolRunner.RunAsync(
                        Path.Combine(repo, "scripts", "global"),
                        UniteToolRunner.UvArgs(),
                        ["-X", "utf8", "build_global_data.py", "--only", "brains"],
                        logger, ct);
                    if (!refreshed)
                    {
                        var tail = refreshOut.Trim().Split('\n').LastOrDefault()?.Trim();
                        result.Notes.Add($"Brain list snapshot could not be refreshed ({tail}); run build_global_data.py --only brains.");
                    }
                }
            }
            else
            {
                var tail = output.Trim().Split('\n').LastOrDefault()?.Trim();
                result.Notes.Add($"Could not delete {toRemove.Count} non-deployed brain{(toRemove.Count == 1 ? "" : "s")} ({tail}).");
            }
        }

        if (kept.Count == 1)
            result.Notes.Add($"Kept deployed brain {kept[0].Brain.Name} ({FormatApps(kept[0].Apps)}).");
        else if (kept.Count > 1)
            result.Notes.Add($"Kept {kept.Count} brains deployed in other apps.");
    }

    /// <summary>
    /// Deletes one published brain (by SHA-256 or name) from <c>unite/brains.json</c> and <c>stpobrains</c>.
    /// Refuses (409) when the brain is deployed to any sibling UNITE app.
    /// </summary>
    public async Task<Outcome> DeletePublishedBrainAsync(string key, bool force = false, CancellationToken ct = default)
    {
        var trimmed = (key ?? "").Trim();
        if (trimmed.Length == 0 || trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains("..", StringComparison.Ordinal))
            return Outcome.Refused(StatusCodes.Status400BadRequest, $"'{key}' is not a valid brain id.");

        if (cloudBrains.IsEnabled && cloudBrains.Current.ReadAt == DateTimeOffset.MinValue)
            await cloudBrains.RefreshAsync(ct);

        var localList = ReadPublishedBrains();
        var localMatch = localList.FirstOrDefault(b =>
            string.Equals(b.PolicySha256, trimmed, StringComparison.OrdinalIgnoreCase)
            || string.Equals(b.Name, trimmed, StringComparison.Ordinal));
        var cloudMatch = cloudBrains.Current.Brains.FirstOrDefault(b =>
            string.Equals(b.PolicySha256, trimmed, StringComparison.OrdinalIgnoreCase)
            || string.Equals(b.Name, trimmed, StringComparison.Ordinal));

        if (localMatch is null && cloudMatch is null)
            return Outcome.Refused(StatusCodes.Status404NotFound, $"There is no published brain '{trimmed}'.");

        var brainName = localMatch?.Name ?? cloudMatch!.Name;
        var sha = localMatch?.PolicySha256 ?? cloudMatch!.PolicySha256;
        var creature = UniteCreatures.OrDefault(localMatch?.Creature ?? cloudMatch!.Creature);

        var deployed = ScanDeployed();
        var apps = deployed.AppsUsingBrain(sha, brainName);
        if (!force && apps.Count > 0)
            return Outcome.Refused(StatusCodes.Status409Conflict, $"Brain '{brainName}' is deployed in {string.Join(", ", apps)} and cannot be deleted.");

        var result = new TrainingDeleteResultDto();
        if (localMatch is not null && CanDeleteLocalModels)
        {
            var removed = await RunBrainsRemoveAsync([localMatch], result, ct);
            if (!removed)
                return Outcome.Refused(StatusCodes.Status502BadGateway, result.Notes.LastOrDefault() ?? $"Could not delete brain '{brainName}'.");
            if (cloudBrains.IsEnabled)
                await cloudBrains.RefreshAsync(ct);
        }
        else if ((tools.IsConfigured || cloudBrains.IsEnabled) && !string.IsNullOrWhiteSpace(sha))
        {
            var (_, problem) = await RemoveCloudBrainByShaAsync(sha, ct);
            if (problem is not null)
                return Outcome.Refused(StatusCodes.Status502BadGateway, problem);
            result.Brains.Add(brainName);
        }
        else
        {
            return Outcome.Refused(StatusCodes.Status409Conflict, ModelDeleteUnavailable ?? "Cloud brain store is not enabled on this host.");
        }

        await history.RecordAsync(HistoryKinds.Delete, $"brain:{brainName}", $"Deleted brain {brainName}", ct,
            creature: creature, target: CanDeleteLocalModels ? TrainingTargets.Laptop : TrainingTargets.Cloud,
            details: DeleteDetails(result));
        return Outcome.Done(result);
    }

    /// <summary>
    /// Prunes a single published brain from the shared cloud index: prefers <c>ca-unite-tools</c> (which owns
    /// <c>Storage Blob Data Contributor</c> on <c>stpobrains/brains</c>), falling back to direct blob write when
    /// running with contributor credentials locally.
    /// </summary>
    private async Task<(bool Removed, string? Problem)> RemoveCloudBrainByShaAsync(string sha, CancellationToken ct)
    {
        if (tools.IsConfigured)
        {
            var (removed, problem) = await tools.RemoveBrainByShaAsync(sha, ct);
            if (problem is not null)
                return (false, problem);
            if (cloudBrains.IsEnabled)
                await cloudBrains.RefreshAsync(ct);
            return (removed.Count > 0, null);
        }
        if (cloudBrains.IsEnabled)
            return await cloudBrains.RemoveBrainAsync(sha, ct);
        return (false, "Cloud brain removal needs the UNITE tools service or direct brain-store write access.");
    }

    /// <summary>
    /// Deletes every non-deployed published brain whose model no longer exists locally or in the cloud model store.
    /// Deployed brains are kept and reported in <see cref="TrainingDeleteResultDto.Notes"/>.
    /// </summary>
    public async Task<Outcome> DeleteOrphanBrainsAsync(CancellationToken ct = default)
    {
        if (ModelDeleteUnavailable is { } why && CloudModelDeleteUnavailable is not null)
            return Outcome.Refused(StatusCodes.Status409Conflict, why);

        var existingModels = new HashSet<string>(StringComparer.Ordinal);
        if (local.RepoRoot is { } root)
        {
            var creaturesDir = Path.Combine(UnitePaths.UniteDir(root), "creatures");
            if (Directory.Exists(creaturesDir))
            {
                foreach (var dir in Directory.GetDirectories(creaturesDir))
                {
                    if (Path.GetFileName(dir) is { Length: > 0 } id)
                        existingModels.Add(id);
                }
            }
        }

        if (cloudModels.IsEnabled)
        {
            var snap = cloudModels.Current.ReadAt == DateTimeOffset.MinValue
                ? await cloudModels.RefreshAsync(ct)
                : cloudModels.Current;
            if (snap.Problem is not null)
                return Outcome.Refused(StatusCodes.Status503ServiceUnavailable,
                    "The cloud model list could not be read right now, so nothing was deleted. Try again in a minute.");
            foreach (var c in snap.Unite)
                existingModels.Add(c.Id);
        }

        if (cloudBrains.IsEnabled && cloudBrains.Current.ReadAt == DateTimeOffset.MinValue)
            await cloudBrains.RefreshAsync(ct);

        var deployed = ScanDeployed();
        var localOrphans = ReadPublishedBrains()
            .Where(b => !existingModels.Contains(UniteCreatures.OrDefault(b.Creature)))
            .ToList();
        var localShas = localOrphans.Select(b => b.PolicySha256).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var cloudOnlyOrphans = cloudBrains.Current.Brains
            .Where(b => !localShas.Contains(b.PolicySha256) && !existingModels.Contains(UniteCreatures.OrDefault(b.Creature)))
            .ToList();

        var toRemoveLocal = new List<BrainStoreIndex.Entry>();
        var kept = new List<(string Name, IReadOnlyList<string> Apps)>();
        foreach (var b in localOrphans)
        {
            var apps = deployed.AppsUsingBrain(b.PolicySha256, b.Name);
            if (apps.Count > 0)
                kept.Add((b.Name, apps));
            else
                toRemoveLocal.Add(b);
        }

        var cloudCreaturesToRemove = new List<string>();
        foreach (var grp in cloudOnlyOrphans.GroupBy(b => UniteCreatures.OrDefault(b.Creature), StringComparer.Ordinal))
        {
            var anyDeployed = false;
            foreach (var b in grp)
            {
                var apps = deployed.AppsUsingBrain(b.PolicySha256, b.Name);
                if (apps.Count > 0)
                {
                    anyDeployed = true;
                    kept.Add((b.Name, apps));
                }
            }
            if (!anyDeployed && !string.IsNullOrWhiteSpace(grp.Key) && grp.Key != UniteCreatures.R1)
                cloudCreaturesToRemove.Add(grp.Key);
        }

        if (toRemoveLocal.Count == 0 && cloudCreaturesToRemove.Count == 0)
        {
            if (kept.Count > 0)
                return Outcome.Refused(StatusCodes.Status409Conflict,
                    kept.Count == 1
                        ? $"Brain '{kept[0].Name}' is deployed in {FormatApps(kept[0].Apps)} and cannot be deleted."
                        : $"All {kept.Count} brains without a local model are deployed to other apps and cannot be deleted.");
            return Outcome.Done(new TrainingDeleteResultDto { Notes = ["No brains without a local model to delete."] });
        }

        var result = new TrainingDeleteResultDto();
        if (toRemoveLocal.Count > 0)
        {
            if (!CanDeleteLocalModels)
                result.Notes.Add("Local published brains are deleted on your PC (http://localhost:8000).");
            else
                await RunBrainsRemoveAsync(toRemoveLocal, result, ct);
        }

        if (cloudCreaturesToRemove.Count > 0)
        {
            if (CloudModelDeleteUnavailable is { } cloudWhy)
            {
                result.Notes.Add(cloudWhy);
            }
            else
            {
                foreach (var creature in cloudCreaturesToRemove)
                {
                    var (removedNames, problem) = await tools.RemoveBrainsAsync(creature, ct);
                    result.Brains.AddRange(removedNames);
                    if (problem is not null)
                        result.Notes.Add($"Could not unpublish cloud brains for {creature}: {problem}");
                }
            }
        }

        if (cloudBrains.IsEnabled && result.Brains.Count > 0)
            await cloudBrains.RefreshAsync(ct);

        if (kept.Count == 1)
            result.Notes.Add($"Kept deployed brain {kept[0].Name} ({FormatApps(kept[0].Apps)}).");
        else if (kept.Count > 1)
            result.Notes.Add($"Kept {kept.Count} brains deployed in other apps.");

        if (result.Brains.Count > 0)
        {
            await history.RecordAsync(HistoryKinds.Delete, "brains:orphans",
                $"Deleted {result.Brains.Count} brain{(result.Brains.Count == 1 ? "" : "s")} without a local model", ct,
                details: DeleteDetails(result));
        }

        return Outcome.Done(result);
    }

    private async Task<bool> RunBrainsRemoveAsync(List<BrainStoreIndex.Entry> toRemove, TrainingDeleteResultDto result, CancellationToken ct)
    {
        var repo = local.RepoRoot!;
        var toolsDir = UnitePaths.ToolsDir(repo);
        var args = new List<string> { "brains.py", "remove" };
        if (UniteSandbox.IsEnabled)
            args.Add("--local-only");
        args.AddRange(toRemove.Select(b => string.IsNullOrWhiteSpace(b.PolicySha256) ? b.Name : b.PolicySha256));

        var (ok, output) = await UniteToolRunner.RunAsync(toolsDir, UniteToolRunner.UvArgs(), args, logger, ct);
        if (!ok)
        {
            var tail = output.Trim().Split('\n').LastOrDefault()?.Trim();
            result.Notes.Add($"Could not delete {toRemove.Count} non-deployed brain{(toRemove.Count == 1 ? "" : "s")} ({tail}).");
            return false;
        }

        result.Brains.AddRange(toRemove.Select(b => b.Name));
        if (!UniteSandbox.IsEnabled)
        {
            var (refreshed, refreshOut) = await UniteToolRunner.RunAsync(
                Path.Combine(repo, "scripts", "global"),
                UniteToolRunner.UvArgs(),
                ["-X", "utf8", "build_global_data.py", "--only", "brains"],
                logger, ct);
            if (!refreshed)
            {
                var tail = refreshOut.Trim().Split('\n').LastOrDefault()?.Trim();
                result.Notes.Add($"Brain list snapshot could not be refreshed ({tail}); run build_global_data.py --only brains.");
            }
        }
        return true;
    }

}
