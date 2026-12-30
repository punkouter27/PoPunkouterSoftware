using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

public sealed partial class PortfolioApiClient
{
    // ─── GLOBAL snapshot (signed-in only) ────────────────────────────────────
    // Every one of these reads a committed crawl of the owner's workspace; the API answers
    // 401 to an anonymous caller, so the pages carry [Authorize] like /azure and /users.

    public Task<GlobalFleetDto?> GetGlobalFleetAsync(CancellationToken ct = default) =>
        Cached("/api/global/fleet", GlobalJsonContext.Default.GlobalFleetDto, ct);

    public Task<GlobalRlDto?> GetGlobalRlAsync(CancellationToken ct = default) =>
        Cached("/api/global/rl", GlobalJsonContext.Default.GlobalRlDto, ct);

    public Task<GlobalUniteDto?> GetGlobalUniteAsync(CancellationToken ct = default) =>
        Cached("/api/global/unite", GlobalJsonContext.Default.GlobalUniteDto, ct);

    public Task<UniteInventoryDto?> GetGlobalInventoryAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/global/inventory", GlobalJsonContext.Default.UniteInventoryDto, ct);

    public Task<GlobalSpeedDto?> GetGlobalSpeedAsync(CancellationToken ct = default) =>
        Cached("/api/global/speed", GlobalJsonContext.Default.GlobalSpeedDto, ct);

    public Task<GlobalUniteGalleryDto?> GetGlobalUniteGalleryAsync(CancellationToken ct = default) =>
        Cached("/api/global/unite/gallery", GlobalJsonContext.Default.GlobalUniteGalleryDto, ct);

    public Task<UniteHistoryDto?> GetUniteHistoryAsync(int days = 30, CancellationToken ct = default) =>
        _http.GetFromJsonAsync($"/api/global/history?days={days}", GlobalJsonContext.Default.UniteHistoryDto, ct);

    public Task<UniteRunReportListDto?> GetRunReportsAsync(CancellationToken ct = default) =>
        Cached("/api/global/reports/runs", GlobalJsonContext.Default.UniteRunReportListDto, ct);
}
