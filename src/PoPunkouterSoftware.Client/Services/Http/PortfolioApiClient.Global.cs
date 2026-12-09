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

    public Task<GlobalSummaryDto?> GetGlobalSummaryAsync(CancellationToken ct = default) =>
        Cached("/api/global/summary", GlobalJsonContext.Default.GlobalSummaryDto, ct);

    public Task<GlobalHomeDto?> GetGlobalHomeAsync(CancellationToken ct = default) =>
        Cached("/api/global/home", GlobalJsonContext.Default.GlobalHomeDto, ct);

    public Task<GlobalFleetDto?> GetGlobalFleetAsync(CancellationToken ct = default) =>
        Cached("/api/global/fleet", GlobalJsonContext.Default.GlobalFleetDto, ct);

    public Task<GlobalBrainsDto?> GetGlobalBrainsAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/global/brains", GlobalJsonContext.Default.GlobalBrainsDto, ct);

    public Task<GlobalReadinessDto?> GetGlobalReadinessAsync(CancellationToken ct = default) =>
        Cached("/api/global/readiness", GlobalJsonContext.Default.GlobalReadinessDto, ct);

    public Task<GlobalRlDto?> GetGlobalRlAsync(CancellationToken ct = default) =>
        Cached("/api/global/rl", GlobalJsonContext.Default.GlobalRlDto, ct);

    public Task<TrainingMonitorDto?> GetTrainingStatusAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/global/training/status", GlobalJsonContext.Default.TrainingMonitorDto, ct);

    public Task<GlobalUniteDto?> GetGlobalUniteAsync(CancellationToken ct = default) =>
        Cached("/api/global/unite", GlobalJsonContext.Default.GlobalUniteDto, ct);

    public Task<UniteInventoryDto?> GetGlobalInventoryAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/global/inventory", GlobalJsonContext.Default.UniteInventoryDto, ct);

    public Task<GlobalSpeedDto?> GetGlobalSpeedAsync(CancellationToken ct = default) =>
        Cached("/api/global/speed", GlobalJsonContext.Default.GlobalSpeedDto, ct);

    public Task<GlobalAdoptionDto?> GetGlobalUniteAdoptionAsync(CancellationToken ct = default) =>
        Cached("/api/global/unite-adoption", GlobalJsonContext.Default.GlobalAdoptionDto, ct);

    public Task<GlobalUniteGalleryDto?> GetGlobalUniteGalleryAsync(CancellationToken ct = default) =>
        Cached("/api/global/unite/gallery", GlobalJsonContext.Default.GlobalUniteGalleryDto, ct);
}
