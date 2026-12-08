namespace PoPunkouterSoftware.Api;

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
