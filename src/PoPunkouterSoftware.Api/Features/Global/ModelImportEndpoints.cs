using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>Step 1 · Add a model: upload a rigged skinned mesh and follow it through the UNITE pipeline (<see cref="ModelImporter"/>).</summary>
internal static class ModelImportEndpoints
{
    internal static WebApplication MapModelImportEndpoints(this WebApplication app)
    {
        var models = app.MapGroup("/api/global/models").WithTags("Global").RequireAuthorization();

        models.MapGet("/import", (ModelImporter importer) => Results.Ok(importer.Status()))
            .WithName("GetModelImports");

        models.MapGet("/import/{id}", (string id, ModelImporter importer) =>
                importer.Get(id) is { } job ? Results.Ok(job) : Results.NotFound())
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
                var (job, problem) = await importer.StartAsync(file, id, Number(form[ModelImportFields.HeightM]),
                    Number(form[ModelImportFields.MassKg]), convention, forward, force, neutralPose, ct);
                return job is not null
                    ? Results.Accepted($"/api/global/models/import/{job.Id}", job)
                    : Results.Problem(problem, statusCode: importer.Unavailable is null ? StatusCodes.Status400BadRequest : StatusCodes.Status409Conflict);
            })
            .WithName("StartModelImport")
            .DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute((ModelImporter.MaxMegabytes + 1) * 1024L * 1024L))
            .WithMetadata(new RequestFormLimitsAttribute { MultipartBodyLengthLimit = (ModelImporter.MaxMegabytes + 1) * 1024L * 1024L })
            .RequireSameOrigin();

        // A simple creature made from code (owner, 2026-12-05): no file, no rig, no skin; its shapes are its visuals.
        models.MapPost("/primitive", async (ModelPrimitiveRequest request, IValidator<ModelPrimitiveRequest> validator,
                ModelImporter importer, CancellationToken ct) =>
            {
                var validation = await validator.ValidateAsync(request, ct);
                if (!validation.IsValid)
                    return Results.ValidationProblem(validation.ToDictionary());
                var (job, problem) = await importer.StartPrimitiveAsync(request, ct);
                return job is not null
                    ? Results.Accepted($"/api/global/models/import/{job.Id}", job)
                    : Results.Problem(problem, statusCode: importer.Unavailable is null ? StatusCodes.Status400BadRequest : StatusCodes.Status409Conflict);
            })
            .WithName("StartModelPrimitive")
            .RequireSameOrigin()
            .ProducesValidationProblem();

        // Delete model (Step 1; owner, 2026-12-08): on the PC only (models are repo files), never the Unitree R1. Its
        // behaviours and their runs go with it; published brains stay in the brain store. See TrainingWiper.
        models.MapDelete("/{id}", async (string id, TrainingWiper wiper, CancellationToken ct) =>
                GlobalBehaviourEndpoints.ToResult(await wiper.DeleteModelAsync(id, ct)))
            .WithName("DeleteGlobalModel")
            .RequireSameOrigin();

        return app;
    }

    private static double? Number(string? value) =>
        double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;
}
