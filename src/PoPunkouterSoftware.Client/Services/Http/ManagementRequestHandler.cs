namespace PoPunkouterSoftware.Client;

/// <summary>
/// Adds <c>X-Management-Request: 1</c> to POSTs under <c>/api/diag/</c>, the header the server's
/// management-action filter requires (Api/Host/ManagementActionFilter.cs). Until 2026-11-28 this
/// was DevFakeUserHandler and also sent a developer persona's <c>X-Fake-User</c>; nothing set the
/// persona after the header dropdown went, so that half was removed. E2E runs send the fake-user
/// header from Playwright instead.
/// </summary>
internal sealed class ManagementRequestHandler : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if ((request.Method == HttpMethod.Post || request.Method == HttpMethod.Put)
            && request.RequestUri?.AbsolutePath is { } path
            && (path.StartsWith("/api/diag/", StringComparison.Ordinal)
                || path.StartsWith("/api/global/train/", StringComparison.Ordinal)
                || path.StartsWith("/api/global/behaviours", StringComparison.Ordinal)
                || path.StartsWith("/api/global/models/", StringComparison.Ordinal)
                || path.StartsWith("/api/global/brains/", StringComparison.Ordinal)
                || path == "/api/global/recheck"))
            request.Headers.TryAddWithoutValidation("X-Management-Request", "1");

        return base.SendAsync(request, cancellationToken);
    }
}
