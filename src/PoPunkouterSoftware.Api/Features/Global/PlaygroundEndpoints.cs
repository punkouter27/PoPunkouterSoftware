using System.Text.RegularExpressions;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Endpoints for THE PLAYGROUND (<c>/playground</c>): serves the standalone extra copy of
/// finished UNITE models and brains (<see cref="PlaygroundStore"/>: blob in Azure, disk otherwise). Owner-authorized.
/// </summary>
internal static partial class PlaygroundEndpoints
{
    [GeneratedRegex(@"^(?:scene\.xml|creature\.xml|contract\.json|skin\.glb|thumb\.(?:gif|webp)|[a-z0-9_]{1,64}\.gen\.js|meshes/[A-Za-z0-9_.-]{1,128}\.(?:obj|stl|STL|png))$")]
    internal static partial Regex PlaygroundModelFile();

    internal static WebApplication MapPlaygroundEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/global/playground").WithTags("Global").RequireAuthorization();

        group.MapGet("", async (PlaygroundStore store, CancellationToken ct) =>
                Results.Ok(await store.GetManifestAsync(ct)))
            .WithName("GetPlaygroundManifest");

        group.MapPost("/sync", async (PlaygroundStore store, CancellationToken ct) =>
                Results.Ok(await store.SyncAllAsync(ct)))
            .WithName("SyncPlaygroundCopies")
            .RequireSameOrigin();

        group.MapPost("/export/{name}", async (string name, PlaygroundStore store, UniteHistoryService history, CancellationToken ct) =>
            {
                var result = await store.ExportBrainAsync(name, ct);
                if (result.Ok)
                    await history.RecordAsync(HistoryKinds.Export, $"playground:{name}", $"Sent {name} to The Playground", ct,
                        details: [$"Brain: {name}"]);
                return result.Ok ? Results.Ok(result) : Results.Problem(result.Message, statusCode: StatusCodes.Status409Conflict);
            })
            .WithName("ExportBrainToPlayground")
            .RequireSameOrigin();

        group.MapDelete("/brains/{name}", async (string name, PlaygroundStore store, UniteHistoryService history, CancellationToken ct) =>
            {
                var result = await store.RemoveBrainAsync(name, ct);
                if (result.Ok)
                    await history.RecordAsync(HistoryKinds.Delete, $"playground:{name}", $"Removed {name} from The Playground", ct,
                        details: [$"Brain: {name}"]);
                return result.Ok ? Results.Ok(result) : Results.Problem(result.Message, statusCode: StatusCodes.Status409Conflict);
            })
            .WithName("RemoveBrainFromPlayground")
            .RequireSameOrigin();

        group.MapGet("/models/{id}/{**path}", async (string id, string path, PlaygroundStore store, HttpContext http, CancellationToken ct) =>
            {
                if (!PlaygroundModelFile().IsMatch(path) || await store.ReadModelFileAsync(id, path, ct) is not { } bytes)
                    return Results.NotFound();

                http.Response.Headers.CacheControl = GlobalUniteGalleryEndpoints.ShortCache;
                return Results.Bytes(bytes, GlobalUniteGalleryEndpoints.ContentType(path));
            })
            .WithName("GetPlaygroundModelFile");

        group.MapGet("/brains/{name}/{kind}", async (string name, string kind, PlaygroundStore store, HttpContext http, CancellationToken ct) =>
            {
                if (kind is not ("onnx" or "sidecar") || await store.ReadBrainFileAsync(name, kind, ct) is not { } bytes)
                    return Results.NotFound();

                http.Response.Headers.CacheControl = GlobalUniteGalleryEndpoints.ShortCache;
                return Results.Bytes(bytes, kind == "onnx" ? "application/octet-stream" : "application/json");
            })
            .WithName("GetPlaygroundBrainFile");

        return app;
    }
}
