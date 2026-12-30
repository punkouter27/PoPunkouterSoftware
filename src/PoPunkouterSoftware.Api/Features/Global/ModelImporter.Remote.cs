using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

public sealed partial class ModelImporter
{
    /// <summary>
    /// The Azure site's upload: stage the file in the site's blob store, then follow the tools service's import of it
    /// (Blender for an .fbx, unite_import.py, the checks and the turntable) like a model made from code.
    /// </summary>
    private async Task<(ModelImportJobDto? Job, string? Problem)> StartRemoteUploadAsync(Job job, IFormFile file, string ext,
        double? heightM, double? massKg, string convention, string forward, bool force, bool neutralPose, CancellationToken ct)
    {
        string blob;
        Uri link;
        try
        {
            job.Begin(ModelImportSteps.Upload);
            await using (var content = file.OpenReadStream())
                (blob, link) = await staging.StageAsync(job.Id, $"{job.ModelId}{ext}", content, ct);
            job.Finish(ModelImportSteps.Upload, ok: true);
            _jobs[job.Id] = job;
            await PersistAsync(job, ct);
        }
        catch (Exception ex) when (ex is Azure.RequestFailedException or Azure.Identity.AuthenticationFailedException
                                       or InvalidOperationException or IOException)
        {
            _one.Release();
            logger.LogWarning(ex, "Staging the upload of {Id} failed", job.ModelId);
            return (null, "The upload could not be saved in the site's blob store. Try again in a minute.");
        }

        var body = new
        {
            mode = "upload",
            id = job.ModelId,
            force,
            url = link.ToString(),
            ext,
            convention,
            forward,
            heightM,
            massKg,
            neutralPose,
        };
        // the import outlives the upload request on purpose: the page polls the job
        _ = Task.Run(async () =>
        {
            try
            {
                await RunRemoteAsync(job, body);
            }
            finally
            {
                await staging.DeleteAsync(blob);
            }
        }, CancellationToken.None);
        return (job.Snapshot(), null);
    }

    /// <summary>
    /// Follows a build on the UNITE tools service (the Azure site): mirrors its steps and log into <paramref name="job"/>
    /// every two seconds, then re-reads the cloud model list so Step 1 shows the new model at once.
    /// </summary>
    private async Task RunRemoteAsync(Job job, object body)
    {
        try
        {
            job.AddLog("Starting the UNITE tools service (the first build after a quiet spell takes about half a minute)...");
            var (remote, problem) = await tools.StartBuildAsync(body, CancellationToken.None);
            if (remote is null)
            {
                job.Fail(problem ?? "The UNITE tools service did not start the build.");
                return;
            }
            job.RemoteJobId = remote.Id;
            await PersistAsync(job, CancellationToken.None);

            var deadline = clock.GetUtcNow() + TimeSpan.FromMinutes(25);
            var misses = 0;
            var lastSaved = clock.GetUtcNow();
            while (clock.GetUtcNow() < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), clock);
                if (await tools.GetJobAsync(remote.Id, CancellationToken.None) is not { } now)
                {
                    // the container restarted (a new revision, or it scaled in): its in-memory job is gone
                    if (++misses >= 15)
                    {
                        job.Fail("Lost track of the build on the UNITE tools service. Check UNITE Home, then try again.");
                        return;
                    }
                    continue;
                }
                misses = 0;
                job.Mirror(now.Steps.Select(s => (s.Name, s.State)), now.Log);
                job.Result = now.ParsedResult ?? job.Result;
                if (now.State == ModelImportStates.Failed)
                {
                    job.Fail(now.Error ?? "The build failed. See the log.");
                    return;
                }
                if (now.State == ModelImportStates.Done)
                {
                    await RecordRemoteMeshOverlayAsync(job.ModelId, job.Result, CancellationToken.None);
                    cloud.InvalidateModelCache(job.ModelId);
                    await cloud.RefreshAsync(CancellationToken.None);
                    job.AddLog($"Saved in the cloud model store (creatures/{job.ModelId}).");
                    job.Done(clock.GetUtcNow());
                    logger.LogInformation("Model {Id} built by the UNITE tools service", job.ModelId);
                    return;
                }
                if (clock.GetUtcNow() - lastSaved >= TimeSpan.FromSeconds(10))
                {
                    lastSaved = clock.GetUtcNow();
                    await PersistAsync(job, CancellationToken.None);
                }
            }
            job.Fail("The build took longer than 25 minutes.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Following the UNITE tools build of {Id} failed", job.ModelId);
            job.Fail($"The model could not be built: {ex.Message}");
        }
        finally
        {
            job.EndedAt ??= clock.GetUtcNow();
            await PersistAsync(job, CancellationToken.None);
            _one.Release();
        }
    }

    private async Task<ModelImportJobDto> RefreshPersistedJobAsync(ModelImportJobDto persisted, CancellationToken ct)
    {
        if (persisted.State != ModelImportStates.Running)
            return persisted;

        if (!string.IsNullOrWhiteSpace(persisted.RemoteJobId) && tools.IsConfigured)
        {
            if (await tools.GetJobAsync(persisted.RemoteJobId, ct) is { } now)
            {
                var stepMap = now.Steps.ToDictionary(s => s.Name, s => s.State, StringComparer.Ordinal);
                foreach (var step in persisted.Steps)
                    if (stepMap.TryGetValue(step.Name, out var st) && ModelImportStates.All.Contains(st))
                        step.State = st;
                persisted.Log = [.. now.Log.TakeLast(LogLines).Select(l => l.Length > 400 ? l[..400] + "…" : l)];
                persisted.Result = now.ParsedResult ?? persisted.Result;
                if (now.State == ModelImportStates.Failed)
                {
                    persisted.State = ModelImportStates.Failed;
                    persisted.Error = now.Error ?? "The build failed. See the log.";
                    persisted.EndedAt = clock.GetUtcNow();
                }
                else if (now.State == ModelImportStates.Done)
                {
                    await RecordRemoteMeshOverlayAsync(persisted.ModelId, persisted.Result, ct);
                    cloud.InvalidateModelCache(persisted.ModelId);
                    await cloud.RefreshAsync(ct);
                    persisted.State = ModelImportStates.Done;
                    persisted.EndedAt = clock.GetUtcNow();
                    persisted.Log.Add($"Saved in the cloud model store (creatures/{persisted.ModelId}).");
                }
                await store.SaveModelImportJobAsync(persisted, ct);
                return persisted;
            }
        }

        // If the host recycled and the remote job is gone (or expired past 25 minutes), check whether the model landed in the cloud store.
        if (clock.GetUtcNow() - persisted.StartedAt > TimeSpan.FromMinutes(25)
            || (!string.IsNullOrWhiteSpace(persisted.RemoteJobId) && tools.IsConfigured))
        {
            await cloud.RefreshAsync(ct);
            if (cloud.Current.Has(persisted.ModelId))
            {
                foreach (var step in persisted.Steps)
                    step.State = ModelImportStates.Done;
                persisted.State = ModelImportStates.Done;
                persisted.EndedAt = clock.GetUtcNow();
                persisted.Log.Add($"Model '{persisted.ModelId}' is present in the cloud model store.");
            }
            else if (clock.GetUtcNow() - persisted.StartedAt > TimeSpan.FromMinutes(25))
            {
                persisted.State = ModelImportStates.Failed;
                persisted.Error = "The host restarted while this build was running and the build did not finish. Try again.";
                persisted.EndedAt = clock.GetUtcNow();
            }
            await store.SaveModelImportJobAsync(persisted, ct);
        }
        return persisted;
    }

    private Task PersistAsync(Job job, CancellationToken ct) =>
        store.SaveModelImportJobAsync(job.Snapshot(), ct);

    private async Task RecordRemoteMeshOverlayAsync(string modelId, ModelImportResultDto? result, CancellationToken ct)
    {
        if (result?.DetailLevel is not { } dl || dl <= 0)
            return;
        await store.SaveMeshOverlayAsync(new UniteMeshOverlayRecord
        {
            ModelId = modelId,
            DetailLevel = dl,
            Verts = result.Verts,
            Tris = result.Tris,
            HasBlend = true,
            UpdatedAt = clock.GetUtcNow(),
            UpdatedBy = "azure",
        }, ct);
    }
}
