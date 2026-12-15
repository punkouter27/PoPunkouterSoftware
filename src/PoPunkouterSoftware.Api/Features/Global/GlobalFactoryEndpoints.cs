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

        // Owner 2026-12-15: everything from the website, no command line. Pause/resume, answers, and "check now".
        app.MapPost("/api/global/factory/pause", (FactoryPauseRequest body, LocalTrainingService local, TimeProvider clock) =>
            {
                if (local.RepoRoot is not { } root)
                    return Problem("The factory can only be paused when the site runs on your PC.", StatusCodes.Status409Conflict);
                FactoryControls.SetPaused(root, body?.Paused ?? false, clock.GetUtcNow());
                return Results.Ok(FactoryStatusReader.ReadFile(root));
            })
            .WithTags("Global")
            .WithName("PauseGlobalFactory")
            .RequireAuthorization()
            .RequireSameOrigin();

        app.MapPost("/api/global/factory/requests/{id}/answer", (string id, FactoryAnswerRequest body, LocalTrainingService local, TimeProvider clock) =>
            {
                if (!FactoryIntake.IsValidId(id))
                    return Problem("That request id is not valid.", StatusCodes.Status400BadRequest);
                if (local.RepoRoot is not { } root)
                    return Problem("Answers can only be sent when the site runs on your PC.", StatusCodes.Status409Conflict);
                var answer = body?.Answer?.Trim() ?? "";
                if (answer.Length is 0 or > FactoryControls.MaxAnswer)
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["answer"] = [$"Write an answer of 1 to {FactoryControls.MaxAnswer} characters."] });
                var ask = FactoryStatusReader.ReadFile(root).Requests.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
                if (ask is null)
                    return Problem("No request with that id.", StatusCodes.Status404NotFound);
                if (string.Equals(ask.Kind, "asset", StringComparison.Ordinal))
                    return Problem("That request needs a file: use its Choose Files button.", StatusCodes.Status400BadRequest);
                FactoryControls.SetAnswer(root, id, answer, clock.GetUtcNow());
                return Results.Ok(FactoryStatusReader.ReadFile(root));
            })
            .WithTags("Global")
            .WithName("AnswerGlobalFactoryRequest")
            .RequireAuthorization()
            .RequireSameOrigin()
            .ProducesValidationProblem();

        // One factory cycle now, like the scheduled task: the same script and the Python it last ran with.
        app.MapPost("/api/global/factory/check", (LocalTrainingService local, TimeProvider clock, ILoggerFactory logs) =>
            {
                if (local.RepoRoot is not { } root)
                    return Problem("A check can only run when the site runs on your PC.", StatusCodes.Status409Conflict);
                if (FactoryControls.IsCycleRunning(root, clock.GetUtcNow()))
                    return Problem("A check is already running. The page updates when it finishes.", StatusCodes.Status409Conflict);
                var script = Path.Combine(root, "scripts", "global", "unite_factory.py");
                if (!File.Exists(script))
                    return Problem("The factory script is missing from this PC's repo.", StatusCodes.Status409Conflict);
                var start = new System.Diagnostics.ProcessStartInfo(FactoryControls.PythonPath(root) ?? "python")
                {
                    WorkingDirectory = root,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                start.ArgumentList.Add(script);
                start.ArgumentList.Add("cycle");
                try
                {
                    using var _ = System.Diagnostics.Process.Start(start);
                }
                catch (System.ComponentModel.Win32Exception ex)
                {
                    logs.CreateLogger("GlobalFactory").LogWarning(ex, "Could not start a factory check");
                    return Problem("Python could not be started for the check: " + ex.Message, StatusCodes.Status500InternalServerError);
                }
                var status = FactoryStatusReader.ReadFile(root);
                status.Factory.CycleRunning = true;
                return Results.Ok(status);
            })
            .WithTags("Global")
            .WithName("CheckGlobalFactoryNow")
            .RequireAuthorization()
            .RequireSameOrigin();
        return app;
    }

    private static IResult Problem(string detail, int status) => Results.Problem(detail, statusCode: status);
}
