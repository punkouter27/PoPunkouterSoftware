using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Rate limiting policies:
/// - <see cref="AiRewrite"/> and <see cref="SignIns"/> keep global ceilings so IP rotation cannot bypass Azure cost caps.
/// - <see cref="Visits"/> and <see cref="PublicRead"/> are partitioned per client IP so one caller cannot lock out others.
/// </summary>
internal static class RateLimits
{
    public const string SignIns = "signins";
    public const string AiRewrite = "ai-rewrite";
    /// <summary>POST /api/visit writes one App Insights record per call — billed ingestion.</summary>
    public const string Visits = "visits";
    /// <summary>Per-IP ceiling for public anonymous read endpoints (/api/diag, /api/portfolio).</summary>
    public const string PublicRead = "public-read";

    internal static IServiceCollection AddAppRateLimits(this IServiceCollection services, IConfiguration config) =>
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = (ctx, _) =>
            {
                if (ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                    ctx.HttpContext.Response.Headers.RetryAfter =
                        ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                return ValueTask.CompletedTask;
            };

            o.AddFixedWindowLimiter(SignIns, w =>
            {
                w.PermitLimit = config.GetValue("RateLimits:SignInsPerMinute", 30);
                w.Window = TimeSpan.FromMinutes(1);
                w.QueueLimit = 0;
            });
            o.AddPolicy(Visits, ctx => RateLimitPartition.GetFixedWindowLimiter(
                ClientIpKey(ctx),
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = config.GetValue("RateLimits:VisitsPerMinute", 60),
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                }));
            o.AddPolicy(PublicRead, ctx => RateLimitPartition.GetFixedWindowLimiter(
                ClientIpKey(ctx),
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = config.GetValue("RateLimits:PublicReadPerMinute", 120),
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                }));
            o.AddFixedWindowLimiter(AiRewrite, w =>
            {
                w.PermitLimit = config.GetValue("RateLimits:AiRewritesPerHour", 20);
                w.Window = TimeSpan.FromHours(1);
                w.QueueLimit = 0;
            });
        });

    private static string ClientIpKey(HttpContext ctx) =>
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}
