using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Runs RL training on Google Cloud Spot VMs: one VM per run, CPU or GPU as the job's <c>device</c> says
/// (profiles in <c>scripts/gcp/cloud_jobs.json</c> <c>defaults</c>, carried into <c>queue.json</c>). The VM
/// clones the job's public GitHub repo, trains, streams artifacts to Cloud Storage every 5 minutes and deletes
/// itself. No Vertex AI / Gemini endpoints are called.
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><c>gcp-api</c>: <c>Gcp:ServiceAccountJson</c> is configured (Key Vault secret
///     <c>PoPunkouterSoftware--Gcp--ServiceAccountJson</c>, made by <c>scripts/setup-gcp-training.ps1</c>);
///     works from Azure and locally.</item>
///   <item><c>gcloud-login</c>: running locally (Development) without a key; the same REST calls use the
///     owner's <c>gcloud auth print-access-token</c>.</item>
///   <item>Dry-run works in every mode without calling GCP or spending credits.</item>
///   <item>GPU jobs do not launch while <c>gpu_enabled</c> is false (the project has no GPU quota).</item>
/// </list>
/// </remarks>
public sealed class GcpTrainingService
{
    public const string HttpClientName = HttpClients.GcpTraining;
    public const string DefaultProject = "po-rl-training-7106";
    private const string TrainingLabelFilter = "labels.purpose=rl-training";

    private readonly IHttpClientFactory _httpFactory;
    private readonly IConfiguration _config;
    private readonly IWebHostEnvironment _env;
    private readonly GlobalDataStore _store;
    private readonly ILogger<GcpTrainingService> _logger;
    private readonly Lazy<string?> _gcloud;

    public GcpTrainingService(
        IHttpClientFactory httpFactory,
        IConfiguration config,
        IWebHostEnvironment env,
        GlobalDataStore store,
        ILogger<GcpTrainingService> logger)
    {
        _httpFactory = httpFactory;
        _config = config;
        _env = env;
        _store = store;
        _logger = logger;
        _gcloud = new Lazy<string?>(FindGcloud);
        _repoRoot = new Lazy<string?>(() => LocalTrainingService.FindRepoRoot(env.ContentRootPath));
    }

    private readonly Lazy<string?> _repoRoot;

    private string? ServiceAccountJson => _config["Gcp:ServiceAccountJson"];

    private GlobalCloudSettingsDto Settings => _store.LoadQueue().CloudSettings ?? new GlobalCloudSettingsDto();

    /// <summary><c>Gcp:ProjectId</c>, else <c>cloud_jobs.json</c>'s project, else the key's project, else the default.</summary>
    public string ProjectId =>
        FirstNonEmpty(_config["Gcp:ProjectId"], Settings.Project, TryReadProjectIdFromKey(ServiceAccountJson)) ?? DefaultProject;

    private string Bucket => FirstNonEmpty(_config["Gcp:Bucket"], Settings.Bucket) ?? $"{ProjectId}-jobs";

    /// <summary><c>gs://&lt;bucket&gt;</c>: runs live under <c>jobs/&lt;run-id&gt;/</c>.</summary>
    public string BucketRoot => $"gs://{Bucket}";

    /// <summary>How cloud training will execute on this host: <c>gcp-api</c>, <c>gcloud-login</c>, or <c>unconfigured</c>.</summary>
    public string Mode =>
        !string.IsNullOrWhiteSpace(ServiceAccountJson)
            ? "gcp-api"
            : _env.IsDevelopment() && _gcloud.Value is not null
                ? "gcloud-login"
                : "unconfigured";

    /// <summary>
    /// Starts (or, with <paramref name="dry"/>, previews) a job built outside the catalog: a behaviour's training run
    /// (<see cref="BehaviourTrainingPlan.CloudJob"/>). Same VM, bucket, budget and safety rules as a catalog job.
    /// </summary>
    /// <param name="files">A cloud model's package (signed links) the VM downloads into its clone before training.</param>
    public Task<TrainActionResponse> LaunchBehaviourAsync(GlobalCloudJobDto job, bool dry,
        IReadOnlyList<TrainingPayloadBuilder.VmFile>? files, CancellationToken ct) =>
        LaunchAsync(job, job.Hours, dry, files, ct);

    private async Task<TrainActionResponse> LaunchAsync(GlobalCloudJobDto job, double? requestedHours, bool dry,
        IReadOnlyList<TrainingPayloadBuilder.VmFile>? files, CancellationToken ct)
    {
        var settings = _store.LoadQueue().CloudSettings ?? new GlobalCloudSettingsDto();
        var gpu = TrainingPayloadBuilder.IsGpu(job);
        var device = gpu ? "gpu" : "cpu";
        var profile = settings.Profiles.TryGetValue(device, out var p) ? p : DefaultProfile(gpu);
        var maxHours = settings.MaxRunDurationHours ?? 24;
        var hours = Math.Min(TrainingPayloadBuilder.ClampHours(requestedHours ?? job.Hours ?? 6), maxHours);
        var now = DateTimeOffset.UtcNow;
        var runId = $"{job.Id}_{now:yyyyMMdd_HHmmss}";
        var bucketUri = $"gs://{Bucket}/jobs/{runId}";
        var instance = TrainingPayloadBuilder.InstanceName(job, now);
        var script = TrainingPayloadBuilder.BuildGcpStartupScript(job, runId, hours, bucketUri, files);
        var maxSeconds = (int)Math.Ceiling((hours + 0.75) * 3600);
        var gpuBlocked = gpu && !settings.GpuEnabled;

        if (dry)
        {
            var preview = new StringBuilder();
            preview.AppendLine(CultureInfo.InvariantCulture, $"DRY RUN — nothing started, $0 spent (mode: {Mode})");
            if (gpuBlocked)
                preview.AppendLine(CultureInfo.InvariantCulture, $"NOTE    : a real run is refused: {settings.GpuNote ?? "GPU quota is 0."}");
            preview.AppendLine(CultureInfo.InvariantCulture, $"Project : {ProjectId}");
            preview.AppendLine(CultureInfo.InvariantCulture, $"VM      : {instance} — Spot {device.ToUpperInvariant()}, first free of {string.Join(" / ", profile.MachineTypes)} in {string.Join(", ", profile.Zones)}");
            preview.AppendLine(CultureInfo.InvariantCulture, $"Image   : {profile.ImageProject}/{profile.ImageFamilies.FirstOrDefault()}");
            preview.AppendLine(CultureInfo.InvariantCulture, $"Job     : {job.Id} ({job.Repo ?? job.Source}) for {hours:0.##} h, VM deleted after {maxSeconds / 3600.0:0.##} h at most");
            if (profile.ApproxUsdPerHour is { } usd)
                preview.AppendLine(CultureInfo.InvariantCulture, $"Cost    : ~${usd * hours:0.00} ({usd:0.00} $/h, Billing → Reports is the truth)");
            preview.AppendLine(CultureInfo.InvariantCulture, $"Bucket  : {bucketUri}");
            preview.AppendLine();
            preview.AppendLine("--- VM startup-script ---");
            preview.Append(script);
            return new TrainActionResponse { Ok = true, Mode = Mode, RunId = runId, Output = preview.ToString() };
        }

        if (gpuBlocked)
        {
            return Fail(
                $"{job.Id} needs a GPU VM, and GPU training in Google Cloud is switched off: {settings.GpuNote ?? "the project has no GPU quota."}\n" +
                "Train it locally instead, or set defaults.gpu_enabled = true in scripts/gcp/cloud_jobs.json once GPU quota is granted.");
        }

        if (Mode == "unconfigured")
            return Unconfigured();

        try
        {
            var token = await GetAccessTokenAsync(ct);
            await EnsureBucketAsync(token, settings.BucketLocation ?? "us-central1", ct);

            var active = (await ListTrainingVmsAsync(token, ct)).Where(v => v.IsActive).ToList();
            if (active.FirstOrDefault(v => v.Job == TrainingPayloadBuilder.LabelValue(job.Id)) is { } same)
                return Fail($"{job.Id} is already running on {same.Name} ({same.Zone}, {same.Status}). Stop it first or wait for it to finish.");

            var errors = new List<string>();
            foreach (var machine in profile.MachineTypes)
            {
                foreach (var zone in profile.Zones)
                {
                    var body = TrainingPayloadBuilder.BuildCreateInstanceJson(zone, instance, machine, profile, job, runId, script, maxSeconds);
                    var url = $"https://compute.googleapis.com/compute/v1/projects/{ProjectId}/zones/{zone}/instances";
                    using var resp = await SendGcpAsync(HttpMethod.Post, url, token, body, ct);
                    if (resp.IsSuccessStatusCode)
                    {
                        // 200 only means "accepted": quota and capacity errors arrive on the insert operation a few
                        // seconds later, and the VM never exists. Wait for the operation before calling it started.
                        var (failure, quota) = await WaitForInsertAsync(token, await resp.Content.ReadAsStringAsync(ct), ct);
                        if (failure is not null)
                        {
                            errors.Add($"{machine} in {zone}: {failure}");
                            if (quota)
                            {
                                return Fail($"Google Cloud has no CPU quota left for another {device.ToUpperInvariant()} VM (the project allows 12 vCPUs). " +
                                            "A VM that just stopped can hold its quota for a minute or two while it is deleted: try again shortly.\n" +
                                            string.Join("\n", errors));
                            }

                            continue;
                        }

                        _logger.LogInformation("Created Spot {Device} VM {Instance} ({Machine}, {Zone}) for {JobId} ({RunId})",
                            device, instance, machine, zone, job.Id, runId);
                        return new TrainActionResponse
                        {
                            Ok = true,
                            Mode = Mode,
                            RunId = runId,
                            Output =
                                $"Started {job.Id} on Spot {device.ToUpperInvariant()} VM '{instance}' ({machine}) in {ProjectId}/{zone} for {hours:0.##} h.\n" +
                                $"Run ID      : {runId}\n" +
                                $"Artifacts   : {bucketUri} (synced every 5 min; progress.log, train.log, SUMMARY.txt)\n" +
                                $"Pull later  : python scripts/gcp/gcp_queue.py pull --job {job.Id} --run-id {runId} --into-repo\n" +
                                "The VM clones the pushed repo from GitHub and deletes itself when the run ends (or at the time limit).",
                        };
                    }

                    var detail = await resp.Content.ReadAsStringAsync(ct);
                    errors.Add($"{machine} in {zone}: {(int)resp.StatusCode} {GcpErrorMessage(detail)}");
                    if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                        return Fail("Google Cloud refused the request:\n" + string.Join("\n", errors));
                }
            }

            return Fail($"Could not create a Spot {device.ToUpperInvariant()} VM (quota or no capacity" +
                        (active.Count > 0 ? $"; {active.Count} training VM(s) already running use the quota" : "") + "):\n" +
                        string.Join("\n", errors));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "GCP cloud training launch failed for {JobId}", job.Id);
            return Fail($"GCP launch failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Asks a run to stop cleanly: writes <c>jobs/&lt;run&gt;/STOP</c>, which the VM checks every 20 s and turns into
    /// SIGINT; a UNITE trainer then saves its checkpoint, the VM syncs it and deletes itself. Nothing is deleted here.
    /// </summary>
    public async Task<TrainActionResponse> RequestStopAsync(string runId, CancellationToken ct)
    {
        if (Mode == "unconfigured")
            return Unconfigured();

        try
        {
            var token = await GetAccessTokenAsync(ct);
            var url = $"https://storage.googleapis.com/upload/storage/v1/b/{Uri.EscapeDataString(Bucket)}/o?uploadType=media&name={Uri.EscapeDataString($"jobs/{runId}/STOP")}";
            using var resp = await SendGcpAsync(HttpMethod.Post, url, token, "{\"stop\":true}", ct);
            if (!resp.IsSuccessStatusCode)
                return Fail($"Could not write the STOP marker: {(int)resp.StatusCode} {GcpErrorMessage(await resp.Content.ReadAsStringAsync(ct))}");

            _logger.LogInformation("STOP marker written for {RunId}", runId);
            return new TrainActionResponse
            {
                Ok = true,
                Mode = Mode,
                RunId = runId,
                Output = $"Asked {runId} to stop. Within about a minute the trainer finishes its iteration, saves a checkpoint, " +
                         "syncs it to the bucket and the VM deletes itself. Continue picks it up from there.",
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "GCP stop marker failed for {RunId}", runId);
            return Fail($"GCP stop failed: {ex.Message}");
        }
    }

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
                foreach (var name in page?["items"]?.AsArray().Select(i => i?["name"]?.GetValue<string>()).OfType<string>() ?? [])
                {
                    var delete = $"https://storage.googleapis.com/storage/v1/b/{Uri.EscapeDataString(Bucket)}/o/{Uri.EscapeDataString(name)}";
                    using var resp = await SendGcpAsync(HttpMethod.Delete, delete, token, body: null, ct);
                    if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.NotFound)
                        failed++;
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
        if (!BehaviourRunAdoption.IsRunId(runId) || Mode == "unconfigured")
            return null;
        try
        {
            var dir = await RunDirAsync(await GetAccessTokenAsync(ct), runId, ct);
            var links = files.ToDictionary(f => f, f => ObjectMediaUrl($"{dir}/{f}"), StringComparer.Ordinal);
            var token = string.IsNullOrWhiteSpace(ServiceAccountJson)
                ? await GetGcloudTokenAsync(ct)
                : await GetServiceAccountTokenAsync(ReadOnlyStorageScope, ct);
            return (links, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not prepare the files of cloud run {RunId} for publishing", runId);
            return null;
        }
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
    /// The folder of a finished run pulled to this PC by <c>gcp_queue.py pull</c>
    /// (<c>scripts/gcp/runs/&lt;run&gt;/artifacts/docs/unite/cloud_runs/&lt;run&gt;[/&lt;sub&gt;]</c>), only when it
    /// holds the card (a copy pulled mid-run would be stale); null on Azure or when there is none.
    /// </summary>
    public string? PulledRunDir(string runId)
    {
        if (!_env.IsDevelopment() || !BehaviourRunAdoption.IsRunId(runId) || _repoRoot.Value is not { } repo)
            return null;
        var root = Path.Combine(repo, PulledRunsDir, runId, "artifacts", BehaviourTrainingPlan.CloudRunsDir, runId);
        if (!Directory.Exists(root))
            return null;
        if (File.Exists(Path.Combine(root, "policy.training.json")))
            return root;
        return Directory.GetDirectories(root)
            .Order(StringComparer.Ordinal)
            .FirstOrDefault(d => File.Exists(Path.Combine(d, "policy.training.json")));
    }

    /// <summary>Where gcp_queue.py keeps each run (job.env, and pulled artifacts), relative to the repo.</summary>
    public const string PulledRunsDir = "scripts/gcp/runs";

    /// <summary>The repo on this PC (Development only), for runs pulled by gcp_queue.py.</summary>
    public string? RepoRoot => _env.IsDevelopment() ? _repoRoot.Value : null;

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

    /// <summary>Read active training VM state and the latest available cloud progress log.</summary>
    public async Task<TrainingMonitorDto> GetMonitorAsync(CancellationToken ct)
    {
        var result = new TrainingMonitorDto();
        if (Mode == "unconfigured")
        {
            result.CloudMessage = "Google Cloud status unavailable: configure GCP credentials or sign in with gcloud.";
            return result;
        }

        try
        {
            var token = await GetAccessTokenAsync(ct);
            var training = await ListTrainingVmsAsync(token, ct);
            var runners = await ListTrainingVmsAsync(token, ct, "labels.app=po-rl");
            foreach (var vm in training.Where(v => v.IsActive))
            {
                var (log, message) = string.IsNullOrEmpty(vm.RunId)
                    ? (null, "This VM has no run label.")
                    : await ReadProgressAsync(token, vm.RunId, ct);
                result.Runs.Add(new TrainingRunStatusDto
                {
                    Id = vm.RunId ?? vm.Name,
                    Location = "Google Cloud",
                    Job = vm.Job,
                    Status = vm.Status,
                    StartedUtc = vm.Created,
                    Detail = $"{vm.Name} · {vm.Zone} · {vm.Machine}" +
                        (message is null ? "" : $" · {message}"),
                    Log = log,
                });
            }
            foreach (var vm in runners.Where(v => v.IsActive && training.All(t => t.Name != v.Name || t.Zone != v.Zone)))
                result.Runs.Add(new TrainingRunStatusDto
                {
                    Id = vm.Name,
                    Location = "Google Cloud",
                    Job = "Runner VM",
                    Status = "job status unknown",
                    StartedUtc = vm.Created,
                    Detail = $"{vm.Name} · {vm.Zone} · {vm.Status}; an active VM does not prove a job is running.",
                });
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
            or IOException or CryptographicException or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning(ex, "Could not read Google Cloud training status");
            result.CloudMessage = $"Google Cloud status unavailable: {ex.Message}";
        }
        return result;
    }

    private async Task<(string? Log, string? Message)> ReadProgressAsync(string token, string runId, CancellationToken ct)
    {
        var objectName = Uri.EscapeDataString($"jobs/{runId}/progress.log");
        var url = $"https://storage.googleapis.com/storage/v1/b/{Uri.EscapeDataString(Bucket)}/o/{objectName}?alt=media";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Range = new RangeHeaderValue(null, 16384);
        using var response = await _httpFactory.CreateClient(HttpClientName)
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return (null, "Progress log not uploaded yet (syncs every 5 minutes).");
        if (!response.IsSuccessStatusCode)
            return (null, $"Progress log unavailable (HTTP {(int)response.StatusCode}).");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var bytes = new byte[16384];
        var count = 0;
        while (count < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(count), ct);
            if (read == 0)
                break;
            count += read;
        }
        if (response.StatusCode == HttpStatusCode.OK && count == bytes.Length
            && await stream.ReadAsync(new byte[1], ct) != 0)
            return (null, "Progress log unavailable: Cloud Storage did not return the requested tail.");
        return (Encoding.UTF8.GetString(bytes, 0, count), "Cloud log may be up to 5 minutes old.");
    }

    private sealed record TrainingVm(string Name, string Zone, string Status, string Machine, string Job, string Created, string? RunId)
    {
        public bool IsActive => Status is "RUNNING" or "PROVISIONING" or "STAGING" or "REPAIRING";
    }

    private async Task<List<TrainingVm>> ListTrainingVmsAsync(string token, CancellationToken ct, string filter = TrainingLabelFilter)
    {
        var list = new List<TrainingVm>();
        string? pageToken = null;
        do
        {
            var url = $"https://compute.googleapis.com/compute/v1/projects/{ProjectId}/aggregated/instances?filter={Uri.EscapeDataString(filter)}"
                + (pageToken is null ? "" : $"&pageToken={Uri.EscapeDataString(pageToken)}");
            using var resp = await SendGcpAsync(HttpMethod.Get, url, token, body: null, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"listing VMs failed ({(int)resp.StatusCode}): {GcpErrorMessage(text)}");
            var data = JsonNode.Parse(text);
            if (data?["items"] is JsonObject items)
            {
                foreach (var (_, scope) in items)
                {
                    if (scope?["instances"] is not JsonArray instances)
                        continue;
                    foreach (var vm in instances)
                        list.Add(new TrainingVm(
                            vm?["name"]?.GetValue<string>() ?? "?",
                            LastSegment(vm?["zone"]?.GetValue<string>()),
                            vm?["status"]?.GetValue<string>() ?? "UNKNOWN",
                            LastSegment(vm?["machineType"]?.GetValue<string>()),
                            vm?["labels"]?["po-job"]?.GetValue<string>() ?? "?",
                            vm?["creationTimestamp"]?.GetValue<string>() ?? "?",
                            vm?["labels"]?["po-run"]?.GetValue<string>()));
                }
            }
            pageToken = data?["nextPageToken"]?.GetValue<string>();
        } while (!string.IsNullOrEmpty(pageToken));
        return list;
    }

    private async Task EnsureBucketAsync(string token, string location, CancellationToken ct)
    {
        var checkUrl = $"https://storage.googleapis.com/storage/v1/b/{Uri.EscapeDataString(Bucket)}";
        using var checkResp = await SendGcpAsync(HttpMethod.Get, checkUrl, token, body: null, ct);
        if (checkResp.IsSuccessStatusCode)
            return;

        var createUrl = $"https://storage.googleapis.com/storage/v1/b?project={Uri.EscapeDataString(ProjectId)}";
        var body = new JsonObject
        {
            ["name"] = Bucket,
            ["location"] = location.ToUpperInvariant(),
            ["iamConfiguration"] = new JsonObject
            {
                ["uniformBucketLevelAccess"] = new JsonObject { ["enabled"] = true },
                ["publicAccessPrevention"] = "enforced",
            },
        }.ToJsonString();

        using var createResp = await SendGcpAsync(HttpMethod.Post, createUrl, token, body, ct);
        if (!createResp.IsSuccessStatusCode && createResp.StatusCode != HttpStatusCode.Conflict)
        {
            var detail = await createResp.Content.ReadAsStringAsync(ct);
            _logger.LogWarning("Could not ensure GCS bucket {Bucket}: {Status} {Detail}", Bucket, createResp.StatusCode, detail);
        }
    }

    private async Task<HttpResponseMessage> SendGcpAsync(HttpMethod method, string url, string token, string? body, CancellationToken ct)
    {
        var client = _httpFactory.CreateClient(HttpClientName);
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return await client.SendAsync(req, ct);
    }

    private Task<string> GetAccessTokenAsync(CancellationToken ct) =>
        !string.IsNullOrWhiteSpace(ServiceAccountJson)
            ? GetServiceAccountTokenAsync(ct)
            : GetGcloudTokenAsync(ct);

    /// <summary>Local PC only: the owner's own gcloud login (the CLI the PoBoxUnreal launchers use).</summary>
    private async Task<string> GetGcloudTokenAsync(CancellationToken ct)
    {
        var gcloud = _gcloud.Value ?? throw new InvalidOperationException("gcloud was not found.");
        var psi = new ProcessStartInfo
        {
            FileName = gcloud,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("auth");
        psi.ArgumentList.Add("print-access-token");
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Could not start gcloud.");
        var stdout = proc.StandardOutput.ReadToEndAsync(ct);
        var stderr = proc.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        await proc.WaitForExitAsync(timeout.Token);
        var token = (await stdout).Trim();
        if (proc.ExitCode != 0 || token.Length == 0)
            throw new InvalidOperationException($"gcloud auth print-access-token failed — run `gcloud auth login`. {(await stderr).Trim()}");
        return token;
    }

    private async Task<string> GetServiceAccountTokenAsync(CancellationToken ct) => await GetServiceAccountTokenAsync(CloudPlatformScope, ct);

    private const string CloudPlatformScope = "https://www.googleapis.com/auth/cloud-platform";

    private async Task<string> GetServiceAccountTokenAsync(string scope, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(ServiceAccountJson!);
        var root = doc.RootElement;
        var clientEmail = root.GetProperty("client_email").GetString()!;
        var privateKeyPem = root.GetProperty("private_key").GetString()!;
        var tokenUri = root.TryGetProperty("token_uri", out var tu) && tu.GetString() is { Length: > 0 } uri
            ? uri
            : "https://oauth2.googleapis.com/token";

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var headerJson = """{"alg":"RS256","typ":"JWT"}""";
        var claims = new JsonObject
        {
            ["iss"] = clientEmail,
            // IAM roles (setup-gcp-training.ps1) limit what the key can do; a token handed to another service is narrowed.
            ["scope"] = scope,
            ["aud"] = tokenUri,
            ["iat"] = now,
            ["exp"] = now + 3600,
        }.ToJsonString();

        var unsignedToken = $"{Base64Url(Encoding.UTF8.GetBytes(headerJson))}.{Base64Url(Encoding.UTF8.GetBytes(claims))}";
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);
        var signature = rsa.SignData(Encoding.UTF8.GetBytes(unsignedToken), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var assertion = $"{unsignedToken}.{Base64Url(signature)}";

        var client = _httpFactory.CreateClient(HttpClientName);
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
            ["assertion"] = assertion,
        });
        using var resp = await client.PostAsync(tokenUri, content, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Google OAuth token exchange failed ({(int)resp.StatusCode}): {TrimError(body)}");

        using var tokenDoc = JsonDocument.Parse(body);
        return tokenDoc.RootElement.GetProperty("access_token").GetString()!;
    }

    private string? FindGcloud()
    {
        if (!_env.IsDevelopment())
            return null;

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in new[] { "gcloud.cmd", "gcloud.exe", "gcloud" })
            {
                var candidate = Path.Combine(dir.Trim(), name);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Google", "Cloud SDK", "google-cloud-sdk", "bin", "gcloud.cmd");
        return File.Exists(local) ? local : null;
    }

    private TrainActionResponse Fail(string output) => new() { Ok = false, Mode = Mode, Output = output };

    private TrainActionResponse Unconfigured() => new()
    {
        Ok = false,
        Mode = "unconfigured",
        Output =
            "Google Cloud training from Azure needs a GCP service-account key in Key Vault (kv-poshared2).\n" +
            "Run once on your PC:\n" +
            $"  pwsh ./scripts/setup-gcp-training.ps1 -ProjectId {ProjectId}\n" +
            "Locally, `gcloud auth login` is enough.",
    };

    private static GlobalCloudProfileDto DefaultProfile(bool gpu) => gpu
        ? new GlobalCloudProfileDto
        {
            MachineTypes = ["g2-standard-8"],
            Zones = ["us-central1-a", "us-central1-b", "us-central1-c"],
            ImageFamilies = ["common-cu129-ubuntu-2204-nvidia-580"],
            ImageProject = "deeplearning-platform-release",
            BootDiskSize = "150GB",
        }
        : new GlobalCloudProfileDto
        {
            MachineTypes = ["c2d-highcpu-8", "n2d-highcpu-8", "e2-highcpu-8"],
            Zones = ["us-central1-a", "us-central1-b", "us-central1-c", "us-central1-f"],
            ImageFamilies = ["ubuntu-2204-lts"],
            ImageProject = "ubuntu-os-cloud",
            BootDiskSize = "50GB",
        };

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private static string LastSegment(string? url) =>
        string.IsNullOrEmpty(url) ? "?" : url[(url.LastIndexOf('/') + 1)..];

    private static string? TryReadProjectIdFromKey(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("project_id", out var p) ? p.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The <c>error.message</c> of a Google API error body, or the trimmed body.</summary>
    /// <summary>
    /// Polls a Compute Engine insert operation until it is DONE (at most ~90 s): the error, if any, and whether it is a
    /// quota error. An operation still running at the deadline counts as started (the VM is on its way).
    /// </summary>
    private async Task<(string? Failure, bool Quota)> WaitForInsertAsync(string token, string operationJson, CancellationToken ct)
    {
        var (done, error, code, selfLink) = TrainingPayloadBuilder.ReadOperation(operationJson);
        for (var attempt = 0; !done && selfLink is not null && attempt < 45; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            using var poll = await SendGcpAsync(HttpMethod.Get, selfLink, token, body: null, ct);
            if (!poll.IsSuccessStatusCode)
                break;
            (done, error, code, selfLink) = TrainingPayloadBuilder.ReadOperation(await poll.Content.ReadAsStringAsync(ct));
        }

        if (!done)
            _logger.LogWarning("VM insert operation still running after the wait; treating it as started");
        return error is null ? (null, false) : ($"{code}: {TrimError(error)}", TrainingPayloadBuilder.IsQuotaError(code));
    }

    internal static string GcpErrorMessage(string body)
    {
        try
        {
            if (JsonNode.Parse(body)?["error"]?["message"]?.GetValue<string>() is { Length: > 0 } message)
                return TrimError(message);
        }
        catch (JsonException)
        {
        }

        return TrimError(body);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string TrimError(string text) =>
        text.Length <= 300 ? text : text[..300] + "…";
}
