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

    /// <summary>Start improving a Complete behaviour toward vN+1 while keeping vN frozen and exportable.</summary>
    public async Task<TrainActionResponse> ImproveBehaviourAsync(string id, string? requirements = null, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(
            new BehaviourImproveRequest { Requirements = requirements ?? "" },
            GlobalJsonContext.Default.BehaviourImproveRequest);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"/api/global/behaviours/{Uri.EscapeDataString(id)}/improve", content, ct);
        return await ReadTrainingResponseAsync(resp, "Improve", ct);
    }

    /// <summary>Cancels an open Improve cycle and restores the behaviour to Complete on its existing latest published version.</summary>
    public async Task<TrainActionResponse> CancelImproveBehaviourAsync(string id, CancellationToken ct = default)
    {
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"/api/global/behaviours/{Uri.EscapeDataString(id)}/cancel-improve", content, ct);
        return await ReadTrainingResponseAsync(resp, "Cancel Improve", ct);
    }

    /// <summary>Live training run metrics parsed from train_log.csv across laptop and cloud.</summary>
    public Task<BehaviourProgressDto?> GetTrainingProgressAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync("/api/global/training/progress", GlobalJsonContext.Default.BehaviourProgressDto, ct);

    /// <summary>Last acceptance verdict (accept_app.py + engine test) for one published brain and target repo; null when none yet.</summary>
    public async Task<BrainAcceptanceDto?> GetBrainAcceptanceAsync(string brainName, string repo, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync(
            $"/api/global/brains/{Uri.EscapeDataString(brainName)}/acceptance?repo={Uri.EscapeDataString(repo)}", ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NoContent || !resp.IsSuccessStatusCode)
            return null;
        return await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.BrainAcceptanceDto, ct);
    }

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

    /// <summary>Removes an open model/decision request from the shared Software Factory queue.</summary>
    public async Task<(FactoryStatusDto? Status, string? Problem)> DeleteFactoryRequestAsync(string id, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"/api/global/factory/requests/{Uri.EscapeDataString(id)}", ct);
        if (!resp.IsSuccessStatusCode)
            return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"Delete failed ({(int)resp.StatusCode}).");
        return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.FactoryStatusDto, ct), null);
    }

    /// <summary>Starts the factory in GO mode: enables automated model/behavior creation and queue processing.</summary>
    public Task<(FactoryStatusDto? Status, string? Problem)> StartFactoryGoAsync(CancellationToken ct = default) =>
        PostFactoryAsync("/api/global/factory/pause",
            JsonContent.Create(new FactoryPauseRequest { Paused = false, AutoCreate = true }, GlobalJsonContext.Default.FactoryPauseRequest), ct);

    /// <summary>Stops automatic model and behavior creation while keeping active and queued training running.</summary>
    public Task<(FactoryStatusDto? Status, string? Problem)> StopFactoryAutoCreateAsync(CancellationToken ct = default) =>
        PostFactoryAsync("/api/global/factory/pause",
            JsonContent.Create(new FactoryPauseRequest { Paused = false, AutoCreate = false }, GlobalJsonContext.Default.FactoryPauseRequest), ct);

    /// <summary>Saves the enabled compute backends for the Dark Software Factory (fastest available is chosen automatically).</summary>
    public Task<(FactoryStatusDto? Status, string? Problem)> SetFactoryDevicesAsync(IReadOnlyList<string> devices, CancellationToken ct = default) =>
        PostFactoryAsync("/api/global/factory/devices", JsonContent.Create(new FactoryDevicesRequest { Devices = [.. devices] }, GlobalJsonContext.Default.FactoryDevicesRequest), ct);

    /// <summary>Resets retries, places a stopped/failed behavior at #1 in the Software Factory queue, and triggers a check.</summary>
    public Task<(FactoryStatusDto? Status, string? Problem)> RestartFactoryBehaviourAsync(string behaviourId, bool launchNow = false, CancellationToken ct = default) =>
        PostFactoryAsync("/api/global/factory/restart", JsonContent.Create(new FactoryRestartRequest { BehaviourId = behaviourId, LaunchNow = launchNow }, GlobalJsonContext.Default.FactoryRestartRequest), ct);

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

    /// <summary>Copies a model and its brains into a registered UNITE app's GitHub repo asynchronously (202 + poll) so Azure App Service never 502-timeouts.</summary>
    public async Task<TrainActionResponse> CopyModelPackToGitHubAsync(string modelId, IReadOnlyList<string> brains, string repo,
        bool runAccept = false, bool includeUe5Presets = true, bool dryRun = false, Action<string>? onProgress = null, CancellationToken ct = default)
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
        using var startResp = await _http.PostAsync($"/api/global/models/{Uri.EscapeDataString(modelId)}/copy-pack/start", content, ct);
        if (!startResp.IsSuccessStatusCode)
            return await ReadTrainingResponseAsync(startResp, "Copy pack to GitHub", ct);

        var job = await startResp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.ModelPackExportJobDto, ct);
        if (job is null || string.IsNullOrWhiteSpace(job.JobId))
            return new TrainActionResponse { Ok = false, Mode = "export-to-repo", Output = "Export job did not return a job id." };

        var remoteId = job.RemoteJobId;
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(12);
        for (var missed = 0; job.State == ModelImportStates.Running && DateTimeOffset.UtcNow < deadline && missed < 20;)
        {
            if (!string.IsNullOrWhiteSpace(job.Phase))
                onProgress?.Invoke(job.Phase);
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            var query = string.IsNullOrWhiteSpace(remoteId) ? "" : $"?remoteId={Uri.EscapeDataString(remoteId)}";
            try
            {
                using var pollResp = await _http.GetAsync($"/api/global/models/copy-pack/jobs/{Uri.EscapeDataString(job.JobId)}{query}", ct);
                if (pollResp.IsSuccessStatusCode && await pollResp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.ModelPackExportJobDto, ct) is { } next)
                {
                    job = next;
                    if (!string.IsNullOrWhiteSpace(job.RemoteJobId))
                        remoteId = job.RemoteJobId;
                    missed = 0;
                    continue;
                }
                if (pollResp.StatusCode == System.Net.HttpStatusCode.NotFound && string.IsNullOrWhiteSpace(remoteId))
                    return new TrainActionResponse { Ok = false, Mode = "export-to-repo", Output = "Export job was lost (host restarted before remote job started). Try again." };
            }
            catch (HttpRequestException)
            {
                // Transient gateway/restart blip while polling; retry.
            }
            missed++;
        }

        if (job.Result is not null)
            return job.Result;

        return new TrainActionResponse
        {
            Ok = false,
            Mode = "export-to-repo",
            Output = job.State == ModelImportStates.Running
                ? "Export job timed out waiting for the UNITE tools service."
                : "Export job failed without details.",
        };
    }

    /// <summary>THE PLAYGROUND's standalone manifest of finished models and brains.</summary>
    public async Task<PlaygroundManifestDto?> GetPlaygroundAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync("/api/global/playground", ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.PlaygroundManifestDto, ct);
    }

    /// <summary>Creates all 8 (2×2×2) combinations of the three RL power-up checkboxes for one model + skill in a single click.</summary>
    public async Task<(CreateRlMatrixResponse? Result, string? Problem)> CreateRlMatrixAsync(
        CreateRlMatrixRequest request, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(request, GlobalJsonContext.Default.CreateRlMatrixRequest);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync("/api/global/behaviours/rl-matrix", content, ct);
        if (!resp.IsSuccessStatusCode)
            return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"Creating 8-way RL Matrix failed ({(int)resp.StatusCode}).");
        return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.CreateRlMatrixResponse, ct), null);
    }

    /// <summary>Stages published or candidate trained behaviours into The Playground and returns a multi-brain deep link.</summary>
    public async Task<(PlaygroundStageBehavioursResponse? Result, string? Problem)> StageBehavioursToPlaygroundAsync(
        PlaygroundStageBehavioursRequest request, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(request, GlobalJsonContext.Default.PlaygroundStageBehavioursRequest);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync("/api/global/playground/stage-behaviours", content, ct);
        if (!resp.IsSuccessStatusCode)
            return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"Staging brains to The Playground failed ({(int)resp.StatusCode}).");
        return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.PlaygroundStageBehavioursResponse, ct), null);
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
    public Task<(TrainingDeleteResultDto? Result, string? Problem)> RemoveBehaviourAsync(string id, bool force = false, CancellationToken ct = default) =>
        SendDeleteAsync(HttpMethod.Delete,
            $"/api/global/behaviours/{Uri.EscapeDataString(id)}{(force ? "?force=true" : "")}",
            body: null, "Deleting the behaviour", ct);

    /// <summary>Deletes a standalone published store brain from the brain store index.</summary>
    public Task<(TrainingDeleteResultDto? Result, string? Problem)> RemovePublishedBrainAsync(string key, bool force = false, CancellationToken ct = default) =>
        SendDeleteAsync(HttpMethod.Delete,
            $"/api/global/brains/{Uri.EscapeDataString(key)}{(force ? "?force=true" : "")}",
            body: null, "Deleting the published brain", ct);

    /// <summary>
    /// Deletes all behaviours, runs, AI-generated skills, and non-deployed published brains, stops active training,
    /// puts the factory on Stop, and clears the priority queue while keeping all models intact.
    /// </summary>
    public Task<(TrainingDeleteResultDto? Result, string? Problem)> RemoveAllBehavioursAsync(CancellationToken ct = default) =>
        SendDeleteAsync(HttpMethod.Delete, "/api/global/behaviours", body: null, "Deleting all behaviors", ct);

    /// <summary>Deletes a model and its behaviours (on the PC; never the Unitree R1).</summary>
    public Task<(TrainingDeleteResultDto? Result, string? Problem)> DeleteModelAsync(string id, bool force = false, CancellationToken ct = default) =>
        SendDeleteAsync(HttpMethod.Delete,
            $"/api/global/models/{Uri.EscapeDataString(id)}{(force ? "?force=true" : "")}",
            body: null, "Deleting the model", ct);

    /// <summary>Adopts a CLI-published store brain as v1 and opens v2 in progress for improvement.</summary>
    public async Task<TrainActionResponse> AdoptAndImproveBrainAsync(
        string creature, string skill, string brainName, string policySha256, string? requirements = null, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new BehaviourAdoptImproveRequest
        {
            Creature = creature,
            Skill = skill,
            BrainName = brainName,
            PolicySha256 = policySha256,
            Requirements = requirements ?? "",
        }, GlobalJsonContext.Default.BehaviourAdoptImproveRequest);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync("/api/global/behaviours/adopt-improve", content, ct);
        return await ReadTrainingResponseAsync(resp, "Adopt & Improve", ct);
    }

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

    /// <summary>Runs the reward-shaping critic &amp; early-stop heuristic for one behaviour (trim-safe JSON parsing).</summary>
    public async Task<(bool Ok, bool EarlyStop, string Decision, string Summary, string Model)> EvaluateBehaviourCriticAsync(
        string id, CancellationToken ct = default)
    {
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"/api/global/behaviours/{Uri.EscapeDataString(id)}/critic", content, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var detail = await ProblemDetailsParser.TryReadDetailAsync(resp, ct) ?? $"Critic request failed ({(int)resp.StatusCode}).";
            return (false, false, "error", detail, "");
        }
        var raw = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        var decision = root.TryGetProperty("decision", out var d) ? d.GetString() ?? "continue" : "continue";
        var earlyStop = root.TryGetProperty("recommendEarlyStop", out var e) && e.ValueKind == JsonValueKind.True;
        var summary = root.TryGetProperty("summary", out var s) ? s.GetString() ?? "" : "";
        var model = root.TryGetProperty("model", out var m) ? m.GetString() ?? "" : "";
        var signals = root.TryGetProperty("signals", out var sig) && sig.ValueKind == JsonValueKind.Array
            ? string.Join(" · ", sig.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)))
            : "";
        var text = string.IsNullOrWhiteSpace(signals) ? summary : $"{summary}\nSignals: {signals}";
        return (true, earlyStop, decision, text, model);
    }
}
