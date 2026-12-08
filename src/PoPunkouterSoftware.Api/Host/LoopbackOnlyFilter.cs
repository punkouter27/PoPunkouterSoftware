namespace PoPunkouterSoftware.Api;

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
