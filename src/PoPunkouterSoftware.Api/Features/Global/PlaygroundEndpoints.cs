using System.Text.RegularExpressions;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Endpoints for THE PLAYGROUND (<c>/playground</c>): serves the standalone extra copy of
/// finished UNITE models and brains under <c>App_Data/global/playground/</c>. Owner-authorized.
/// </summary>
internal static partial class PlaygroundEndpoints
{
    [GeneratedRegex(@"^(?:scene\.xml|creature\.xml|contract\.json|skin\.glb|thumb\.gif|[a-z0-9_]{1,64}\.gen\.js|meshes/[A-Za-z0-9_.-]{1,128}\.(?:obj|stl|STL|png))$")]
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

        group.MapGet("/models/{id}/{**path}", (string id, string path, PlaygroundStore store, HttpContext http) =>
            {
                if (!PlaygroundModelFile().IsMatch(path)
                    || store.ResolveModelFile(id, path) is not { } full
                    || !File.Exists(full))
                {
                    return Results.NotFound();
                }

                http.Response.Headers.CacheControl = GlobalUniteGalleryEndpoints.ShortCache;
                return Results.File(full, GlobalUniteGalleryEndpoints.ContentType(path));
            })
            .WithName("GetPlaygroundModelFile");

        group.MapGet("/brains/{name}/{kind}", (string name, string kind, PlaygroundStore store, HttpContext http) =>
            {
                if (kind is not ("onnx" or "sidecar")
                    || store.ResolveBrainFile(name, kind) is not { } full
                    || !File.Exists(full))
                {
                    return Results.NotFound();
                }

                http.Response.Headers.CacheControl = GlobalUniteGalleryEndpoints.ShortCache;
                var contentType = kind == "onnx" ? "application/octet-stream" : "application/json";
                return Results.File(full, contentType);
            })
            .WithName("GetPlaygroundBrainFile");

        return app;
    }
}
