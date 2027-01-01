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

    /// <summary>Makes a non-skinned creature or object from a built-in preset (no file, no rig, no skin).</summary>
    public async Task<(ModelImportJobDto? Job, string? Problem)> StartModelPrimitiveAsync(ModelPrimitiveRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync("/api/global/models/primitive", request, GlobalJsonContext.Default.ModelPrimitiveRequest, ct);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.ModelImportJobDto, ct), null);
        return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"The model could not be made ({(int)resp.StatusCode}).");
    }

    /// <summary>Generates (or refines) a programmatic non-skinned creature or object from plain English and returns its MuJoCo 3D preview.</summary>
    public async Task<(ModelGeneratePreviewDto? Preview, string? Problem)> GenerateModelPrimitiveAsync(ModelGenerateRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync("/api/global/models/generate", request, GlobalJsonContext.Default.ModelGenerateRequest, ct);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.ModelGeneratePreviewDto, ct), null);
        return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"Could not generate the model ({(int)resp.StatusCode}).");
    }

    /// <summary>Compiles edited/custom MJCF XML directly in MuJoCo and returns its 3D preview payload.</summary>
    public async Task<(ModelGeneratePreviewDto? Preview, string? Problem)> PreviewModelMjcfAsync(ModelPreviewMjcfRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync("/api/global/models/preview-mjcf", request, GlobalJsonContext.Default.ModelPreviewMjcfRequest, ct);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.ModelGeneratePreviewDto, ct), null);
        return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"Could not preview the MJCF ({(int)resp.StatusCode}).");
    }

    /// <summary>Compiles a built-in preset (worm, spider, chair, cabinet) for live 3D preview before saving.</summary>
    public async Task<(ModelGeneratePreviewDto? Preview, string? Problem)> PreviewModelPresetAsync(ModelPreviewPresetRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync("/api/global/models/preview-preset", request, GlobalJsonContext.Default.ModelPreviewPresetRequest, ct);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.ModelGeneratePreviewDto, ct), null);
        return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"Could not preview the preset ({(int)resp.StatusCode}).");
    }

    /// <summary>Saves a previewed custom/AI programmatic MJCF model into UNITE and starts the check/catalogue job.</summary>
    public async Task<(ModelImportJobDto? Job, string? Problem)> StartCustomModelPrimitiveAsync(ModelCustomCreateRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync("/api/global/models/custom", request, GlobalJsonContext.Default.ModelCustomCreateRequest, ct);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.ModelImportJobDto, ct), null);
        return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"The model could not be saved ({(int)resp.StatusCode}).");
    }

    /// <summary>Progressively generates or adds headless-Blender mesh detail to an existing UNITE model's <c>skin.glb</c>.</summary>
    public async Task<(ModelImportJobDto? Job, string? Problem)> RefineModelMeshAsync(string modelId, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync($"/api/global/models/{Uri.EscapeDataString(modelId)}/refine-mesh", content: null, ct);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.ModelImportJobDto, ct), null);
        return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"Could not add mesh detail ({(int)resp.StatusCode}).");
    }

    /// <summary>Pulls a cloud-refined visual mesh overlay from Azure Blob Storage into local <c>unite/creatures/&lt;id&gt;/</c>.</summary>
    public async Task<(MeshSyncResultDto? Result, string? Problem)> SyncModelMeshFromCloudAsync(string modelId, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync($"/api/global/models/{Uri.EscapeDataString(modelId)}/sync-mesh", content: null, ct);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.MeshSyncResultDto, ct), null);
        return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"Could not sync cloud mesh ({(int)resp.StatusCode}).");
    }

    /// <summary>Deletes all models and behaviors staged in The Playground.</summary>
    public async Task<(PlaygroundSyncResponseDto? Result, string? Problem)> ClearPlaygroundAsync(CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync("/api/global/playground", ct);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.PlaygroundSyncResponseDto, ct), null);
        return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"Could not clear The Playground ({(int)resp.StatusCode}).");
    }

    /// <summary>Fetches a deterministic PCG arena heightfield &amp; UE5 descriptor from <c>/api/global/playground/pcg</c>.</summary>
    public async Task<System.Text.Json.JsonElement?> GetPlaygroundPcgAsync(string preset, int seed, CancellationToken ct = default)
    {
        var json = await _http.GetStringAsync($"/api/global/playground/pcg?preset={Uri.EscapeDataString(preset)}&seed={seed}&n=65&halfSize=5.5", ct);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}
