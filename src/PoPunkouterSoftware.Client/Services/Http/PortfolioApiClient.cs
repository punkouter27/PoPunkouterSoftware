using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>
/// Typed API client for all <c>/api/*</c> endpoints consumed by the Blazor WASM UI.
/// Uses <see cref="AppJsonContext"/> for trim-safe JSON serialization and
/// <see cref="ProblemDetailsParser"/> for structured error messages.
/// </summary>
public sealed class PortfolioApiClient
{
    private readonly HttpClient _http;

    // Session cache for the /api/global snapshot. The snapshot only changes when the crawler commits a new
    // one, yet six pages fetched the 640 KB fleet file and four the home file on every visit. One fetch per
    // path is shared by every page (and by concurrent callers) for CacheTtl; a failed fetch is dropped so
    // Retry really retries. Call InvalidateGlobal() after anything that changes the snapshot.
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, (DateTimeOffset At, Task<object?> Value)> _cache = new(StringComparer.Ordinal);

    public PortfolioApiClient(HttpClient http) => _http = http;

    /// <summary>Forget every cached <c>/api/global/*</c> payload, so the next read fetches fresh data.</summary>
    public void InvalidateGlobal() => _cache.Clear();

    private async Task<T?> Cached<T>(string path, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, CancellationToken ct)
        where T : class
    {
        if (!_cache.TryGetValue(path, out var hit) || DateTimeOffset.UtcNow - hit.At > CacheTtl || hit.Value.IsFaulted || hit.Value.IsCanceled)
        {
            // The shared fetch is not tied to one caller's token: a page that navigates away must not
            // cancel the download another page is waiting on.
            hit = (DateTimeOffset.UtcNow, FetchAsync(path, type));
            _cache[path] = hit;
        }

        try
        {
            return (T?)await hit.Value.WaitAsync(ct);
        }
        catch when (hit.Value.IsFaulted || hit.Value.IsCanceled)
        {
            _cache.Remove(path);
            throw;
        }
    }

    private async Task<object?> FetchAsync<T>(string path, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) =>
        await _http.GetFromJsonAsync(path, type);

    public Task<ConfigResponse?> GetConfigAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/config", AppJsonContext.Default.ConfigResponse, ct);

    public Task<PortfolioResponse?> GetPortfolioAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/portfolio", AppJsonContext.Default.PortfolioResponse, ct);

    public Task<OpsSummary?> GetOpsSummaryAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/diag/summary", AppJsonContext.Default.OpsSummary, ct);

    public Task<DiagReportDto?> GetDiagAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/diag", AppJsonContext.Default.DiagReportDto, ct);

    public Task<AzureReport?> GetAzureReportAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/diag/report", AppJsonContext.Default.AzureReport, ct);

    public Task<SignInReport?> GetSignInsAsync(int days, CancellationToken ct = default) =>
        _http.GetFromJsonAsync($"/api/signins?days={days}", AppJsonContext.Default.SignInReport, ct);

    // ─── GLOBAL snapshot (signed-in only) ────────────────────────────────────
    // Every one of these reads a committed crawl of the owner's workspace; the API answers
    // 401 to an anonymous caller, so the pages carry [Authorize] like /azure and /users.

    public Task<GlobalSummaryDto?> GetGlobalSummaryAsync(CancellationToken ct = default) =>
        Cached("/api/global/summary", GlobalJsonContext.Default.GlobalSummaryDto, ct);

    public Task<GlobalHomeDto?> GetGlobalHomeAsync(CancellationToken ct = default) =>
        Cached("/api/global/home", GlobalJsonContext.Default.GlobalHomeDto, ct);

    public Task<GlobalFleetDto?> GetGlobalFleetAsync(CancellationToken ct = default) =>
        Cached("/api/global/fleet", GlobalJsonContext.Default.GlobalFleetDto, ct);

    public Task<GlobalVaultDto?> GetGlobalVaultAsync(CancellationToken ct = default) =>
        Cached("/api/global/vault", GlobalJsonContext.Default.GlobalVaultDto, ct);

    public Task<GlobalBrainsDto?> GetGlobalBrainsAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/global/brains", GlobalJsonContext.Default.GlobalBrainsDto, ct);

    public Task<UniteBehaviourListDto?> GetGlobalBehavioursAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/global/behaviours", GlobalJsonContext.Default.UniteBehaviourListDto, ct);

    public Task<UniteBehaviourDetailDto?> GetBehaviourAsync(string id, CancellationToken ct = default) =>
        _http.GetFromJsonAsync($"/api/global/behaviours/{Uri.EscapeDataString(id)}", GlobalJsonContext.Default.UniteBehaviourDetailDto, ct);

    /// <summary>Starts, continues or previews (dry) a behaviour's training; refusals come back as Ok = false with the reason.</summary>
    public async Task<TrainActionResponse> TrainBehaviourAsync(string id, BehaviourTrainRequest request, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(request, GlobalJsonContext.Default.BehaviourTrainRequest);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"/api/global/behaviours/{Uri.EscapeDataString(id)}/train", content, ct);
        return await ReadTrainingResponseAsync(resp, "Behaviour", ct);
    }

    /// <summary>Mark Complete: publish the result as the next version (refusals come back as Ok = false with the reason).</summary>
    public async Task<TrainActionResponse> CompleteBehaviourAsync(string id, string policySha256, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new BehaviourCompleteRequest { PolicySha256 = policySha256 }, GlobalJsonContext.Default.BehaviourCompleteRequest);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"/api/global/behaviours/{Uri.EscapeDataString(id)}/complete", content, ct);
        return await ReadTrainingResponseAsync(resp, "Complete", ct);
    }

    public async Task<TrainActionResponse> ImproveBehaviourAsync(string id, string requirements, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new BehaviourImproveRequest { Requirements = requirements }, GlobalJsonContext.Default.BehaviourImproveRequest);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"/api/global/behaviours/{Uri.EscapeDataString(id)}/improve", content, ct);
        return await ReadTrainingResponseAsync(resp, "Improve", ct);
    }

    /// <summary>Export now: the stopped laptop run's checkpoint becomes a brain; refusals come back as Ok = false.</summary>
    public async Task<TrainActionResponse> ExportBehaviourAsync(string id, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new BehaviourExportRequest(), GlobalJsonContext.Default.BehaviourExportRequest);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"/api/global/behaviours/{Uri.EscapeDataString(id)}/export", content, ct);
        return await ReadTrainingResponseAsync(resp, "Export", ct);
    }

    public async Task<TrainActionResponse> StopBehaviourAsync(string id, CancellationToken ct = default)
    {
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"/api/global/behaviours/{Uri.EscapeDataString(id)}/stop", content, ct);
        return await ReadTrainingResponseAsync(resp, "Stop", ct);
    }

    /// <summary>Adds (<paramref name="isNew"/>) or edits a behaviour: the saved behaviour, or the server's reason it was refused.</summary>
    public async Task<(UniteBehaviourDto? Saved, string? Problem)> SaveBehaviourAsync(
        UniteBehaviourEditRequest request, bool isNew, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(request, GlobalJsonContext.Default.UniteBehaviourEditRequest);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = isNew
            ? await _http.PostAsync("/api/global/behaviours", content, ct)
            : await _http.PutAsync($"/api/global/behaviours/{Uri.EscapeDataString(request.Id)}", content, ct);
        if (!resp.IsSuccessStatusCode)
            return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"Saving failed ({(int)resp.StatusCode}).");
        return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.UniteBehaviourDto, ct), null);
    }

    public Task<GlobalLessonsFileDto?> GetGlobalLessonsAsync(CancellationToken ct = default) =>
        Cached("/api/global/lessons", GlobalJsonContext.Default.GlobalLessonsFileDto, ct);

    public Task<GlobalReadinessDto?> GetGlobalReadinessAsync(CancellationToken ct = default) =>
        Cached("/api/global/readiness", GlobalJsonContext.Default.GlobalReadinessDto, ct);

    public Task<GlobalBriefingDto?> GetGlobalBriefingAsync(CancellationToken ct = default) =>
        Cached("/api/global/briefing", GlobalJsonContext.Default.GlobalBriefingDto, ct);

    public Task<GlobalRlDto?> GetGlobalRlAsync(CancellationToken ct = default) =>
        Cached("/api/global/rl", GlobalJsonContext.Default.GlobalRlDto, ct);

    public Task<GlobalQueueDto?> GetGlobalQueueAsync(CancellationToken ct = default) =>
        Cached("/api/global/queue", GlobalJsonContext.Default.GlobalQueueDto, ct);

    public Task<TrainingMonitorDto?> GetTrainingStatusAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/global/training/status", GlobalJsonContext.Default.TrainingMonitorDto, ct);

    public async Task<TrainActionResponse> TrainLocalAsync(LocalTrainRequest request, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(request, GlobalJsonContext.Default.LocalTrainRequest);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync("/api/global/train/local", content, ct);
        return await ReadTrainingResponseAsync(resp, "Local", ct);
    }

    public async Task<TrainActionResponse> TrainCloudAsync(CloudTrainRequest request, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(request, GlobalJsonContext.Default.CloudTrainRequest);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync("/api/global/train/cloud", content, ct);
        return await ReadTrainingResponseAsync(resp, "Cloud", ct);
    }

    private static async Task<TrainActionResponse> ReadTrainingResponseAsync(
        HttpResponseMessage resp, string kind, CancellationToken ct)
    {
        if (!resp.IsSuccessStatusCode)
        {
            var detail = await ProblemDetailsParser.TryReadDetailAsync(resp, ct);
            if (!string.IsNullOrWhiteSpace(detail))
                return new TrainActionResponse { Ok = false, Output = detail };
            if (resp.Content.Headers.ContentType?.MediaType != "application/json")
                return new TrainActionResponse { Ok = false, Output = $"{kind} training request failed ({(int)resp.StatusCode})." };
        }
        var body = await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.TrainActionResponse, ct);
        if (body is not null && !string.IsNullOrWhiteSpace(body.Output))
            return body;
        return new TrainActionResponse { Ok = false, Output = $"{kind} training request failed ({(int)resp.StatusCode}): empty response." };
    }

    public Task<GlobalStandardsDto?> GetGlobalStandardsAsync(CancellationToken ct = default) =>
        Cached("/api/global/standards", GlobalJsonContext.Default.GlobalStandardsDto, ct);

    public Task<GlobalUniteDto?> GetGlobalUniteAsync(CancellationToken ct = default) =>
        Cached("/api/global/unite", GlobalJsonContext.Default.GlobalUniteDto, ct);

    public Task<GlobalAdoptionDto?> GetGlobalUniteAdoptionAsync(CancellationToken ct = default) =>
        Cached("/api/global/unite-adoption", GlobalJsonContext.Default.GlobalAdoptionDto, ct);

    public Task<GlobalUniteGalleryDto?> GetGlobalUniteGalleryAsync(CancellationToken ct = default) =>
        Cached("/api/global/unite/gallery", GlobalJsonContext.Default.GlobalUniteGalleryDto, ct);

    public Task<GlobalRunReportsDto?> GetGlobalRunReportsAsync(CancellationToken ct = default) =>
        Cached("/api/global/run-reports", GlobalJsonContext.Default.GlobalRunReportsDto, ct);

    public Task<HttpResponseMessage> StartRefreshAsync(CancellationToken ct = default) =>
        _http.PostAsync("/api/diag/refresh", content: null, ct);

    public Task<HttpResponseMessage> CancelRefreshAsync(CancellationToken ct = default) =>
        _http.PostAsync("/api/diag/cancel-refresh", content: null, ct);

    public Task<HttpResponseMessage> RestartSiteAsync(string name, CancellationToken ct = default) =>
        _http.PostAsync($"/api/diag/restart/{Uri.EscapeDataString(name)}", content: null, ct);

    public async Task<AiTriageAdHocResponse> RewriteAiSummaryAsync(IReadOnlyList<string> attentionItems, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(
            new AiTriageAdHocRequest(attentionItems),
            AppJsonContext.Default.AiTriageAdHocRequest);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync("/api/diag/ai", content, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var detail = await ProblemDetailsParser.TryReadDetailAsync(resp, ct);
            throw new HttpRequestException(detail ?? $"Rewrite failed ({(int)resp.StatusCode}).");
        }

        return await resp.Content.ReadFromJsonAsync(AppJsonContext.Default.AiTriageAdHocResponse, ct)
            ?? new AiTriageAdHocResponse(false, null);
    }
}
