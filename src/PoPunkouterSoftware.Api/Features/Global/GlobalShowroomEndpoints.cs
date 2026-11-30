using System.Text.RegularExpressions;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// The showroom's small pictures: WebP copies written by <c>scripts/global/showroom_thumbs.py</c> under
/// <c>App_Data/global/showroom</c>. The names are content hashes, so a file never changes under its name
/// and the browser may keep it for a year; the wall loads ~135 KB instead of ~77 MB of originals.
/// </summary>
internal static partial class GlobalShowroomEndpoints
{
    internal const string ImmutableCache = "private, max-age=31536000, immutable";

    [GeneratedRegex("^[0-9a-f]{16}-[ht]\\.webp$")]
    internal static partial Regex PictureName();

    internal static WebApplication MapGlobalShowroomEndpoints(this WebApplication app)
    {
        var folder = Path.Combine(app.Environment.ContentRootPath, "App_Data", "global", "showroom");

        app.MapGet("/api/global/showroom/{name}", (string name, HttpContext http) =>
            {
                if (!PictureName().IsMatch(name))
                    return Results.NotFound();

                var path = Path.Combine(folder, name);
                if (!File.Exists(path))
                    return Results.NotFound();

                http.Response.Headers.CacheControl = ImmutableCache;
                return Results.File(path, "image/webp");
            })
            .WithTags("Global")
            .WithName("GetGlobalShowroomPicture")
            .RequireAuthorization();

        return app;
    }
}
