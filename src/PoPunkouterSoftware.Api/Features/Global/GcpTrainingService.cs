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
/// Runs RL training on a Google Cloud Spot L4 GPU VM (<c>g2-standard-8</c>) and streams
/// checkpoints to Cloud Storage — covered by free Google Cloud credits (no Vertex AI / Gemini
/// endpoints are called).
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item>When <c>Gcp:ServiceAccountJson</c> is configured (Key Vault secret
///     <c>PoPunkouterSoftware--Gcp--ServiceAccountJson</c>), calls the Compute Engine REST API
///     directly from Azure or locally; the VM clones the repo from GitHub, runs the trainer,
///     streams checkpoints to GCS, and stops itself when finished.</item>
///   <item>When running locally without a service account key, falls back to
///     <c>scripts/gcp/gcp_queue.py</c> using the local <c>gcloud</c> CLI login (which packs and
///     uploads the local repo tree).</item>
///   <item>Dry-run works in every mode without calling GCP or spending credits.</item>
/// </list>
/// </remarks>
public sealed class GcpTrainingService
{
    public const string HttpClientName = "gcp-api";
    private const string DefaultProject = "poredomedia-publishing";
    private const string DefaultInstance = "po-rl-runner";
    private const string DefaultMachineType = TrainingPayloadBuilder.DefaultMachineType;
    private static readonly string[] DefaultZones = ["us-east4-a", "us-east4-b", "us-east4-c"];

    private readonly IHttpClientFactory _httpFactory;
    private readonly IConfiguration _config;
    private readonly IWebHostEnvironment _env;
    private readonly GlobalDataStore _store;
    private readonly LocalTrainingService _local;
    private readonly ILogger<GcpTrainingService> _logger;
    private readonly string? _gcpQueueScript;

    public GcpTrainingService(
        IHttpClientFactory httpFactory,
        IConfiguration config,
        IWebHostEnvironment env,
        GlobalDataStore store,
        LocalTrainingService local,
        ILogger<GcpTrainingService> logger)
    {
        _httpFactory = httpFactory;
        _config = config;
        _env = env;
        _store = store;
        _local = local;
        _logger = logger;

        var script = _local.RepoRoot is null ? null : Path.Combine(_local.RepoRoot, "scripts", "gcp", "gcp_queue.py");
        _gcpQueueScript = script is not null && File.Exists(script) ? script : null;
    }

    private string? ServiceAccountJson => _config["Gcp:ServiceAccountJson"];

    /// <summary>The configured GCP project id, or the default <c>poredomedia-publishing</c>.</summary>
    public string ProjectId =>
        !string.IsNullOrWhiteSpace(_config["Gcp:ProjectId"])
            ? _config["Gcp:ProjectId"]!.Trim()
            : TryReadProjectIdFromKey(ServiceAccountJson) ?? DefaultProject;

    /// <summary>How cloud training will execute on this host: <c>gcp-api</c>, <c>local-cli</c>, or <c>unconfigured</c>.</summary>
    public string Mode =>
        !string.IsNullOrWhiteSpace(ServiceAccountJson)
            ? "gcp-api"
            : _env.IsDevelopment() && _gcpQueueScript is not null
                ? "local-cli"
                : "unconfigured";

    public async Task<TrainActionResponse> ExecuteAsync(CloudTrainRequest request, CancellationToken ct)
    {
        var action = (request.Action ?? "run").Trim().ToLowerInvariant();
        return action switch
        {
            "run" => await RunJobAsync(request, ct),
            "status" => await GetStatusAsync(ct),
            "stop" => await StopVmAsync(ct),
            _ => new TrainActionResponse { Ok = false, Mode = Mode, Output = $"Unknown cloud action '{request.Action}'." },
        };
    }

    private async Task<TrainActionResponse> RunJobAsync(CloudTrainRequest request, CancellationToken ct)
    {
        var queue = _store.LoadQueue();
        var job = queue.CloudJobs.FirstOrDefault(j => string.Equals(j.Id, request.JobId, StringComparison.Ordinal));
        if (job is null)
        {
            return new TrainActionResponse
            {
                Ok = false,
                Mode = Mode,
                Output = $"Cloud job '{request.JobId}' is not in the catalog.",
            };
        }

        var hours = TrainingPayloadBuilder.ClampHours(request.Hours ?? job.Hours ?? 6);
        var runId = $"{job.Id}_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}";
        var bucket = $"{ProjectId}-po-rl-runs";
        var bucketUri = $"gs://{bucket}/jobs/{runId}";

        if (request.Dry)
        {
            var script = TrainingPayloadBuilder.BuildGcpStartupScript(job, runId, hours, bucketUri, githubToken: null, redactToken: true);
            var preview = new StringBuilder();
            preview.AppendLine(CultureInfo.InvariantCulture, $"DRY RUN — nothing started, $0 spent (mode: {Mode})");
            preview.AppendLine(CultureInfo.InvariantCulture, $"Project : {ProjectId}");
            preview.AppendLine(CultureInfo.InvariantCulture, $"VM      : {DefaultInstance} ({DefaultMachineType}, Spot 1x NVIDIA L4, zones: {string.Join(", ", DefaultZones)})");
            preview.AppendLine(CultureInfo.InvariantCulture, $"Job     : {job.Id} ({job.Repo ?? job.Source}) for {hours:0.##} h");
            preview.AppendLine(CultureInfo.InvariantCulture, $"Bucket  : {bucketUri}");
            preview.AppendLine();
            preview.AppendLine("--- VM startup-script ---");
            preview.Append(script);
            return new TrainActionResponse { Ok = true, Mode = Mode, RunId = runId, Output = preview.ToString() };
        }

        if (Mode == "gcp-api")
            return await StartViaGcpApiAsync(job, runId, hours, bucket, bucketUri, ct);

        if (Mode == "local-cli")
            return RunLocalGcpCli("run", job.Id, hours, dry: false);

        return new TrainActionResponse
        {
            Ok = false,
            Mode = "unconfigured",
            Output =
                "Google Cloud training from Azure needs a GCP Service Account key in Key Vault (kv-poshared2).\n" +
                "Run once on your PC:\n" +
                "  pwsh ./scripts/setup-gcp-training.ps1 -ProjectId " + ProjectId + "\n" +
                "This creates a least-privilege Compute + Storage service account (covered by your free GCP credits) " +
                "and stores PoPunkouterSoftware--Gcp--ServiceAccountJson in kv-poshared2.",
        };
    }

    private async Task<TrainActionResponse> GetStatusAsync(CancellationToken ct)
    {
        if (Mode == "local-cli")
            return RunLocalGcpCli("status", jobId: null, hours: null, dry: false);

        if (Mode != "gcp-api")
        {
            return new TrainActionResponse
            {
                Ok = false,
                Mode = "unconfigured",
                Output = "GCP Service Account key is not configured yet. Run pwsh ./scripts/setup-gcp-training.ps1 once on your PC.",
            };
        }

        try
        {
            var token = await GetAccessTokenAsync(ct);
            var (zone, status) = await FindInstanceAsync(token, ct);
            if (zone is null)
            {
                return new TrainActionResponse
                {
                    Ok = true,
                    Mode = "gcp-api",
                    Output = $"VM '{DefaultInstance}' does not exist in {ProjectId} ({string.Join(", ", DefaultZones)}) — $0/hr compute cost.",
                };
            }

            return new TrainActionResponse
            {
                Ok = true,
                Mode = "gcp-api",
                Output = $"VM '{DefaultInstance}' in {ProjectId}/{zone}: {status}",
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GCP status check failed");
            return new TrainActionResponse { Ok = false, Mode = "gcp-api", Output = $"GCP status check failed: {ex.Message}" };
        }
    }

    private async Task<TrainActionResponse> StopVmAsync(CancellationToken ct)
    {
        if (Mode == "local-cli")
            return RunLocalGcpCli("down", jobId: null, hours: null, dry: false);

        if (Mode != "gcp-api")
        {
            return new TrainActionResponse
            {
                Ok = false,
                Mode = "unconfigured",
                Output = "GCP Service Account key is not configured yet. Run pwsh ./scripts/setup-gcp-training.ps1 once on your PC.",
            };
        }

        try
        {
            var token = await GetAccessTokenAsync(ct);
            var (zone, status) = await FindInstanceAsync(token, ct);
            if (zone is null)
            {
                return new TrainActionResponse
                {
                    Ok = true,
                    Mode = "gcp-api",
                    Output = $"VM '{DefaultInstance}' does not exist — nothing to stop.",
                };
            }

            if (string.Equals(status, "TERMINATED", StringComparison.OrdinalIgnoreCase))
            {
                return new TrainActionResponse
                {
                    Ok = true,
                    Mode = "gcp-api",
                    Output = $"VM '{DefaultInstance}' in {zone} is already stopped (TERMINATED).",
                };
            }

            var url = $"https://compute.googleapis.com/compute/v1/projects/{ProjectId}/zones/{zone}/instances/{DefaultInstance}/stop";
            using var resp = await SendGcpAsync(HttpMethod.Post, url, token, body: null, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var detail = await resp.Content.ReadAsStringAsync(ct);
                return new TrainActionResponse { Ok = false, Mode = "gcp-api", Output = $"Stop failed ({(int)resp.StatusCode}): {detail}" };
            }

            return new TrainActionResponse
            {
                Ok = true,
                Mode = "gcp-api",
                Output = $"Stop requested for '{DefaultInstance}' in {ProjectId}/{zone}. Compute billing stops once terminated.",
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GCP VM stop failed");
            return new TrainActionResponse { Ok = false, Mode = "gcp-api", Output = $"GCP stop failed: {ex.Message}" };
        }
    }

    private async Task<TrainActionResponse> StartViaGcpApiAsync(
        GlobalCloudJobDto job,
        string runId,
        double hours,
        string bucket,
        string bucketUri,
        CancellationToken ct)
    {
        try
        {
            var token = await GetAccessTokenAsync(ct);
            await EnsureBucketAsync(token, bucket, ct);

            var startupScript = TrainingPayloadBuilder.BuildGcpStartupScript(job, runId, hours, bucketUri, _config["GitHub:PersonalAccessToken"], redactToken: false);
            var (existingZone, existingStatus) = await FindInstanceAsync(token, ct);

            if (existingZone is not null)
            {
                if (string.Equals(existingStatus, "RUNNING", StringComparison.OrdinalIgnoreCase))
                {
                    return new TrainActionResponse
                    {
                        Ok = false,
                        Mode = "gcp-api",
                        Output = $"VM '{DefaultInstance}' in {existingZone} is already RUNNING. Stop it first or wait for the current job to finish.",
                    };
                }

                // Update startup-script metadata and start the stopped VM.
                var getUrl = $"https://compute.googleapis.com/compute/v1/projects/{ProjectId}/zones/{existingZone}/instances/{DefaultInstance}";
                using var getResp = await SendGcpAsync(HttpMethod.Get, getUrl, token, body: null, ct);
                getResp.EnsureSuccessStatusCode();
                var doc = JsonNode.Parse(await getResp.Content.ReadAsStringAsync(ct))?.AsObject();
                var fingerprint = doc?["metadata"]?["fingerprint"]?.GetValue<string>() ?? "";

                var metaPayload = new JsonObject
                {
                    ["fingerprint"] = fingerprint,
                    ["items"] = new JsonArray
                    {
                        new JsonObject { ["key"] = "install-nvidia-driver", ["value"] = "True" },
                        new JsonObject { ["key"] = "startup-script", ["value"] = startupScript },
                    },
                };

                using var metaResp = await SendGcpAsync(HttpMethod.Post, $"{getUrl}/setMetadata", token, metaPayload.ToJsonString(), ct);
                if (!metaResp.IsSuccessStatusCode)
                {
                    var detail = await metaResp.Content.ReadAsStringAsync(ct);
                    return new TrainActionResponse { Ok = false, Mode = "gcp-api", Output = $"Failed to set VM metadata ({(int)metaResp.StatusCode}): {detail}" };
                }

                using var startResp = await SendGcpAsync(HttpMethod.Post, $"{getUrl}/start", token, body: null, ct);
                if (!startResp.IsSuccessStatusCode)
                {
                    var detail = await startResp.Content.ReadAsStringAsync(ct);
                    return new TrainActionResponse { Ok = false, Mode = "gcp-api", Output = $"Failed to start VM ({(int)startResp.StatusCode}): {detail}" };
                }

                _logger.LogInformation("Started GCP Spot L4 VM {Instance} in {Zone} for {JobId} ({RunId})", DefaultInstance, existingZone, job.Id, runId);
                return new TrainActionResponse
                {
                    Ok = true,
                    Mode = "gcp-api",
                    RunId = runId,
                    Output =
                        $"Started '{DefaultInstance}' in {ProjectId}/{existingZone} for {job.Id} ({hours:0.##} h).\n" +
                        $"Run ID      : {runId}\n" +
                        $"Checkpoints : {bucketUri}\n" +
                        $"Pull later  : python scripts/gcp/gcp_queue.py pull --job {job.Id} --run-id {runId} --into-repo\n" +
                        "The VM shuts itself down automatically when finished.",
                };
            }

            // Create a new Spot L4 VM, trying each configured zone until one has capacity.
            var maxSeconds = (int)Math.Ceiling((hours + 1.0) * 3600);
            var errors = new List<string>();
            foreach (var zone in DefaultZones)
            {
                var body = TrainingPayloadBuilder.BuildCreateInstanceJson(zone, DefaultInstance, startupScript, maxSeconds);
                var createUrl = $"https://compute.googleapis.com/compute/v1/projects/{ProjectId}/zones/{zone}/instances";
                using var createResp = await SendGcpAsync(HttpMethod.Post, createUrl, token, body, ct);
                if (createResp.IsSuccessStatusCode)
                {
                    _logger.LogInformation("Created GCP Spot L4 VM {Instance} in {Zone} for {JobId} ({RunId})", DefaultInstance, zone, job.Id, runId);
                    return new TrainActionResponse
                    {
                        Ok = true,
                        Mode = "gcp-api",
                        RunId = runId,
                        Output =
                            $"Created Spot L4 VM '{DefaultInstance}' in {ProjectId}/{zone} for {job.Id} ({hours:0.##} h).\n" +
                            $"Run ID      : {runId}\n" +
                            $"Checkpoints : {bucketUri}\n" +
                            $"Pull later  : python scripts/gcp/gcp_queue.py pull --job {job.Id} --run-id {runId} --into-repo\n" +
                            "The VM installs drivers + uv on first boot, clones the repo, streams checkpoints every 5 min, and shuts itself down when done.",
                    };
                }

                var detail = await createResp.Content.ReadAsStringAsync(ct);
                errors.Add($"{zone}: {(int)createResp.StatusCode} {TrimError(detail)}");
            }

            return new TrainActionResponse
            {
                Ok = false,
                Mode = "gcp-api",
                Output = "Could not create Spot L4 VM in any zone:\n" + string.Join("\n", errors),
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GCP cloud training launch failed for {JobId}", job.Id);
            return new TrainActionResponse { Ok = false, Mode = "gcp-api", Output = $"GCP launch failed: {ex.Message}" };
        }
    }

    private TrainActionResponse RunLocalGcpCli(string command, string? jobId, double? hours, bool dry)
    {
        var args = new StringBuilder($"\"{_gcpQueueScript}\"");
        if (dry)
            args.Append(" --dry-run");
        args.Append(' ').Append(command);
        if (command == "run" && !string.IsNullOrWhiteSpace(jobId))
        {
            args.Append(" --job ").Append(jobId);
            if (hours is { } h)
                args.Append(CultureInfo.InvariantCulture, $" --hours {h:0.##}");
        }

        if (command == "status" || dry)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "python",
                Arguments = args.ToString(),
                WorkingDirectory = _local.RepoRoot!,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc is null)
                return new TrainActionResponse { Ok = false, Mode = "local-cli", Output = "Could not start python." };
            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(TimeSpan.FromMinutes(2));
            var combined = (stdout + "\n" + stderr).Trim();
            return new TrainActionResponse { Ok = proc.ExitCode == 0, Mode = "local-cli", Output = combined };
        }

        var consolePsi = new ProcessStartInfo
        {
            FileName = "cmd",
            Arguments = $"/k python {args}",
            WorkingDirectory = _local.RepoRoot!,
            UseShellExecute = true,
        };
        Process.Start(consolePsi);
        return new TrainActionResponse
        {
            Ok = true,
            Mode = "local-cli",
            Output = command == "run"
                ? $"Sending {jobId} to your Google Cloud Spot L4 VM ({hours:0.##} h) in a new console window via gcp_queue.py."
                : $"gcp_queue.py {command} started in a new console window.",
        };
    }

    private async Task EnsureBucketAsync(string token, string bucket, CancellationToken ct)
    {
        var checkUrl = $"https://storage.googleapis.com/storage/v1/b/{Uri.EscapeDataString(bucket)}";
        using var checkResp = await SendGcpAsync(HttpMethod.Get, checkUrl, token, body: null, ct);
        if (checkResp.IsSuccessStatusCode)
            return;

        var createUrl = $"https://storage.googleapis.com/storage/v1/b?project={Uri.EscapeDataString(ProjectId)}";
        var body = new JsonObject
        {
            ["name"] = bucket,
            ["location"] = "US-EAST4",
            ["iamConfiguration"] = new JsonObject
            {
                ["uniformBucketLevelAccess"] = new JsonObject { ["enabled"] = true },
            },
        }.ToJsonString();

        using var createResp = await SendGcpAsync(HttpMethod.Post, createUrl, token, body, ct);
        if (!createResp.IsSuccessStatusCode && createResp.StatusCode != HttpStatusCode.Conflict)
        {
            var detail = await createResp.Content.ReadAsStringAsync(ct);
            _logger.LogWarning("Could not ensure GCS bucket {Bucket}: {Status} {Detail}", bucket, createResp.StatusCode, detail);
        }
    }

    private async Task<(string? Zone, string? Status)> FindInstanceAsync(string token, CancellationToken ct)
    {
        foreach (var zone in DefaultZones)
        {
            var url = $"https://compute.googleapis.com/compute/v1/projects/{ProjectId}/zones/{zone}/instances/{DefaultInstance}";
            using var resp = await SendGcpAsync(HttpMethod.Get, url, token, body: null, ct);
            if (resp.StatusCode == HttpStatusCode.NotFound)
                continue;
            if (!resp.IsSuccessStatusCode)
                continue;
            var doc = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct))?.AsObject();
            return (zone, doc?["status"]?.GetValue<string>() ?? "UNKNOWN");
        }

        return (null, null);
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

    private async Task<string> GetAccessTokenAsync(CancellationToken ct)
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
            ["scope"] = "https://www.googleapis.com/auth/compute https://www.googleapis.com/auth/devstorage.read_write",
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

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string TrimError(string text) =>
        text.Length <= 300 ? text : text[..300] + "…";
}
