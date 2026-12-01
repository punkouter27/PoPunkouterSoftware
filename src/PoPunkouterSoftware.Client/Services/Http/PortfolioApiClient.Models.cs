using System.Globalization;
using System.Net.Http.Json;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

public sealed partial class PortfolioApiClient
{
    /// <summary>Step 1 · Add a model: whether this host can import, and the recent imports.</summary>
    public Task<ModelImportStatusDto?> GetModelImportsAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/global/models/import", GlobalJsonContext.Default.ModelImportStatusDto, ct);

    public Task<ModelImportJobDto?> GetModelImportAsync(string id, CancellationToken ct = default) =>
        _http.GetFromJsonAsync($"/api/global/models/import/{Uri.EscapeDataString(id)}", GlobalJsonContext.Default.ModelImportJobDto, ct);

    /// <summary>Uploads a rigged mesh and starts the UNITE import; a refusal comes back as (null, reason).</summary>
    public async Task<(ModelImportJobDto? Job, string? Problem)> StartModelImportAsync(Stream file, string fileName, string id,
        double? heightM, double? massKg, string convention, CancellationToken ct = default)
    {
        using var form = new MultipartFormDataContent();
        using var stream = new StreamContent(file);
        form.Add(stream, ModelImportFields.File, fileName);
        form.Add(new StringContent(id), ModelImportFields.Id);
        form.Add(new StringContent(convention), ModelImportFields.Convention);
        if (heightM is { } h)
            form.Add(new StringContent(h.ToString(CultureInfo.InvariantCulture)), ModelImportFields.HeightM);
        if (massKg is { } m)
            form.Add(new StringContent(m.ToString(CultureInfo.InvariantCulture)), ModelImportFields.MassKg);
        using var resp = await _http.PostAsync("/api/global/models/import", form, ct);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.ModelImportJobDto, ct), null);
        return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"The upload failed ({(int)resp.StatusCode}).");
    }
}
