using System.Net.Http.Json;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>The app scan on Training · Now (owner 2026-12-15): what each Unreal app is about and needs.</summary>
public sealed partial class PortfolioApiClient
{
    /// <summary>The last saved scan (never null on success).</summary>
    public Task<AppScanDto?> GetAppScanAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/global/factory/app-scan", GlobalJsonContext.Default.AppScanDto, ct);

    /// <summary>Scans the charter's apps again; <paramref name="force"/> also re-asks about unchanged repos. Returns the scan or the problem text.</summary>
    public async Task<(AppScanDto? Scan, string? Problem)> ScanAppsAsync(bool force, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync($"/api/global/factory/app-scan?force={(force ? "true" : "false")}", null, ct);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.AppScanDto, ct), null);
        return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"The scan did not work ({(int)resp.StatusCode}).");
    }
}
