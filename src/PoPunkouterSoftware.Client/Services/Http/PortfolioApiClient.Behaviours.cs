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
    public async Task<TrainActionResponse> CompleteBehaviourAsync(string id, string policySha256,
        bool allowDraft = false, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(
            new BehaviourCompleteRequest { PolicySha256 = policySha256, AllowDraft = allowDraft },
            GlobalJsonContext.Default.BehaviourCompleteRequest);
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

    /// <summary>What the training factory is doing now and did recently (Factory page).</summary>
    public Task<FactoryStatusDto?> GetFactoryAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/global/factory", GlobalJsonContext.Default.FactoryStatusDto, ct);

    /// <summary>Saves the owner's order for the factory's work list; an empty list resets it. Returns null on success, else the problem text.</summary>
    public async Task<string?> SaveFactoryPrioritiesAsync(IReadOnlyList<string> order, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync("/api/global/factory/priorities", new FactoryPrioritiesRequest { Order = [.. order] },
            GlobalJsonContext.Default.FactoryPrioritiesRequest, ct);
        return resp.IsSuccessStatusCode ? null : await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"Saving failed ({(int)resp.StatusCode}).";
    }

    /// <summary>Pauses or resumes queue processing (Process queue switch). Returns the fresh status, or the problem text.</summary>
    public Task<(FactoryStatusDto? Status, string? Problem)> SetFactoryPausedAsync(bool paused, CancellationToken ct = default) =>
        PostFactoryAsync("/api/global/factory/pause", JsonContent.Create(new FactoryPauseRequest { Paused = paused }, GlobalJsonContext.Default.FactoryPauseRequest), ct);

    /// <summary>Toggles automatic creation of new models and trainings (Auto create switch). Returns the fresh status, or the problem text.</summary>
    public Task<(FactoryStatusDto? Status, string? Problem)> SetFactoryAutoCreateAsync(bool autoCreate, CancellationToken ct = default) =>
        PostFactoryAsync("/api/global/factory/pause", JsonContent.Create(new FactoryPauseRequest { AutoCreate = autoCreate }, GlobalJsonContext.Default.FactoryPauseRequest), ct);

    /// <summary>Saves the enabled compute backends for the Dark Software Factory (fastest available is chosen automatically).</summary>
    public Task<(FactoryStatusDto? Status, string? Problem)> SetFactoryDevicesAsync(IReadOnlyList<string> devices, CancellationToken ct = default) =>
        PostFactoryAsync("/api/global/factory/devices", JsonContent.Create(new FactoryDevicesRequest { Devices = [.. devices] }, GlobalJsonContext.Default.FactoryDevicesRequest), ct);

    /// <summary>Resets retries, places a stopped/failed behavior at #1 in the Software Factory queue, and triggers a check.</summary>
    public Task<(FactoryStatusDto? Status, string? Problem)> RestartFactoryBehaviourAsync(string behaviourId, CancellationToken ct = default) =>
        PostFactoryAsync("/api/global/factory/restart", JsonContent.Create(new FactoryRestartRequest { BehaviourId = behaviourId }, GlobalJsonContext.Default.FactoryRestartRequest), ct);

    /// <summary>Loads compute backend availability and persisted throughput benchmark history.</summary>
    public Task<BenchmarkSuiteDto?> GetBenchmarksAsync(bool refresh = false, CancellationToken ct = default) =>
        _http.GetFromJsonAsync(refresh ? "/api/global/benchmarks?refresh=true" : "/api/global/benchmarks", GlobalJsonContext.Default.BenchmarkSuiteDto, ct);

    /// <summary>Starts a throughput benchmark probe across selected compute methods for one model + behavior.</summary>
    public async Task<(BenchmarkSuiteDto? Suite, string? Problem)> RunBenchmarksAsync(BenchmarkRunRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync("/api/global/benchmarks/run", request, GlobalJsonContext.Default.BenchmarkRunRequest, ct);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.BenchmarkSuiteDto, ct), null);
        return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"Could not start benchmark ({(int)resp.StatusCode}).");
    }

    /// <summary>Deletes one saved benchmark history entry.</summary>
    public async Task<(BenchmarkSuiteDto? Suite, string? Problem)> DeleteBenchmarkAsync(string id, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"/api/global/benchmarks/{Uri.EscapeDataString(id)}", ct);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.BenchmarkSuiteDto, ct), null);
        return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"Delete failed ({(int)resp.StatusCode}).");
    }

    /// <summary>Clears all saved benchmark history.</summary>
    public async Task<(BenchmarkSuiteDto? Suite, string? Problem)> ClearBenchmarksAsync(CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync("/api/global/benchmarks", ct);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.BenchmarkSuiteDto, ct), null);
        return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"Clear failed ({(int)resp.StatusCode}).");
    }

    /// <summary>Answers one of the factory's questions (Factory page).</summary>
    public Task<(FactoryStatusDto? Status, string? Problem)> AnswerFactoryRequestAsync(string requestId, string answer, CancellationToken ct = default) =>
        PostFactoryAsync($"/api/global/factory/requests/{Uri.EscapeDataString(requestId)}/answer",
            JsonContent.Create(new FactoryAnswerRequest { Answer = answer }, GlobalJsonContext.Default.FactoryAnswerRequest), ct);

    /// <summary>Runs one factory check now instead of waiting for the schedule (Factory page).</summary>
    public Task<(FactoryStatusDto? Status, string? Problem)> CheckFactoryNowAsync(CancellationToken ct = default) =>
        PostFactoryAsync("/api/global/factory/check", null, ct);

    /// <summary>Adds a centralized request (a mesh or a decision) to unite_factory.json (Factory page).</summary>
    public Task<(FactoryStatusDto? Status, string? Problem)> AddFactoryRequestAsync(FactoryAddRequestDto request, CancellationToken ct = default) =>
        PostFactoryAsync("/api/global/factory/requests", JsonContent.Create(request, GlobalJsonContext.Default.FactoryAddRequestDto), ct);

    private async Task<(FactoryStatusDto? Status, string? Problem)> PostFactoryAsync(string path, HttpContent? body, CancellationToken ct)
    {
        using var resp = await _http.PostAsync(path, body, ct);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.FactoryStatusDto, ct), null);
        return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"That did not work ({(int)resp.StatusCode}).");
    }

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
        return await ReadTrainingResponseAsync(resp, "Copy to apps", ct);
    }

    /// <summary>Copies a model and its brains into a registered Unreal app's GitHub repo (clone, deploy, commit and push).</summary>
    public async Task<TrainActionResponse> CopyModelPackToGitHubAsync(string modelId, IReadOnlyList<string> brains, string repo,
        bool runAccept = false, bool includeUe5Presets = true, bool dryRun = false, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new ModelPackExportRequest
        {
            Repo = repo,
            Brains = [.. brains],
            RunAccept = runAccept,
            IncludeUe5Presets = includeUe5Presets,
            DryRun = dryRun,
        }, GlobalJsonContext.Default.ModelPackExportRequest);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"/api/global/models/{Uri.EscapeDataString(modelId)}/copy-pack", content, ct);
        return await ReadTrainingResponseAsync(resp, "Copy pack to GitHub", ct);
    }

    /// <summary>The last acceptance check of <paramref name="brainName"/> for <paramref name="repo"/>, or null when none ran.</summary>
    public async Task<BrainAcceptanceDto?> GetBrainAcceptanceAsync(string brainName, string repo, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"/api/global/brains/{Uri.EscapeDataString(brainName)}/acceptance?repo={Uri.EscapeDataString(repo)}", ct);
        return resp.IsSuccessStatusCode && resp.StatusCode != System.Net.HttpStatusCode.NoContent
            ? await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.BrainAcceptanceDto, ct)
            : null; // 204: no acceptance check ran yet
    }

    /// <summary>THE PLAYGROUND's standalone manifest of finished models and brains.</summary>
    public async Task<PlaygroundManifestDto?> GetPlaygroundAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync("/api/global/playground", ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.PlaygroundManifestDto, ct);
    }

    /// <summary>Syncs all finished published models and brains into THE PLAYGROUND's standalone copy.</summary>
    public async Task<PlaygroundSyncResponseDto> SyncPlaygroundAsync(CancellationToken ct = default)
    {
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync("/api/global/playground/sync", content, ct);
        if (!resp.IsSuccessStatusCode)
        {
            return new PlaygroundSyncResponseDto
            {
                Ok = false,
                Message = await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"Sync failed ({(int)resp.StatusCode}).",
            };
        }
        return await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.PlaygroundSyncResponseDto, ct)
            ?? new PlaygroundSyncResponseDto { Ok = false, Message = "Empty sync response." };
    }

    /// <summary>Export to Playground: copies one published brain and its model into THE PLAYGROUND's own store.</summary>
    public async Task<PlaygroundSyncResponseDto> ExportToPlaygroundAsync(string brainName, CancellationToken ct = default)
    {
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"/api/global/playground/export/{Uri.EscapeDataString(brainName)}", content, ct);
        if (!resp.IsSuccessStatusCode)
        {
            return new PlaygroundSyncResponseDto
            {
                Ok = false,
                Message = await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"Export failed ({(int)resp.StatusCode}).",
            };
        }
        return await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.PlaygroundSyncResponseDto, ct)
            ?? new PlaygroundSyncResponseDto { Ok = false, Message = "Empty export response." };
    }

    /// <summary>Remove from THE PLAYGROUND: drops one brain's copy (and its model's, when no other copied brain uses it).</summary>
    public async Task<PlaygroundSyncResponseDto> RemoveFromPlaygroundAsync(string brainName, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"/api/global/playground/brains/{Uri.EscapeDataString(brainName)}", ct);
        if (!resp.IsSuccessStatusCode)
        {
            return new PlaygroundSyncResponseDto
            {
                Ok = false,
                Message = await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"Remove failed ({(int)resp.StatusCode}).",
            };
        }
        return await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.PlaygroundSyncResponseDto, ct)
            ?? new PlaygroundSyncResponseDto { Ok = false, Message = "Empty remove response." };
    }

    /// <summary>The URL of the filmed acceptance rollout (an &lt;img&gt; source; <paramref name="stamp"/> busts the cache).</summary>
    public static string BrainAcceptanceClipUrl(string brainName, string repo, DateTimeOffset stamp) =>
        $"/api/global/brains/{Uri.EscapeDataString(brainName)}/acceptance/clip?repo={Uri.EscapeDataString(repo)}&v={stamp.ToUnixTimeSeconds()}";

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

    /// <summary>
    /// Deletes a behaviour with its runs, results and versions (published brains stay): what went, or the server's reason
    /// it was refused (training now, table unreachable).
    /// </summary>
    public Task<(TrainingDeleteResultDto? Result, string? Problem)> RemoveBehaviourAsync(string id, CancellationToken ct = default) =>
        SendDeleteAsync(HttpMethod.Delete, $"/api/global/behaviours/{Uri.EscapeDataString(id)}", body: null, "Deleting the behaviour", ct);

    /// <summary>Deletes a model and its behaviours (on the PC; never the Unitree R1).</summary>
    public Task<(TrainingDeleteResultDto? Result, string? Problem)> DeleteModelAsync(string id, bool force = false, CancellationToken ct = default) =>
        SendDeleteAsync(HttpMethod.Delete,
            $"/api/global/models/{Uri.EscapeDataString(id)}{(force ? "?force=true" : "")}",
            body: null, "Deleting the model", ct);

    /// <summary>Deletes one non-deployed published brain from the brain store (by SHA-256 or name).</summary>
    public Task<(TrainingDeleteResultDto? Result, string? Problem)> DeletePublishedBrainAsync(string key, CancellationToken ct = default) =>
        SendDeleteAsync(HttpMethod.Delete,
            $"/api/global/brains/{Uri.EscapeDataString(key)}",
            body: null, "Deleting the brain", ct);

    /// <summary>Deletes every non-deployed published brain whose model no longer exists.</summary>
    public Task<(TrainingDeleteResultDto? Result, string? Problem)> DeleteOrphanBrainsAsync(CancellationToken ct = default) =>
        SendDeleteAsync(HttpMethod.Delete,
            "/api/global/brains/orphans",
            body: null, "Deleting brains without a local model", ct);

    /// <summary>Delete ALL training and models; <paramref name="confirm"/> must be <see cref="WipeAllRequest.Phrase"/>.</summary>
    public Task<(TrainingDeleteResultDto? Result, string? Problem)> WipeAllAsync(string confirm, CancellationToken ct = default) =>
        SendDeleteAsync(HttpMethod.Post, "/api/global/wipe-all",
            JsonSerializer.Serialize(new WipeAllRequest { Confirm = confirm }, GlobalJsonContext.Default.WipeAllRequest), "Delete ALL", ct);

    private async Task<(TrainingDeleteResultDto? Result, string? Problem)> SendDeleteAsync(HttpMethod method, string url, string? body,
        string what, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(request, ct);
        if (!resp.IsSuccessStatusCode)
            return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"{what} failed ({(int)resp.StatusCode}).");
        return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.TrainingDeleteResultDto, ct) ?? new TrainingDeleteResultDto(), null);
    }

    /// <summary>Runs a local preflight 1-click fix endpoint (must be under <c>/api/global/</c>).</summary>
    public async Task<TrainActionResponse> PostPreflightActionAsync(string endpoint, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(endpoint) || !endpoint.StartsWith("/api/global/", StringComparison.Ordinal))
            return new TrainActionResponse { Ok = false, Mode = "preflight", Output = "Invalid preflight action endpoint." };
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(endpoint, content, ct);
        return await ReadTrainingResponseAsync(resp, "Preflight", ct);
    }

    /// <summary>Prepares a paused multi-hour training batch in the factory priority queue.</summary>
    public Task<(FactoryStatusDto? Status, string? Problem)> PrepareFactoryBatchAsync(int hours = 10, CancellationToken ct = default) =>
        PostFactoryAsync("/api/global/factory/prepare-batch",
            JsonContent.Create(new FactoryBatchRequest { Hours = hours }, GlobalJsonContext.Default.FactoryBatchRequest), ct);

    /// <summary>Validates and saves owner-edited Python code for an existing AI-generated reward plug-in.</summary>
    public async Task<GenerateSkillResponse> UpdateBehaviourSkillCodeAsync(string id, string code, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new UpdateSkillCodeRequest { Code = code }, GlobalJsonContext.Default.UpdateSkillCodeRequest);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.PutAsync($"/api/global/behaviours/{Uri.EscapeDataString(id)}/skill-code", content, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var detail = await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"Could not save reward code ({(int)resp.StatusCode}).";
            return new GenerateSkillResponse { Ok = false, Message = detail };
        }
        return await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.GenerateSkillResponse, ct)
            ?? new GenerateSkillResponse { Ok = false, Message = "Empty response from skill validator." };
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
