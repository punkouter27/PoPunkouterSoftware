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
///   the rigged skinned mesh <c>skin.glb</c> (UNITE R47) of a creature, read from <c>unite/creatures</c>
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

    [GeneratedRegex("^[0-9a-f]{64}$")]
    internal static partial Regex PolicySha();

    [GeneratedRegex(@"^(?:[a-z0-9_]{1,64}\.(?:mesh\.)?(?:gif|webp)|runtime/[a-z0-9_]{1,64}\.gen\.js|[a-z0-9_]{1,64}/[0-9a-f]{16}\.(?:gif|webp|ref\.json))$")]
    internal static partial Regex GalleryFile();

    [GeneratedRegex(@"^(?:scene\.xml|creature\.xml|contract\.json|skin\.glb|meshes/[A-Za-z0-9_.-]{1,128}\.(?:obj|stl|STL|png))$")]
    internal static partial Regex CreatureFile();

    /// <summary>The model a gallery file belongs to: <c>&lt;id&gt;.gif</c>, <c>&lt;id&gt;.mesh.gif</c>,
    /// <c>runtime/&lt;id&gt;.gen.js</c> or <c>&lt;id&gt;/&lt;sha16&gt;.gif</c> (paths already matched by <see cref="GalleryFile"/>).</summary>
    internal static string GalleryCreatureId(string path) =>
        path.StartsWith("runtime/", StringComparison.Ordinal) ? path["runtime/".Length..^".gen.js".Length]
        : path.Contains('/') ? path[..path.IndexOf('/')]
        : path[..path.IndexOf('.')];

    internal static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".gif" => "image/gif",
        ".webp" => "image/webp",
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

    internal static WebApplication MapGlobalUniteGalleryEndpoints(this WebApplication app)
    {
        var galleryRoot = Path.Combine(app.Environment.ContentRootPath, "App_Data", "global", "unite_gallery");
        var creaturesRoot = UnitePaths.CreaturesRoot(app.Environment.ContentRootPath);
        var unite = app.MapGroup("/api/global/unite").WithTags("Global").RequireAuthorization();

        unite.MapGet("/gallery", (GlobalDataStore store) => Results.Ok(store.LoadUniteGallery()))
            .WithName("GetGlobalUniteGallery");

        unite.MapGet("/gallery/{**path}", async (string path, HttpContext http, UniteCloudCreatures cloud,
                UniteBehaviourStore store, LocalTrainingService local, CancellationToken ct) =>
            {
                if (!GalleryFile().IsMatch(path))
                    return Results.NotFound();
                http.Response.Headers.CacheControl = path.Contains('/') && !path.StartsWith("runtime/", StringComparison.Ordinal)
                    ? ImmutableCache
                    : ShortCache;
                var cid = GalleryCreatureId(path);
                if (!path.StartsWith("runtime/", StringComparison.Ordinal)
                    && await PreferCloudVisualOverlayAsync(cid, local.RepoRoot, store, ct)
                    && await cloud.GetOverlayFileAsync(cid, "gallery", path, ct) is { } cloudGalleryBytes)
                {
                    return Results.Bytes(cloudGalleryBytes, ContentType(path));
                }
                if (Inside(galleryRoot, path) is { } full && File.Exists(full))
                    return Results.File(full, ContentType(path));

                // A model made on the Azure site keeps its turntable and runtime in the blob store.
                return await cloud.GetFileAsync(cid, "gallery", path, ct) is { } bytes
                    ? Results.Bytes(bytes, ContentType(path))
                    : Results.NotFound();
            })
            .WithName("GetGlobalUniteGalleryFile");

        unite.MapGet("/creatures/{id}/{**path}", async (string id, string path, HttpContext http, UniteCloudCreatures cloud,
                UniteBehaviourStore store, LocalTrainingService local, CancellationToken ct) =>
            {
                if (!CreatureId().IsMatch(id) || !CreatureFile().IsMatch(path))
                    return Results.NotFound();
                http.Response.Headers.CacheControl = ShortCache;
                if (IsVisualOverlayPath(path)
                    && await PreferCloudVisualOverlayAsync(id, local.RepoRoot, store, ct)
                    && await cloud.GetOverlayFileAsync(id, "files", path, ct) is { } cloudVisualBytes)
                {
                    return Results.Bytes(cloudVisualBytes, ContentType(path));
                }
                if (creaturesRoot is not null && Inside(creaturesRoot, Path.Combine(id, path)) is { } full && File.Exists(full))
                    return Results.File(full, ContentType(path));

                // A model made on the Azure site: its package is in the blob store, not the deployed repo copy.
                return await cloud.GetFileAsync(id, "files", path, ct) is { } bytes
                    ? Results.Bytes(bytes, ContentType(path))
                    : Results.NotFound();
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

        return app;
    }

    private static bool IsVisualOverlayPath(string path) =>
        path is "skin.glb" or "source.blend" or "skin_meta.json" or "mesh_spec.json";

    private static async Task<bool> PreferCloudVisualOverlayAsync(string id, string? repoRoot, UniteBehaviourStore store, CancellationToken ct)
    {
        if (string.Equals(id, PoPunkouterSoftware.Shared.UniteCreatures.R1, StringComparison.Ordinal))
            return false;
        var overlay = await store.GetMeshOverlayAsync(id, ct);
        if (overlay is not { DetailLevel: > 0 })
            return false;
        if (string.IsNullOrWhiteSpace(repoRoot))
            return true;
        return overlay.DetailLevel >= UniteInventoryService.ReadSkinDetailLevel(repoRoot, id);
    }
}
