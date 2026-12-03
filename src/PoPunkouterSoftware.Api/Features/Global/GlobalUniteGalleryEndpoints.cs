using System.Text.RegularExpressions;
using PoPunkouterSoftware.Infrastructure;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// The UNITE gallery and live player (/global/unite/gallery, /global/unite/live). Owner sign-in on every route.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>GET /api/global/unite/gallery</c>: the index (gallery.json).</item>
/// <item><c>GET /api/global/unite/gallery/{*path}</c>: a GIF, a reference trajectory or a generated runtime from
///   <c>App_Data/global/unite_gallery</c> (scripts/global/unite_gallery.py).</item>
/// <item><c>GET /api/global/unite/creatures/{id}/{*path}</c>: scene.xml, creature.xml, contract.json, meshes and
///   the rigged skinned mesh <c>skin.glb</c> (UNITE R47) of a creature, read from <c>docs/unite/creatures</c>
///   (published as <c>App_Data/unite/creatures</c>).</item>
/// <item><c>GET /api/global/unite/brains/{sha}/onnx|sidecar</c>: a brain from the private brain store, streamed
///   through the site's identity (never copied into this public repo, UNITE R44).</item>
/// </list>
/// Every path is matched against an allow-list before it touches the disk, and resolved paths must stay
/// inside their root.
/// </remarks>
internal static partial class GlobalUniteGalleryEndpoints
{
    /// <summary>Brain files and per-hash gallery files never change under their name.</summary>
    internal const string ImmutableCache = "private, max-age=31536000, immutable";

    /// <summary>The index and turntables are rebuilt in place, so the browser revalidates after five minutes.</summary>
    internal const string ShortCache = "private, max-age=300";

    [GeneratedRegex("^[a-z0-9_]{1,64}$")]
    internal static partial Regex CreatureId();

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,128}$")]
    internal static partial Regex RunName();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    internal static partial Regex PolicySha();

    [GeneratedRegex(@"^(?:[a-z0-9_]{1,64}\.(?:mesh\.)?gif|runtime/[a-z0-9_]{1,64}\.gen\.js|[a-z0-9_]{1,64}/[0-9a-f]{16}\.(?:gif|ref\.json))$")]
    internal static partial Regex GalleryFile();

    [GeneratedRegex(@"^(?:scene\.xml|creature\.xml|contract\.json|skin\.glb|meshes/[A-Za-z0-9_.-]{1,128}\.(?:obj|stl|STL|png))$")]
    internal static partial Regex CreatureFile();

    internal static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".gif" => "image/gif",
        ".js" => "text/javascript",
        ".json" => "application/json",
        ".xml" => "application/xml",
        ".png" => "image/png",
        ".glb" => "model/gltf-binary",
        _ => "application/octet-stream",
    };

    /// <summary>
    /// <c>root/relative</c>, or null when it would leave <paramref name="root"/> (the allow-lists already
    /// forbid <c>..</c>; this is the second lock).
    /// </summary>
    internal static string? Inside(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    /// <summary>
    /// Where the creature prefabs are: the published copy under the content root, else <c>docs/unite/creatures</c>
    /// found by walking up from the content root (a local run from the source tree).
    /// </summary>
    internal static string? CreaturesRoot(string contentRoot)
    {
        var published = Path.Combine(contentRoot, "App_Data", "unite", "creatures");
        if (Directory.Exists(published))
            return published;
        for (var dir = new DirectoryInfo(contentRoot); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "docs", "unite", "creatures");
            if (Directory.Exists(candidate))
                return candidate;
        }

        return null;
    }

    internal static string? BehaviourRunsRoot(string contentRoot)
    {
        for (var dir = new DirectoryInfo(contentRoot); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "docs", "unite", "behaviour_runs");
            if (Directory.Exists(candidate))
                return candidate;
        }

        return null;
    }

    internal static WebApplication MapGlobalUniteGalleryEndpoints(this WebApplication app)
    {
        var galleryRoot = Path.Combine(app.Environment.ContentRootPath, "App_Data", "global", "unite_gallery");
        var creaturesRoot = CreaturesRoot(app.Environment.ContentRootPath);
        var runsRoot = app.Environment.IsDevelopment() ? BehaviourRunsRoot(app.Environment.ContentRootPath) : null;
        var unite = app.MapGroup("/api/global/unite").WithTags("Global").RequireAuthorization();

        unite.MapGet("/gallery", (GlobalDataStore store) => Results.Ok(store.LoadUniteGallery()))
            .WithName("GetGlobalUniteGallery");

        unite.MapGet("/gallery/{**path}", (string path, HttpContext http) =>
            {
                if (!GalleryFile().IsMatch(path) || Inside(galleryRoot, path) is not { } full || !File.Exists(full))
                    return Results.NotFound();

                http.Response.Headers.CacheControl = path.Contains('/') && !path.StartsWith("runtime/", StringComparison.Ordinal)
                    ? ImmutableCache
                    : ShortCache;
                return Results.File(full, ContentType(path));
            })
            .WithName("GetGlobalUniteGalleryFile");

        unite.MapGet("/creatures/{id}/{**path}", (string id, string path, HttpContext http) =>
            {
                if (creaturesRoot is null || !CreatureId().IsMatch(id) || !CreatureFile().IsMatch(path))
                    return Results.NotFound();
                if (Inside(creaturesRoot, Path.Combine(id, path)) is not { } full || !File.Exists(full))
                    return Results.NotFound();

                http.Response.Headers.CacheControl = ShortCache;
                return Results.File(full, ContentType(path));
            })
            .WithName("GetGlobalUniteCreatureFile");

        unite.MapGet("/brains/{sha}/{kind}", async (string sha, string kind, GlobalDataStore store, UniteBrainStore brains,
                HttpContext http, CancellationToken ct) =>
            {
                if (!PolicySha().IsMatch(sha) || kind is not ("onnx" or "sidecar"))
                    return Results.NotFound();
                if (store.FindGalleryBrain(sha) is not { } brain)
                    return Results.NotFound();

                var file = kind == "onnx" ? brain.OnnxFile : brain.SidecarFile;
                if (UniteBrainStore.BlobName(brain.Blob, file) is not { } blobName)
                    return Results.NotFound();

                var bytes = await brains.GetAsync(blobName, ct);
                if (bytes is null)
                    return Results.NotFound();
                if (kind == "onnx" && !UniteBrainStore.HashMatches(bytes, sha))
                    return Results.Problem("The stored brain does not hash to its policy hash.", statusCode: 502);

                http.Response.Headers.CacheControl = ImmutableCache;
                return Results.Bytes(bytes, kind == "onnx" ? "application/octet-stream" : "application/json");
            })
            .WithName("GetGlobalUniteBrainFile");

        // Development-only: stream a local docs/unite/behaviour_runs/<run>/policy.{onnx,json} into /global/unite/live?creature=...&run=...
        unite.MapGet("/runs/{run}/{kind}", (string run, string kind, HttpContext http) =>
            {
                if (runsRoot is null || !RunName().IsMatch(run) || kind is not ("onnx" or "sidecar"))
                    return Results.NotFound();
                var file = kind == "onnx" ? "policy.onnx" : "policy.json";
                if (Inside(runsRoot, Path.Combine(run, file)) is not { } full || !File.Exists(full))
                    return Results.NotFound();

                http.Response.Headers.CacheControl = "no-store";
                return Results.File(full, kind == "onnx" ? "application/octet-stream" : "application/json");
            })
            .WithName("GetGlobalUniteLocalRunFile");

        return app;
    }
}
