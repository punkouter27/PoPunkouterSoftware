using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

public sealed partial class PortfolioApiClient
{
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

    /// <summary>Every behaviour run with where its log says it is, newest first (the training progress grid).</summary>
    public Task<BehaviourProgressDto?> GetTrainingProgressAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/global/training/progress", GlobalJsonContext.Default.BehaviourProgressDto, ct);

    /// <summary>Every finished brain across the behaviours, newest first (the Results page).</summary>
    public Task<BehaviourResultsDto?> GetResultsAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/global/results", GlobalJsonContext.Default.BehaviourResultsDto, ct);

    /// <summary>Export to repo: adopt creature (if missing) + <c>brains.py fetch</c> + UE5 presets + optional accept check.</summary>
    public async Task<TrainActionResponse> ExportBrainToRepoAsync(string brainName, string repo,
        bool adoptCreature = true, bool runAccept = true, bool includeUe5Presets = true, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new BrainExportRequest
        {
            Repo = repo,
            AdoptCreature = adoptCreature,
            RunAccept = runAccept,
            IncludeUe5Presets = includeUe5Presets,
        }, GlobalJsonContext.Default.BrainExportRequest);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"/api/global/brains/{Uri.EscapeDataString(brainName)}/export-to-repo", content, ct);
        return await ReadTrainingResponseAsync(resp, "Export to repo", ct);
    }

    /// <summary>The last acceptance check of <paramref name="brainName"/> for <paramref name="repo"/>, or null when none ran.</summary>
    public async Task<BrainAcceptanceDto?> GetBrainAcceptanceAsync(string brainName, string repo, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"/api/global/brains/{Uri.EscapeDataString(brainName)}/acceptance?repo={Uri.EscapeDataString(repo)}", ct);
        return resp.IsSuccessStatusCode && resp.StatusCode != System.Net.HttpStatusCode.NoContent
            ? await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.BrainAcceptanceDto, ct)
            : null; // 204: no acceptance check ran yet
    }

    /// <summary>The URL of the filmed acceptance rollout (an &lt;img&gt; source; <paramref name="stamp"/> busts the cache).</summary>
    public static string BrainAcceptanceClipUrl(string brainName, string repo, DateTimeOffset stamp) =>
        $"/api/global/brains/{Uri.EscapeDataString(brainName)}/acceptance/clip?repo={Uri.EscapeDataString(repo)}&v={stamp.ToUnixTimeSeconds()}";

    public Task<BrainRecheckDto?> GetBrainRecheckAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/global/recheck", GlobalJsonContext.Default.BrainRecheckDto, ct);

    public async Task<TrainActionResponse> StartBrainRecheckAsync(CancellationToken ct = default)
    {
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync("/api/global/recheck", content, ct);
        return await ReadTrainingResponseAsync(resp, "Re-check", ct);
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

    /// <summary>Removes a behaviour (deleted when never trained, else retired): null, or the server's reason it was refused.</summary>
    public async Task<string?> RemoveBehaviourAsync(string id, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"/api/global/behaviours/{Uri.EscapeDataString(id)}", ct);
        return resp.IsSuccessStatusCode
            ? null
            : await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"Removing failed ({(int)resp.StatusCode}).";
    }

    /// <summary>Generates (or tunes with <paramref name="feedback"/> and optional Step 5 rollout diagnostics) an AI reward plug-in.</summary>
    public async Task<GenerateSkillResponse> GenerateBehaviourSkillAsync(
        string id, string? feedback = null, string? telemetrySummary = null, string? keyframeDataUrl = null,
        CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new GenerateSkillRequest
        {
            Feedback = feedback,
            TelemetrySummary = telemetrySummary,
            KeyframeDataUrl = keyframeDataUrl,
        }, GlobalJsonContext.Default.GenerateSkillRequest);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"/api/global/behaviours/{Uri.EscapeDataString(id)}/generate-skill", content, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var detail = await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"Skill generation failed ({(int)resp.StatusCode}).";
            return new GenerateSkillResponse { Ok = false, Message = detail };
        }
        return await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.GenerateSkillResponse, ct)
            ?? new GenerateSkillResponse { Ok = false, Message = "Empty response from skill generator." };
    }
}
