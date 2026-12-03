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

        if (!IsSameOriginRequest(http.Request))
            return Results.Problem(detail: "A same-origin management request is required.", statusCode: 403);

        return await next(context);
    }

    /// <summary>Shared CSRF/same-origin guard: cross-site forms cannot set <c>X-Management-Request: 1</c>.</summary>
    internal static bool IsSameOriginRequest(HttpRequest request)
    {
        if (request.Headers["X-Management-Request"] != "1")
            return false;

        var origin = request.Headers.Origin.ToString();
        return string.IsNullOrEmpty(origin)
            || string.Equals(origin, $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase);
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
        if (!ManagementActionFilter.IsSameOriginRequest(context.HttpContext.Request))
            return Results.Problem(detail: "A same-origin request is required.", statusCode: 403);

        return await next(context);
    }
}

/// <summary>
/// Only this PC may call: the app in Development reached on a loopback address from a loopback address, with no proxy
/// headers (the same test as the localhost sign-in exemption), or a test host. Anyone else gets 404, so the deployed
/// site does not even show the route. For the command-line training starters (unite_pipeline.py, gcp_queue.py).
/// </summary>
internal sealed class LoopbackOnlyFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var env = http.RequestServices.GetRequiredService<IWebHostEnvironment>();
        if (!env.IsTestRun() && !FakeAuthHandler.CanUseLocalFleet(http, env))
            return Results.NotFound();

        return await next(context);
    }
}

internal static class ManagementActionFilterExtensions
{
    public static RouteHandlerBuilder RequireLoopback(this RouteHandlerBuilder builder) =>
        builder.AddEndpointFilter<LoopbackOnlyFilter>();

    public static RouteHandlerBuilder RequireManagementActions(this RouteHandlerBuilder builder) =>
        builder.RequireAuthorization().AddEndpointFilter<ManagementActionFilter>();

    public static RouteHandlerBuilder RequireSameOrigin(this RouteHandlerBuilder builder) =>
        builder.AddEndpointFilter<SameOriginWriteFilter>();
}
