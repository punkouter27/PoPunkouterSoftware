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

    public Task<GlobalVaultDto?> GetGlobalVaultAsync(CancellationToken ct = default) =>
        Cached("/api/global/vault", GlobalJsonContext.Default.GlobalVaultDto, ct);

    public Task<GlobalBrainsDto?> GetGlobalBrainsAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/global/brains", GlobalJsonContext.Default.GlobalBrainsDto, ct);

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

    public Task<GlobalStandardsDto?> GetGlobalStandardsAsync(CancellationToken ct = default) =>
        Cached("/api/global/standards", GlobalJsonContext.Default.GlobalStandardsDto, ct);

    public Task<GlobalUniteDto?> GetGlobalUniteAsync(CancellationToken ct = default) =>
        Cached("/api/global/unite", GlobalJsonContext.Default.GlobalUniteDto, ct);

    public Task<GlobalSpeedDto?> GetGlobalSpeedAsync(CancellationToken ct = default) =>
        Cached("/api/global/speed", GlobalJsonContext.Default.GlobalSpeedDto, ct);

    public Task<GlobalAdoptionDto?> GetGlobalUniteAdoptionAsync(CancellationToken ct = default) =>
        Cached("/api/global/unite-adoption", GlobalJsonContext.Default.GlobalAdoptionDto, ct);

    public Task<GlobalUniteGalleryDto?> GetGlobalUniteGalleryAsync(CancellationToken ct = default) =>
        Cached("/api/global/unite/gallery", GlobalJsonContext.Default.GlobalUniteGalleryDto, ct);

    public Task<GlobalRunReportsDto?> GetGlobalRunReportsAsync(CancellationToken ct = default) =>
        Cached("/api/global/run-reports", GlobalJsonContext.Default.GlobalRunReportsDto, ct);
}
