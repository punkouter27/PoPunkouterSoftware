using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

public sealed partial class GcpTrainingService
{
    /// <summary>
    /// Deletes every object of a run (<c>jobs/&lt;run&gt;/</c>) from the bucket and any copy <c>gcp_queue.py pull</c> left
    /// on this PC (Delete behaviour / Delete all, owner 2026-12-08). Null when the run is gone, else why some files stayed
    /// (GCP unconfigured here, or the bucket refused): the caller reports it, it never blocks the delete.
    /// </summary>
    public async Task<string?> DeleteRunFilesAsync(string runId, CancellationToken ct)
    {
        if (!BehaviourRunAdoption.IsRunId(runId))
            return null;
        _runDirs.TryRemove(runId, out _);

        string? problem = null;
        if (RepoRoot is { } repo && Path.Combine(repo, PulledRunsDir, runId) is var pulled && Directory.Exists(pulled))
        {
            try
            {
                Directory.Delete(pulled, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problem = $"The copy of {runId} pulled to this PC could not be deleted ({ex.Message}).";
            }
        }

        if (_runArchive?.IsEnabled == true && !await _runArchive.DeleteAsync(runId, ct))
            problem ??= $"The Azure Blob archive of {runId} could not be deleted.";

        if (Mode == "unconfigured")
            return problem ?? $"Google Cloud is not set up here, so the bucket files of {runId} were left in place.";

        try
        {
            var token = await GetAccessTokenAsync(ct);
            var prefix = $"jobs/{runId}/";
            var failed = 0;
            string? pageToken = null;
            do
            {
                var url = $"https://storage.googleapis.com/storage/v1/b/{Uri.EscapeDataString(Bucket)}/o?prefix={Uri.EscapeDataString(prefix)}" +
                          "&fields=items(name),nextPageToken" + (pageToken is null ? "" : $"&pageToken={Uri.EscapeDataString(pageToken)}");
                using var list = await SendGcpAsync(HttpMethod.Get, url, token, body: null, ct);
                if (!list.IsSuccessStatusCode)
                    return $"The bucket files of {runId} could not be listed ({(int)list.StatusCode}).";

                var page = JsonNode.Parse(await list.Content.ReadAsStringAsync(ct));
                var names = page?["items"]?.AsArray().Select(i => i?["name"]?.GetValue<string>()).OfType<string>().ToList() ?? [];
                if (names.Count > 0)
                {
                    await Parallel.ForEachAsync(
                        names,
                        new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
                        async (name, tokenCt) =>
                        {
                            var delete = $"https://storage.googleapis.com/storage/v1/b/{Uri.EscapeDataString(Bucket)}/o/{Uri.EscapeDataString(name)}";
                            using var resp = await SendGcpAsync(HttpMethod.Delete, delete, token, body: null, tokenCt);
                            if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.NotFound)
                                Interlocked.Increment(ref failed);
                        });
                }

                pageToken = page?["nextPageToken"]?.GetValue<string>();
            }
            while (pageToken is not null);

            return failed == 0 ? problem : $"{failed} bucket file(s) of {runId} could not be deleted (check the account's Storage Object Admin role).";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not delete the bucket files of cloud run {RunId}", runId);
            return $"The bucket files of {runId} could not be deleted: {ex.Message}";
        }
    }

    /// <summary>
    /// Where a behaviour's cloud run stands, read from the bucket and the VM list; null when GCP cannot be asked
    /// (unconfigured or an error), so the caller keeps the session as it was. A finished copy pulled to this PC
    /// (<c>gcp_queue.py pull</c>) answers without asking GCP.
    /// </summary>
    public async Task<CloudRunProbe?> ProbeRunAsync(string runId, CancellationToken ct)
    {
        if (!BehaviourRunAdoption.IsRunId(runId))
            return null;
        if (PulledRunDir(runId) is { } pulled)
        {
            var card = Path.Combine(pulled, "policy.training.json");
            return new CloudRunProbe(SessionStates.Finished, File.Exists(Path.Combine(pulled, "checkpoint.pt")),
                "Finished: the brain, card and 10-environment results are in the bucket (and pulled to this PC).",
                new DateTimeOffset(File.GetLastWriteTimeUtc(card), TimeSpan.Zero));
        }

        if (ProbeLocalColab(runId) is { } colab)
            return colab;

        if (await ProbeArchiveAsync(runId, ct) is { } archived)
            return archived;

        // Colab runs never execute on GCP Spot VMs: if neither local nor Azure Blob has status yet, leave the session as-is.
        if (runId.StartsWith("factory_colab_", StringComparison.OrdinalIgnoreCase))
            return null;

        if (Mode == "unconfigured")
            return null;

        try
        {
            var token = await GetAccessTokenAsync(ct);
            var runDir = await RunDirAsync(token, runId, ct);
            var checkpoint = await ObjectUpdatedAsync(token, $"{runDir}/checkpoint.pt", ct) is not null;
            if (await ObjectUpdatedAsync(token, $"{runDir}/policy.training.json", ct) is { } finished)
                return new CloudRunProbe(SessionStates.Finished, checkpoint, "Finished the whole schedule: the brain, card and 10-environment results are in the bucket.", finished);
            if (await ObjectUpdatedAsync(token, $"{runDir}/stopped.json", ct) is { } stopped)
                return new CloudRunProbe(SessionStates.Stopped, checkpoint, "Stopped with a checkpoint (by you or at the time limit).", stopped);
            if (await ObjectUpdatedAsync(token, $"jobs/{runId}/SUMMARY.txt", ct) is { } ended)
                return new CloudRunProbe(SessionStates.Failed, checkpoint, $"Ended without a result: see gs://{Bucket}/jobs/{runId}/SUMMARY.txt.", ended);

            var label = TrainingPayloadBuilder.LabelValue(runId);
            if ((await ListTrainingVmsAsync(token, ct)).Any(v => v.IsActive && v.RunId == label))
                return new CloudRunProbe(SessionStates.Running, checkpoint, null);

            // gcp_queue.py runs on its long-lived runner VM (no per-run label): its progress log, synced every 5 minutes, says it is alive.
            if (await ObjectUpdatedAsync(token, $"jobs/{runId}/progress.log", ct) is { } progress && DateTimeOffset.UtcNow - progress <= QueueSilenceLimit)
                return new CloudRunProbe(SessionStates.Running, checkpoint, "Training on the gcp_queue.py runner VM (files sync every 5 minutes).");

            return new CloudRunProbe(SessionStates.Failed, checkpoint,
                "The VM is gone without a summary (a Spot reclaim, or deleted by hand)." +
                (checkpoint ? " Its last checkpoint (synced every 5 minutes) can be continued." : ""));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not probe cloud run {RunId}", runId);
            return null;
        }
    }

    /// <summary>A gcp_queue.py run whose progress log has not moved this long is presumed gone (it syncs every 5 minutes).</summary>
    public static readonly TimeSpan QueueSilenceLimit = TimeSpan.FromMinutes(20);

    /// <summary>A small text file of a behaviour run (sidecar, card, eval) from the bucket; null when absent or unreadable.</summary>
    public async Task<string?> ReadRunFileAsync(string runId, string fileName, CancellationToken ct) =>
        await ReadRunBytesAsync(runId, fileName, ct) is { } bytes ? Encoding.UTF8.GetString(bytes) : null;

    /// <summary>
    /// A file of a behaviour run (the .onnx for the live player); null when absent or unreadable. A finished copy pulled
    /// to this PC is read first, then the bucket.
    /// </summary>
    public async Task<byte[]?> ReadRunBytesAsync(string runId, string fileName, CancellationToken ct)
    {
        if (!BehaviourRunAdoption.IsRunId(runId))
            return null;
        if (PulledRunDir(runId) is { } pulled)
        {
            var local = Path.Combine(pulled, fileName);
            if (File.Exists(local))
                return await File.ReadAllBytesAsync(local, ct);
        }

        if (_runArchive?.IsEnabled == true && await _runArchive.ReadAsync(runId, fileName, ct) is { } archived)
            return archived;

        if (Mode == "unconfigured")
            return null;

        try
        {
            var token = await GetAccessTokenAsync(ct);
            var name = $"{await RunDirAsync(token, runId, ct)}/{fileName}";
            var url = $"https://storage.googleapis.com/storage/v1/b/{Uri.EscapeDataString(Bucket)}/o/{Uri.EscapeDataString(name)}?alt=media";
            using var resp = await SendGcpAsync(HttpMethod.Get, url, token, body: null, ct);
            return resp.IsSuccessStatusCode ? await resp.Content.ReadAsByteArrayAsync(ct) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read {File} of cloud run {RunId}", fileName, runId);
            return null;
        }
    }

    /// <summary>
    /// For the UNITE tools service, which publishes a finished cloud run (Mark Complete in Azure): each named file of the
    /// run as its Cloud Storage download link, and a read-only token (<c>devstorage.read_only</c>, one hour) to fetch them
    /// with. Null when GCP is not configured here or cannot be asked. The service checks the brain's hash itself.
    /// </summary>
    public async Task<(Dictionary<string, string> Links, string Token)?> RunFileLinksAsync(string runId, IEnumerable<string> files, CancellationToken ct)
    {
        if (!BehaviourRunAdoption.IsRunId(runId))
            return null;
        var fileList = files as IReadOnlyCollection<string> ?? [.. files];
        var isColabRun = runId.StartsWith("factory_colab_", StringComparison.OrdinalIgnoreCase);

        if (isColabRun && _runArchive?.IsEnabled == true
            && await _runArchive.GetReadLinksAsync(runId, fileList, TimeSpan.FromHours(1), ct) is { } colabLinks
            && colabLinks.ContainsKey("policy.onnx"))
        {
            return (colabLinks, "");
        }

        if (Mode != "unconfigured")
        {
            try
            {
                var dir = await RunDirAsync(await GetAccessTokenAsync(ct), runId, ct);
                var links = fileList.ToDictionary(f => f, f => ObjectMediaUrl($"{dir}/{f}"), StringComparer.Ordinal);
                var token = string.IsNullOrWhiteSpace(ServiceAccountJson)
                    ? await GetGcloudTokenAsync(ct)
                    : await GetServiceAccountTokenAsync(ReadOnlyStorageScope, ct);
                return (links, token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not prepare the files of cloud run {RunId} for publishing", runId);
            }
        }

        if (_runArchive?.IsEnabled == true
            && await _runArchive.GetReadLinksAsync(runId, fileList, TimeSpan.FromHours(1), ct) is { } archiveLinks
            && archiveLinks.ContainsKey("policy.onnx"))
        {
            return (archiveLinks, "");
        }
        return null;
    }

    /// <summary>A run's file in the bucket as a download link (the path the VM syncs it to).</summary>
    public async Task<string?> RunFileLinkAsync(string runId, string file, CancellationToken ct)
    {
        if (!BehaviourRunAdoption.IsRunId(runId) || Mode == "unconfigured")
            return null;
        try
        {
            return ObjectMediaUrl($"{await RunDirAsync(await GetAccessTokenAsync(ct), runId, ct)}/{file}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not find the folder of cloud run {RunId}", runId);
            return null;
        }
    }

    private string ObjectMediaUrl(string name) =>
        $"https://storage.googleapis.com/storage/v1/b/{Uri.EscapeDataString(Bucket)}/o/{Uri.EscapeDataString(name)}?alt=media";

    private const string ReadOnlyStorageScope = "https://www.googleapis.com/auth/devstorage.read_only";

    /// <summary>Run folders already found in the bucket: a run's layout never changes once its files exist.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _runDirs = new(StringComparer.Ordinal);

    /// <summary>
    /// A run's folder in the bucket. The site's own jobs train into <c>cloud_runs/&lt;run&gt;/</c>; catalog jobs
    /// (cloud_jobs.json, gcp_queue.py) into a folder below it (<c>--out ../cloud_runs/{run_id}/walk</c>). Whichever
    /// holds the files is used; before any file exists the site's layout is assumed (and not remembered).
    /// </summary>
    private async Task<string> RunDirAsync(string token, string runId, CancellationToken ct)
    {
        if (_runDirs.TryGetValue(runId, out var known))
            return known;

        var root = $"jobs/{runId}/{BehaviourTrainingPlan.CloudRunsDir}/{runId}";
        var url = $"https://storage.googleapis.com/storage/v1/b/{Uri.EscapeDataString(Bucket)}/o?prefix={Uri.EscapeDataString(root + "/")}" +
                  "&delimiter=%2F&fields=items(name),prefixes";
        using var resp = await SendGcpAsync(HttpMethod.Get, url, token, body: null, ct);
        if (!resp.IsSuccessStatusCode)
            return root;

        var listing = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
        var dir = BehaviourRunAdoption.RunDirFromListing(root, listing);
        if (dir is not null)
            _runDirs[runId] = dir;
        return dir ?? root;
    }

    /// <summary>
    /// The folder of a finished run pulled to this PC by <c>gcp_queue.py pull</c> or Colab
    /// (<c>unite/cloud_runs/&lt;run&gt;[/&lt;sub&gt;]</c> or <c>scripts/gcp/runs/&lt;run&gt;/artifacts/unite/cloud_runs/&lt;run&gt;[/&lt;sub&gt;]</c>),
    /// only when it holds the card (a copy pulled mid-run would be stale); null on Azure or when there is none.
    /// </summary>
    public string? PulledRunDir(string runId)
    {
        if (!_env.IsDevelopment() || !BehaviourRunAdoption.IsRunId(runId) || _repoRoot.Value is not { } repo)
            return null;
        string? FindCardDir(string root)
        {
            if (!Directory.Exists(root))
                return null;
            if (File.Exists(Path.Combine(root, "policy.training.json")))
                return root;
            return Directory.GetDirectories(root)
                .Order(StringComparer.Ordinal)
                .FirstOrDefault(d => File.Exists(Path.Combine(d, "policy.training.json")));
        }

        return FindCardDir(Path.Combine(repo, BehaviourTrainingPlan.CloudRunsDir, runId))
            ?? FindCardDir(Path.Combine(repo, PulledRunsDir, runId, "artifacts", BehaviourTrainingPlan.CloudRunsDir, runId));
    }

    /// <summary>Where gcp_queue.py keeps each run (job.env, and pulled artifacts), relative to the repo.</summary>
    public const string PulledRunsDir = "scripts/gcp/runs";

    /// <summary>The repo on this PC (Development only), for runs pulled by gcp_queue.py.</summary>
    public string? RepoRoot => _env.IsDevelopment() ? _repoRoot.Value : null;

    /// <summary>Probes a local headless Google Colab GPU run under <c>unite/cloud_runs/&lt;runId&gt;/</c>, or null if not a Colab run.</summary>
    public CloudRunProbe? ProbeLocalColab(string runId)
    {
        if (!_env.IsDevelopment() || !BehaviourRunAdoption.IsRunId(runId) || _repoRoot.Value is not { } repo)
            return null;
        var dir = Path.Combine(repo, BehaviourTrainingPlan.CloudRunsDir, runId);
        var metaPath = Path.Combine(dir, "colab_meta.json");
        var statusPath = Path.Combine(dir, "colab_status.json");
        if (!File.Exists(metaPath) && !File.Exists(statusPath))
            return null;

        var meta = File.Exists(metaPath) ? File.ReadAllText(metaPath) : null;
        var status = File.Exists(statusPath) ? File.ReadAllText(statusPath) : null;
        var pulled = PulledRunDir(runId);
        var hasCard = pulled is not null && File.Exists(Path.Combine(pulled, "policy.training.json"));
        var hasCkpt = pulled is not null && File.Exists(Path.Combine(pulled, "checkpoint.pt"));
        var info = BehaviourRunAdoption.ReadColabRun(meta, status, hasCard);
        return info is null ? null : new CloudRunProbe(info.State, hasCkpt, info.Note, info.Ended);
    }

    /// <summary>Probes a cloud run archived in Azure Blob Storage (<c>unite-runs/&lt;runId&gt;/</c>), or null if absent/disabled.</summary>
    private async Task<CloudRunProbe?> ProbeArchiveAsync(string runId, CancellationToken ct)
    {
        if (_runArchive is not { IsEnabled: true })
            return null;
        if (await _runArchive.GetLastModifiedAsync(runId, "policy.training.json", ct) is { } finishedAt)
        {
            return new CloudRunProbe(SessionStates.Finished, false,
                "Finished in the cloud: brain, card, and eval results are in Azure Blob Storage.", finishedAt);
        }
        if (await _runArchive.ReadAsync(runId, "colab_status.json", ct) is { } statusBytes
            && BehaviourRunAdoption.ReadColabRun(null, Encoding.UTF8.GetString(statusBytes), hasCard: false) is { } colabInfo)
        {
            return new CloudRunProbe(colabInfo.State, false, colabInfo.Note, colabInfo.Ended);
        }
        if (await _runArchive.GetLastModifiedAsync(runId, "stopped.json", ct) is { } stoppedAt)
            return new CloudRunProbe(SessionStates.Stopped, false, "Stopped with results archived in Azure Blob Storage.", stoppedAt);
        if (await _runArchive.GetLastModifiedAsync(runId, "SUMMARY.txt", ct) is { } failedAt)
            return new CloudRunProbe(SessionStates.Failed, false, "Ended in the cloud without producing a brain (see SUMMARY.txt in Azure Blob Storage).", failedAt);
        return null;
    }

    /// <summary>When the object was last written, or null when it does not exist.</summary>
    private async Task<DateTimeOffset?> ObjectUpdatedAsync(string token, string name, CancellationToken ct)
    {
        var url = $"https://storage.googleapis.com/storage/v1/b/{Uri.EscapeDataString(Bucket)}/o/{Uri.EscapeDataString(name)}?fields=name,updated";
        using var resp = await SendGcpAsync(HttpMethod.Get, url, token, body: null, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"reading {name} failed ({(int)resp.StatusCode})");
        var updated = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct))?["updated"]?.GetValue<string>();
        return DateTimeOffset.TryParse(updated, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : DateTimeOffset.UtcNow;
    }

}
