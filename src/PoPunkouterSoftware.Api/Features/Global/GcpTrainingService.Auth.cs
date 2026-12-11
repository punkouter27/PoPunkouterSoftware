using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

public sealed partial class GcpTrainingService
{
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
