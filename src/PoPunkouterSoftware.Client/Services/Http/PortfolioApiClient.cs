using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>
/// Typed API client for all <c>/api/*</c> endpoints consumed by the Blazor WASM UI.
/// Uses <see cref="AppJsonContext"/> and <see cref="GlobalJsonContext"/> for trim-safe JSON
/// serialization and <see cref="ProblemDetailsParser"/> for structured error messages.
/// Split by concern: <c>.Global.cs</c> (fleet/RL/UNITE snapshot reads and training dispatch)
/// and <c>.Behaviours.cs</c> (R1 behaviour workshop mutations and reads).
/// </summary>
public sealed partial class PortfolioApiClient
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
}
