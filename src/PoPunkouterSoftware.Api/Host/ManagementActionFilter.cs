namespace PoPunkouterSoftware.Api;

/// <summary>Management actions require a session, the feature flag, and a same-origin request header.</summary>
internal sealed class ManagementActionFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!IsEnabled(http.RequestServices.GetRequiredService<IConfiguration>(),
                http.RequestServices.GetRequiredService<IWebHostEnvironment>()))
            return Results.Problem(detail: "Management actions are disabled in this environment.", statusCode: 403);

        // Cross-site forms cannot send this header; the host does not enable CORS.
        var origin = http.Request.Headers.Origin.ToString();
        if (http.Request.Headers["X-Management-Request"] != "1"
            || (!string.IsNullOrEmpty(origin) && origin != $"{http.Request.Scheme}://{http.Request.Host}"))
            return Results.Problem(detail: "A same-origin management request is required.", statusCode: 403);

        return await next(context);
    }

    /// <summary><c>FeatureFlags:EnableManagementActions</c>, on by default locally (also what /api/config reports).</summary>
    public static bool IsEnabled(IConfiguration config, IHostEnvironment env) =>
        config.GetValue("FeatureFlags:EnableManagementActions", env.IsLocal());
}

/// <summary>
/// A write that needs only the same-origin header (not the management feature flag): the behaviour workshop's add,
/// edit, train and stop. Cross-site forms cannot send the header, which matters most on localhost, where no
/// sign-in is required.
/// </summary>
internal sealed class SameOriginWriteFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var origin = http.Request.Headers.Origin.ToString();
        if (http.Request.Headers["X-Management-Request"] != "1"
            || (!string.IsNullOrEmpty(origin) && origin != $"{http.Request.Scheme}://{http.Request.Host}"))
            return Results.Problem(detail: "A same-origin request is required.", statusCode: 403);

        return await next(context);
    }
}

internal static class ManagementActionFilterExtensions
{
    public static RouteHandlerBuilder RequireManagementActions(this RouteHandlerBuilder builder) =>
        builder.RequireAuthorization().AddEndpointFilter<ManagementActionFilter>();

    public static RouteHandlerBuilder RequireSameOrigin(this RouteHandlerBuilder builder) =>
        builder.AddEndpointFilter<SameOriginWriteFilter>();
}
