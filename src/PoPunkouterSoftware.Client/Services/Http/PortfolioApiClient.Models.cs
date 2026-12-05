using System.Globalization;
using System.Net.Http.Json;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

public sealed partial class PortfolioApiClient
{
    /// <summary>Host environment capabilities (Local PC vs Azure): cached per session so every UNITE step shares one read.</summary>
    public Task<GlobalHostCapabilitiesDto?> GetGlobalHostAsync(CancellationToken ct = default) =>
        Cached("/api/global/host", GlobalJsonContext.Default.GlobalHostCapabilitiesDto, ct);

    /// <summary>Step 1 · Add a model: whether this host can import, and the recent imports.</summary>
    public Task<ModelImportStatusDto?> GetModelImportsAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/global/models/import", GlobalJsonContext.Default.ModelImportStatusDto, ct);

    public Task<ModelImportJobDto?> GetModelImportAsync(string id, CancellationToken ct = default) =>
        _http.GetFromJsonAsync($"/api/global/models/import/{Uri.EscapeDataString(id)}", GlobalJsonContext.Default.ModelImportJobDto, ct);

    /// <summary>Uploads a rigged mesh and starts the UNITE import; a refusal comes back as (null, reason).</summary>
    public async Task<(ModelImportJobDto? Job, string? Problem)> StartModelImportAsync(Stream file, string fileName, string id,
        double? heightM, double? massKg, string convention,
        string forward = "auto", bool force = false, bool neutralPose = false, CancellationToken ct = default)
    {
        using var form = new MultipartFormDataContent();
        using var stream = new StreamContent(file);
        form.Add(stream, ModelImportFields.File, fileName);
        form.Add(new StringContent(id), ModelImportFields.Id);
        form.Add(new StringContent(convention), ModelImportFields.Convention);
        form.Add(new StringContent(forward), ModelImportFields.Forward);
        if (force)
            form.Add(new StringContent("true"), ModelImportFields.Force);
        if (neutralPose)
            form.Add(new StringContent("true"), ModelImportFields.NeutralPose);
        if (heightM is { } h)
            form.Add(new StringContent(h.ToString(CultureInfo.InvariantCulture)), ModelImportFields.HeightM);
        if (massKg is { } m)
            form.Add(new StringContent(m.ToString(CultureInfo.InvariantCulture)), ModelImportFields.MassKg);
        using var resp = await _http.PostAsync("/api/global/models/import", form, ct);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.ModelImportJobDto, ct), null);
        return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"The upload failed ({(int)resp.StatusCode}).");
    }

    /// <summary>Makes a simple creature from code (no file, no rig, no skin); a refusal comes back as (null, reason).</summary>
    public async Task<(ModelImportJobDto? Job, string? Problem)> StartModelPrimitiveAsync(ModelPrimitiveRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync("/api/global/models/primitive", request, GlobalJsonContext.Default.ModelPrimitiveRequest, ct);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.ModelImportJobDto, ct), null);
        return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"The model could not be made ({(int)resp.StatusCode}).");
    }
}
