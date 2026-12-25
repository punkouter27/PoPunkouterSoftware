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
public sealed partial class GcpTrainingService
{
    public const string HttpClientName = HttpClients.GcpTraining;
    public const string DefaultProject = "po-rl-training-7106";
    private const string TrainingLabelFilter = "labels.purpose=rl-training";

    private readonly IHttpClientFactory _httpFactory;
    private readonly IConfiguration _config;
    private readonly IWebHostEnvironment _env;
    private readonly GlobalDataStore _store;
    private readonly ILogger<GcpTrainingService> _logger;
    private readonly UniteRunArchive? _runArchive;
    private readonly Lazy<string?> _gcloud;

    public GcpTrainingService(
        IHttpClientFactory httpFactory,
        IConfiguration config,
        IWebHostEnvironment env,
        GlobalDataStore store,
        ILogger<GcpTrainingService> logger,
        UniteRunArchive? runArchive = null)
    {
        _httpFactory = httpFactory;
        _config = config;
        _env = env;
        _store = store;
        _logger = logger;
        _runArchive = runArchive;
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
        TrainingPayloadBuilder.AzureUploadTarget? azureUpload = null;
        if (!dry && _runArchive?.IsEnabled == true
            && await _runArchive.GenerateUploadSasAsync(TimeSpan.FromHours(hours + 2), ct) is { } uploadSas)
        {
            azureUpload = new TrainingPayloadBuilder.AzureUploadTarget(uploadSas.ContainerUrl, uploadSas.SasQuery);
        }
        var script = TrainingPayloadBuilder.BuildGcpStartupScript(job, runId, hours, bucketUri, files, azureUpload);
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
            if (_runArchive?.IsEnabled == true)
                preview.AppendLine(CultureInfo.InvariantCulture, $"Azure   : unite-runs/{runId}/ (direct cloud upload on sync & completion)");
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
            if (device == "cpu" && active.Count > 0)
            {
                var busy = active[0];
                return new TrainActionResponse
                {
                    Ok = false,
                    Mode = "quota-busy",
                    Output = $"Google Cloud's CPU VM is busy ({busy.Name} in {busy.Zone} is running {busy.Job}).",
                };
            }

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
                                return new TrainActionResponse
                                {
                                    Ok = false,
                                    Mode = "quota-busy",
                                    Output = $"Google Cloud has no CPU quota left for another {device.ToUpperInvariant()} VM (the project allows 12 vCPUs). " +
                                             "A VM that just stopped can hold its quota for a minute or two while it is deleted: try again shortly.\n" +
                                             string.Join("\n", errors),
                                };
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

}
