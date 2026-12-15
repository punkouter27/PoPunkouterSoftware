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
        // DELETE too (2026-12-08): the server's same-origin filter guards Delete behaviour and Delete model as well,
        // and without the header the browser's Remove button always got a 403.
        if ((request.Method == HttpMethod.Post || request.Method == HttpMethod.Put || request.Method == HttpMethod.Delete)
            && request.RequestUri?.AbsolutePath is { } path
            && (path.StartsWith("/api/diag/", StringComparison.Ordinal)
                || path.StartsWith("/api/global/train/", StringComparison.Ordinal)
                || path.StartsWith("/api/global/behaviours", StringComparison.Ordinal)
                || path.StartsWith("/api/global/factory/", StringComparison.Ordinal)
                || path.StartsWith("/api/global/models/", StringComparison.Ordinal)
                || path.StartsWith("/api/global/brains/", StringComparison.Ordinal)
                // THE PLAYGROUND (2026-12-10): Sync, Export to Playground and Remove are same-origin writes too; without
                // the header the browser got a 403 on all three.
                || path.StartsWith("/api/global/playground/", StringComparison.Ordinal)
                || path == "/api/global/wipe-all"))
            request.Headers.TryAddWithoutValidation("X-Management-Request", "1");

        return base.SendAsync(request, cancellationToken);
    }
}
