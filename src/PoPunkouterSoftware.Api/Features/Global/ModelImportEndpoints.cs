using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>Step 1 · Add a model: upload a rigged skinned mesh, or design &amp; preview non-skinned creatures and objects from code or AI (<see cref="ModelImporter"/>, <see cref="ModelPrimitiveGenerator"/>).</summary>
internal static class ModelImportEndpoints
{
    internal static WebApplication MapModelImportEndpoints(this WebApplication app)
    {
        var models = app.MapGroup("/api/global/models").WithTags("Global").RequireAuthorization();

        models.MapGet("/import", async (ModelImporter importer, ModelPrimitiveGenerator generator, CancellationToken ct) =>
            {
                var (aiReady, aiReason) = await generator.CheckAiReadyAsync(ct);
                return Results.Ok(await importer.StatusAsync(aiReady, aiReason, ct));
            })
            .WithName("GetModelImports");

        models.MapGet("/import/{id}", async (string id, ModelImporter importer, UniteInventoryService inventory,
                GlobalDataStore dataStore, CancellationToken ct) =>
            {
                if (await importer.GetAsync(id, ct) is not { } job)
                    return Results.NotFound();
                if (job.State == ModelImportStates.Done)
                {
                    dataStore.InvalidateCache();
                    inventory.Invalidate();
                }
                return Results.Ok(job);
            })
            .WithName("GetModelImport");

        models.MapPost("/import", async (HttpRequest request, ModelImporter importer, CancellationToken ct) =>
            {
                if (!request.HasFormContentType)
                    return Results.Problem("Send the mesh as multipart/form-data.", statusCode: StatusCodes.Status400BadRequest);
                var form = await request.ReadFormAsync(ct);
                if (form.Files.GetFile(ModelImportFields.File) is not { } file)
                    return Results.Problem("Choose a .glb or .fbx file.", statusCode: StatusCodes.Status400BadRequest);
                var id = form[ModelImportFields.Id].ToString().Trim();
                var convention = form[ModelImportFields.Convention].ToString() is { Length: > 0 } c ? c : "auto";
                var forward = form[ModelImportFields.Forward].ToString() is { Length: > 0 } f ? f : "auto";
                var force = string.Equals(form[ModelImportFields.Force].ToString(), "true", StringComparison.OrdinalIgnoreCase);
                var neutralPose = string.Equals(form[ModelImportFields.NeutralPose].ToString(), "true", StringComparison.OrdinalIgnoreCase);
                var handover = new MeshHandover(
                    string.Equals(form[ModelImportFields.Train].ToString(), "true", StringComparison.OrdinalIgnoreCase),
                    form[ModelImportFields.Request].ToString().Trim() is { Length: > 0 } asked ? asked : null);
                var (job, problem) = await importer.StartAsync(file, id, Number(form[ModelImportFields.HeightM]),
                    Number(form[ModelImportFields.MassKg]), convention, forward, force, neutralPose, handover, ct);
                return job is not null
                    ? Results.Accepted($"/api/global/models/import/{job.Id}", job)
                    : Results.Problem(problem, statusCode: importer.Unavailable is null ? StatusCodes.Status400BadRequest : StatusCodes.Status409Conflict);
            })
            .WithName("StartModelImport")
            .DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute((ModelImporter.LocalMaxMegabytes + 1) * 1024L * 1024L))
            .WithMetadata(new RequestFormLimitsAttribute { MultipartBodyLengthLimit = (ModelImporter.LocalMaxMegabytes + 1) * 1024L * 1024L })
            .RequireSameOrigin();

        // A non-skinned creature or object made from a built-in preset (no file, no rig, no skin; its MuJoCo shapes are its visuals).
        models.MapPost("/primitive", async (ModelPrimitiveRequest request, IValidator<ModelPrimitiveRequest> validator,
                ModelImporter importer, CancellationToken ct) =>
            {
                var validation = await validator.ValidateAsync(request, ct);
                if (!validation.IsValid)
                    return Results.ValidationProblem(validation.ToDictionary());
                var (job, problem) = await importer.StartPrimitiveAsync(request, ct);
                return job is not null
                    ? Results.Accepted($"/api/global/models/import/{job.Id}", job)
                    : Results.Problem(problem, statusCode: importer.PrimitiveUnavailable is null ? StatusCodes.Status400BadRequest : StatusCodes.Status409Conflict);
            })
            .WithName("StartModelPrimitive")
            .RequireSameOrigin()
            .ProducesValidationProblem();

        // AI description-to-model generator: describe any creature or object in plain English, auto-compiled & verified in MuJoCo for live 3D preview.
        models.MapPost("/generate", async (ModelGenerateRequest request, IValidator<ModelGenerateRequest> validator,
                ModelPrimitiveGenerator generator, CancellationToken ct) =>
            {
                var validation = await validator.ValidateAsync(request, ct);
                if (!validation.IsValid)
                    return Results.ValidationProblem(validation.ToDictionary());
                var (preview, problem) = await generator.GenerateAsync(request, ct);
                if (preview is not null)
                    return Results.Ok(preview);
                var status = generator.PreviewUnavailable is not null
                    ? StatusCodes.Status409Conflict
                    : !generator.IsAiAvailable
                        ? StatusCodes.Status503ServiceUnavailable
                        : StatusCodes.Status400BadRequest;
                return Results.Problem(problem, statusCode: status);
            })
            .WithName("GenerateModelPrimitive")
            .RequireSameOrigin()
            .ProducesValidationProblem();

        // Compile and live-preview edited/custom MJCF XML directly in MuJoCo (no save).
        models.MapPost("/preview-mjcf", async (ModelPreviewMjcfRequest request, IValidator<ModelPreviewMjcfRequest> validator,
                ModelPrimitiveGenerator generator, CancellationToken ct) =>
            {
                var validation = await validator.ValidateAsync(request, ct);
                if (!validation.IsValid)
                    return Results.ValidationProblem(validation.ToDictionary());
                var (preview, problem) = await generator.PreviewMjcfAsync(request, ct);
                return preview is not null
                    ? Results.Ok(preview)
                    : Results.Problem(problem, statusCode: generator.PreviewUnavailable is null ? StatusCodes.Status400BadRequest : StatusCodes.Status409Conflict);
            })
            .WithName("PreviewModelMjcf")
            .RequireSameOrigin()
            .ProducesValidationProblem();

        // Compile and live-preview a built-in preset (worm, spider, chair, cabinet) before saving.
        models.MapPost("/preview-preset", async (ModelPreviewPresetRequest request, IValidator<ModelPreviewPresetRequest> validator,
                ModelPrimitiveGenerator generator, CancellationToken ct) =>
            {
                var validation = await validator.ValidateAsync(request, ct);
                if (!validation.IsValid)
                    return Results.ValidationProblem(validation.ToDictionary());
                var (preview, problem) = await generator.PreviewPresetAsync(request, ct);
                return preview is not null
                    ? Results.Ok(preview)
                    : Results.Problem(problem, statusCode: generator.PreviewUnavailable is null ? StatusCodes.Status400BadRequest : StatusCodes.Status409Conflict);
            })
            .WithName("PreviewModelPreset")
            .RequireSameOrigin()
            .ProducesValidationProblem();

        // Save a previewed/approved programmatic MJCF model (unite/creatures/<id> on the PC, the blob store on Azure) and run all UNITE checks.
        models.MapPost("/custom", async (ModelCustomCreateRequest request, IValidator<ModelCustomCreateRequest> validator,
                ModelImporter importer, CancellationToken ct) =>
            {
                var validation = await validator.ValidateAsync(request, ct);
                if (!validation.IsValid)
                    return Results.ValidationProblem(validation.ToDictionary());
                var (job, problem) = await importer.StartCustomPrimitiveAsync(request, ct);
                return job is not null
                    ? Results.Accepted($"/api/global/models/import/{job.Id}", job)
                    : Results.Problem(problem, statusCode: importer.PrimitiveUnavailable is null ? StatusCodes.Status400BadRequest : StatusCodes.Status409Conflict);
            })
            .WithName("StartCustomModelPrimitive")
            .RequireSameOrigin()
            .ProducesValidationProblem();

        // Progressively generate or add headless-Blender mesh detail (Lv 0 -> 1 -> 2 -> 3...) to an existing model's skin.glb.
        models.MapPost("/{id}/refine-mesh", async (string id, ModelImporter importer, CancellationToken ct) =>
            {
                var (job, problem) = await importer.StartRefineMeshAsync(id, ct);
                return job is not null
                    ? Results.Accepted($"/api/global/models/import/{job.Id}", job)
                    : Results.Problem(problem, statusCode: StatusCodes.Status409Conflict);
            })
            .WithName("RefineModelMesh")
            .RequireSameOrigin();

        // Pull a cloud-refined visual mesh overlay (skin.glb + source.blend) into local unite/creatures/<id>/ for git.
        models.MapPost("/{id}/sync-mesh", async (string id, ModelImporter importer, GlobalDataStore dataStore,
                UniteInventoryService inventory, CancellationToken ct) =>
            {
                var (result, problem) = await importer.SyncCloudMeshToLocalAsync(id, ct);
                if (result is null)
                    return Results.Problem(problem, statusCode: StatusCodes.Status409Conflict);
                dataStore.InvalidateCache();
                inventory.Invalidate();
                return Results.Ok(result);
            })
            .WithName("SyncModelMeshFromCloud")
            .RequireSameOrigin();

        // Download editable Blender scene (.blend) saved alongside skin.glb (prefers newest cloud overlay when ahead or on Azure).
        models.MapGet("/{id}/source.blend", async (string id, LocalTrainingService local, UniteCloudCreatures cloud,
                UniteBehaviourStore store, CancellationToken ct) =>
            {
                if (!ModelPrimitives.IsValidModelId(id))
                    return Results.BadRequest();
                var localLevel = UniteInventoryService.ReadSkinDetailLevel(local.RepoRoot, id);
                var overlay = await store.GetMeshOverlayAsync(id, ct);
                var preferCloud = local.RepoRoot is null || (overlay is { DetailLevel: > 0 } && overlay.DetailLevel >= localLevel);
                if (preferCloud && await cloud.GetOverlayFileAsync(id, "files", "source.blend", ct) is { } cloudBytes)
                    return Results.File(cloudBytes, "application/octet-stream", $"{id}.blend");
                if (local.RepoRoot is { } root)
                {
                    var blendPath = Path.Combine(UnitePaths.CreatureDir(root, id), "source.blend");
                    if (File.Exists(blendPath))
                        return Results.File(await File.ReadAllBytesAsync(blendPath, ct), "application/octet-stream", $"{id}.blend");
                }
                if (await cloud.GetOverlayFileAsync(id, "files", "source.blend", ct) is { } fallbackBytes)
                    return Results.File(fallbackBytes, "application/octet-stream", $"{id}.blend");
                return Results.NotFound(new { error = $"No saved source.blend found for '{id}'. Run Mesh Lv1 / Refine with Blender first." });
            })
            .WithName("DownloadModelBlendScene");

        // Delete model (UNITE Home): stops any in-progress training, removes all behaviours, runs, non-deployed brains,
        // and local/cloud traces. Never the Unitree R1. See TrainingWiper.
        models.MapDelete("/{id}", async (string id, bool? force, TrainingWiper wiper, GlobalDataStore dataStore,
                UniteInventoryService inventory, LocalTrainingService local, UniteFactoryCloudStore factoryCloud, TimeProvider clock,
                IHubContext<RefreshHub> hub, CancellationToken ct) =>
            {
                var outcome = await wiper.DeleteModelAsync(id, force == true, ct);
                if (outcome.Result is not null)
                {
                    dataStore.InvalidateCache();
                    inventory.Invalidate();
                    if (factoryCloud.IsEnabled && local.RepoRoot is { } root)
                    {
                        await factoryCloud.PublishPrioritiesAsync(root, clock.GetUtcNow(), ct);
                        await factoryCloud.PublishIfChangedAsync(root, ct);
                    }
                    try
                    {
                        await hub.Clients.All.SendAsync("TrainingUpdated", new { modelId = id, kind = "model-deleted" }, ct);
                    }
                    catch (Exception)
                    {
                        // Non-fatal: the HTTP response still returns the delete summary.
                    }
                }
                return GlobalBehaviourEndpoints.ToResult(outcome);
            })
            .WithName("DeleteGlobalModel")
            .RequireSameOrigin();

        return app;
    }

    private static double? Number(string? value) =>
        double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;
}
