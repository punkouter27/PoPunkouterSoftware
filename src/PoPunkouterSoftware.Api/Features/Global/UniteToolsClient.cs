using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Calls the UNITE tools service (scripts/unite-tools-service, an Azure Container App that scales to zero; owner,
/// 2026-12-09) for the Python half of Step 1 when the site runs in Azure: MuJoCo previews, and building a model made
/// from code into the blob store. Configured by <c>UniteTools:BaseUrl</c> and <c>UniteTools:ApiKey</c> (Key Vault).
/// </summary>
/// <remarks>The first call after a quiet spell wakes the container, which takes up to about half a minute.</remarks>
public sealed class UniteToolsClient(IHttpClientFactory factory, IConfiguration config, ILogger<UniteToolsClient> logger)
{
    public const string HttpClientName = "unite-tools";
    private const string KeyHeader = "X-Unite-Key";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions SnakeCase = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private string? BaseUrl => config["UniteTools:BaseUrl"] is { Length: > 0 } u ? u.TrimEnd('/') : null;
    private string? ApiKey => config["UniteTools:ApiKey"] is { Length: > 0 } k ? k : null;

    /// <summary>True when the service address and key are set on this host.</summary>
    public bool IsConfigured => BaseUrl is not null && ApiKey is not null;

    /// <summary><c>UniteTools:UseOnPc</c>: on the PC, build through the service as Azure does (to test that path).</summary>
    public bool UseOnPc => IsConfigured && string.Equals(config["UniteTools:UseOnPc"], "true", StringComparison.OrdinalIgnoreCase);

    public Task<(ModelGeneratePreviewDto? Preview, string? Problem)> PreviewPresetAsync(ModelPreviewPresetRequest request, CancellationToken ct) =>
        PreviewAsync("/preview/preset", new
        {
            kind = request.Kind,
            segments = request.Segments,
            legs = request.Legs,
            armrests = request.Armrests,
            doors = request.Doors,
            passive = request.Passive,
        }, ct);

    public Task<(ModelGeneratePreviewDto? Preview, string? Problem)> PreviewMjcfAsync(string mjcf, string kind, string category, CancellationToken ct) =>
        PreviewAsync("/preview/mjcf", new { mjcf, kind, category }, ct);

    /// <summary>Starts a build of a model made from code; the job is then read with <see cref="GetJobAsync"/>.</summary>
    public Task<(RemoteJob? Job, string? Problem)> StartBuildAsync(object body, CancellationToken ct) =>
        StartJobAsync("/models", body, ct);

    /// <summary>Starts Mark Complete of a finished cloud run (brains.py publish + run_report.py); read with <see cref="GetJobAsync"/>.</summary>
    public Task<(RemoteJob? Job, string? Problem)> StartPublishAsync(object body, CancellationToken ct) =>
        StartJobAsync("/brains/publish", body, ct);

    /// <summary>Starts a GitHub model-pack export job inside the tools service; read with <see cref="GetJobAsync"/>.</summary>
    public Task<(RemoteJob? Job, string? Problem)> StartExportPackAsync(object body, CancellationToken ct) =>
        StartJobAsync("/export/pack", body, ct);

    private async Task<(RemoteJob? Job, string? Problem)> StartJobAsync(string path, object body, CancellationToken ct)
    {
        try
        {
            using var response = await Send(HttpMethod.Post, path, body, ct);
            if (response.StatusCode == HttpStatusCode.Accepted)
                return (await response.Content.ReadFromJsonAsync<RemoteJob>(Web, ct), null);
            return (null, await ProblemAsync(response, ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(ex, "The UNITE tools service could not start {Path}", path);
            return (null, "The UNITE tools service could not be reached. Try again in a minute.");
        }
    }

    public async Task<RemoteJob?> GetJobAsync(string jobId, CancellationToken ct)
    {
        try
        {
            using var response = await Send(HttpMethod.Get, $"/models/jobs/{Uri.EscapeDataString(jobId)}", null, ct);
            return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<RemoteJob>(Web, ct) : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogInformation(ex, "Polling UNITE tools job {Job} failed; will retry", jobId);
            return null;
        }
    }

    /// <summary>Deletes a cloud model's blobs: (200, null) on success, else the status and why not.</summary>
    public async Task<(int Status, string? Problem)> DeleteAsync(string id, CancellationToken ct)
    {
        try
        {
            using var response = await Send(HttpMethod.Delete, $"/models/{Uri.EscapeDataString(id)}", null, ct);
            return response.IsSuccessStatusCode ? (200, null) : ((int)response.StatusCode, await ProblemAsync(response, ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "The UNITE tools service could not delete {Id}", id);
            return (503, "The UNITE tools service could not be reached. Try again in a minute.");
        }
    }

    /// <summary>
    /// Deletes a git-committed model from <c>PoPunkouterSoftware</c> via the tools service (sparse clone +
    /// <c>remove_model.py</c> + commit &amp; push): returns (200, sha, null) on success, else status and why not.
    /// </summary>
    public async Task<(int Status, string? Sha, string? Problem)> DeleteRepoModelAsync(
        string modelId, string owner, string repo, string githubToken, CancellationToken ct)
    {
        try
        {
            using var response = await Send(HttpMethod.Post, "/models/delete-repo",
                new { modelId, owner, repo, githubToken }, ct);
            if (!response.IsSuccessStatusCode)
                return ((int)response.StatusCode, null, await ProblemAsync(response, ct));
            var result = await response.Content.ReadFromJsonAsync<DeleteRepoResult>(Web, ct);
            return (200, result?.Sha, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(ex, "The UNITE tools service could not delete repo model {Id}", modelId);
            return (503, null, "The UNITE tools service could not be reached to delete the repo model. Try again in a minute.");
        }
    }

    private sealed class DeleteRepoResult
    {
        public string? Sha { get; set; }
    }

    /// <summary>
    /// Unpublishes a model's brains from the shared cloud index: returns the names removed, or why not.
    /// </summary>
    public Task<(List<string> Removed, string? Problem)> RemoveBrainsAsync(string creature, CancellationToken ct) =>
        RemoveBrainsAsync(creature, allowBuiltIn: false, keepBlobs: false, ct);

    /// <summary>
    /// Unpublishes a model's brains (built-in or cloud) from the shared cloud index using <c>ca-unite-tools</c>'s
    /// blob-contributor identity.
    /// </summary>
    public async Task<(List<string> Removed, string? Problem)> RemoveBrainsAsync(
        string creature, bool allowBuiltIn, bool keepBlobs, CancellationToken ct)
    {
        try
        {
            using var response = await Send(HttpMethod.Post, "/brains/remove", new { creature, allowBuiltIn, keepBlobs }, ct);
            if (!response.IsSuccessStatusCode)
                return ([], await ProblemAsync(response, ct));
            var result = await response.Content.ReadFromJsonAsync<RemoveResult>(Web, ct);
            return ([.. (result?.Removed ?? []).Where(n => !string.IsNullOrWhiteSpace(n))], null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(ex, "The UNITE tools service could not unpublish the brains of {Creature}", creature);
            return ([], "The UNITE tools service could not be reached to unpublish the brains.");
        }
    }

    /// <summary>
    /// Unpublishes one published brain (by 64-hex SHA-256) from the shared cloud index while keeping blobs intact.
    /// </summary>
    public async Task<(List<string> Removed, string? Problem)> RemoveBrainByShaAsync(string sha, CancellationToken ct)
    {
        try
        {
            using var response = await Send(HttpMethod.Post, "/brains/remove", new { sha }, ct);
            if (!response.IsSuccessStatusCode)
                return ([], await ProblemAsync(response, ct));
            var result = await response.Content.ReadFromJsonAsync<RemoveResult>(Web, ct);
            return ([.. (result?.Removed ?? []).Where(n => !string.IsNullOrWhiteSpace(n))], null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(ex, "The UNITE tools service could not unpublish brain {Sha}", sha);
            return ([], "The UNITE tools service could not be reached to unpublish the brain.");
        }
    }

    private sealed class RemoveResult
    {
        public List<string>? Removed { get; set; }
    }

    /// <summary>
    /// The PC's check of an AI-written reward plug-in (AST rules + 20 MuJoCo steps on <paramref name="creature"/>), run
    /// by the service. Ran is false when the service could not run it (busy, unreachable): the caller then skips it.
    /// </summary>
    public async Task<(bool Ran, bool Ok, List<string> Terms, string? Error)> SmokeSkillAsync(
        string creature, string skill, string code, string spec, CancellationToken ct)
    {
        try
        {
            using var response = await Send(HttpMethod.Post, "/skills/smoke", new { creature, skill, code, spec }, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogInformation("The UNITE tools service did not run the smoke check for {Skill}: {Problem}", skill, await ProblemAsync(response, ct));
                return (false, false, [], null);
            }
            var result = await response.Content.ReadFromJsonAsync<SmokeResult>(Web, ct);
            return result is null ? (false, false, [], null) : (result.Ran, result.Ok, result.Terms ?? [], result.Error);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, false, [], null);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            logger.LogWarning(ex, "The UNITE tools service smoke check for {Skill} failed", skill);
            return (false, false, [], null);
        }
    }

    private sealed class SmokeResult
    {
        public bool Ran { get; set; }
        public bool Ok { get; set; }
        public List<string>? Terms { get; set; }
        public string? Error { get; set; }
    }

    private async Task<(ModelGeneratePreviewDto? Preview, string? Problem)> PreviewAsync(string path, object body, CancellationToken ct)
    {
        try
        {
            using var response = await Send(HttpMethod.Post, path, body, ct);
            if (!response.IsSuccessStatusCode)
                return (null, await ProblemAsync(response, ct));
            var dto = JsonSerializer.Deserialize<ModelGeneratePreviewDto>(await response.Content.ReadAsStringAsync(ct), SnakeCase);
            return dto is { Ok: true } ? (dto, null) : (null, dto?.Error ?? "MuJoCo preview check failed.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, "The MuJoCo preview took too long (the tools service may still be starting). Try again.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            logger.LogWarning(ex, "UNITE tools preview {Path} failed", path);
            return (null, "The UNITE tools service could not be reached. Try again in a minute.");
        }
    }

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        if (!IsConfigured)
            throw new HttpRequestException("UniteTools:BaseUrl or UniteTools:ApiKey is not set.");
        using var request = new HttpRequestMessage(method, BaseUrl + path);
        request.Headers.Add(KeyHeader, ApiKey);
        // A sized body: the service reads Content-Length (JsonContent would stream it chunked).
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body, Web), System.Text.Encoding.UTF8, "application/json");
        return await factory.CreateClient(HttpClientName).SendAsync(request, ct);
    }

    private static async Task<string> ProblemAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var error = (await response.Content.ReadFromJsonAsync<RemoteError>(Web, ct))?.Error;
            if (!string.IsNullOrWhiteSpace(error))
                return error;
        }
        catch (JsonException)
        {
            // fall through to the status
        }
        return $"The UNITE tools service answered {(int)response.StatusCode}.";
    }

    private sealed class RemoteError
    {
        public string? Error { get; set; }
    }

    /// <summary>A build job as the tools service reports it.</summary>
    public sealed class RemoteJob
    {
        public string Id { get; set; } = "";
        public string ModelId { get; set; } = "";
        public string State { get; set; } = "";
        public List<RemoteStep> Steps { get; set; } = [];
        public List<string> Log { get; set; } = [];

        /// <summary>The generator's summary (snake_case, as unite_primitive.py prints it).</summary>
        public JsonElement? Result { get; set; }
        public string? Error { get; set; }

        [JsonIgnore]
        public ModelImportResultDto? ParsedResult =>
            Result is { ValueKind: JsonValueKind.Object } r ? r.Deserialize<ModelImportResultDto>(SnakeCase) : null;
    }

    public sealed class RemoteStep
    {
        public string Name { get; set; } = "";
        public string State { get; set; } = "";
    }
}
