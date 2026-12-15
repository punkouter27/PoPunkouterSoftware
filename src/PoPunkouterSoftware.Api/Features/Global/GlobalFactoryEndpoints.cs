using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// <c>GET /api/global/factory</c>: what the UNITE training factory is doing now and did recently (owner 2026-12-14), and
/// <c>POST /api/global/factory/requests/{id}/files</c>: the owner's answer to an <c>asset</c> request. The site never edits status.json;
/// the factory picks the files up on its next cycle.
/// </summary>
internal static class GlobalFactoryEndpoints
{
    /// <summary>One upload call may carry several files of up to <see cref="FactoryIntake.MaxFileBytes"/> each.</summary>
    private const long RequestLimit = 4L * 1024 * 1024 * 1024;

    internal static WebApplication MapGlobalFactoryEndpoints(this WebApplication app)
    {
        // A missing or bad status file is an empty state (HasRun = false), never an error.
        app.MapGet("/api/global/factory", (LocalTrainingService local) =>
                Results.Ok(FactoryStatusReader.ReadFile(local.RepoRoot)))
            .WithTags("Global")
            .WithName("GetGlobalFactory")
            .RequireAuthorization();

        app.MapPost("/api/global/factory/requests/{id}/files", async (string id, HttpRequest request, LocalTrainingService local, CancellationToken ct) =>
            {
                if (!FactoryIntake.IsValidId(id))
                    return Problem("That request id is not valid.", StatusCodes.Status400BadRequest);
                if (local.RepoRoot is not { } root)
                    return Problem("Files can only be submitted when the site runs on your PC.", StatusCodes.Status409Conflict);
                var ask = FactoryStatusReader.ReadFile(root).Requests
                    .FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal) && string.Equals(r.Kind, "asset", StringComparison.Ordinal));
                if (ask is null)
                    return Problem("No file request with that id is waiting.", StatusCodes.Status404NotFound);
                if (!request.HasFormContentType)
                    return Problem("Send the files as multipart/form-data.", StatusCodes.Status400BadRequest);

                var form = await request.ReadFormAsync(ct);
                if (form.Files.Count == 0)
                    return Problem("Choose at least one file.", StatusCodes.Status400BadRequest);

                // Check every file first so a bad one saves nothing.
                foreach (var file in form.Files)
                {
                    var name = FactoryIntake.SanitizeFileName(file.FileName);
                    if (!FactoryIntake.IsAllowedExtension(name, ask.Accept))
                        return Problem($"{name}: that file type is not accepted here. Use {string.Join(", ", ask.Accept.Count > 0 ? ask.Accept : FactoryIntake.DefaultAccept)}.", StatusCodes.Status400BadRequest);
                    if (file.Length is 0 or > FactoryIntake.MaxFileBytes)
                        return Problem($"{name}: files must be between 1 byte and {FactoryIntake.MaxFileBytes / (1024 * 1024)} MB.", StatusCodes.Status400BadRequest);
                }

                var dir = FactoryIntake.RequestDir(root, id);
                var saved = new List<FactoryFileDto>();
                foreach (var file in form.Files)
                {
                    await using var target = FactoryIntake.CreateUnique(dir, FactoryIntake.SanitizeFileName(file.FileName));
                    await using var source = file.OpenReadStream();
                    await source.CopyToAsync(target, ct);
                    saved.Add(new FactoryFileDto { File = Path.GetFileName(target.Name), Size = target.Length, At = DateTimeOffset.UtcNow });
                }

                return Results.Ok(new FactoryUploadResultDto { Saved = saved, Files = FactoryIntake.List(dir) });
            })
            .WithTags("Global")
            .WithName("UploadGlobalFactoryFiles")
            .DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(RequestLimit))
            .WithMetadata(new RequestFormLimitsAttribute { MultipartBodyLengthLimit = RequestLimit })
            .RequireAuthorization()
            .RequireSameOrigin();

        // The owner's order for the work list. Writes only priorities.json; the factory reads it on its next cycle.
        app.MapPost("/api/global/factory/priorities", (FactoryPrioritiesRequest body, LocalTrainingService local, TimeProvider clock) =>
            {
                if (local.RepoRoot is not { } root)
                    return Problem("The order can only be saved when the site runs on your PC.", StatusCodes.Status409Conflict);
                var known = FactoryStatusReader.ReadFile(root).Queue.Select(q => q.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
                var problems = FactoryPriorities.Validate(body?.Order, known);
                if (problems.Count > 0)
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["order"] = [.. problems.Take(10)] });
                return Results.Ok(FactoryPriorities.Save(root, body!.Order, clock.GetUtcNow()) ?? new FactoryPrioritiesDto());
            })
            .WithTags("Global")
            .WithName("SaveGlobalFactoryPriorities")
            .RequireAuthorization()
            .RequireSameOrigin()
            .ProducesValidationProblem();
        return app;
    }

    private static IResult Problem(string detail, int status) => Results.Problem(detail, statusCode: status);
}
