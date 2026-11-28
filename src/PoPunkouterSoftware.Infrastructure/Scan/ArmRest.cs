using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// One GET against Azure Resource Manager's REST API (<c>https://management.azure.com</c>) with the scan's
/// bearer token. The scan reads a dozen resource shapes the ArmClient SDK does not model (Advisor, plan SKUs,
/// AI deployments, storage security flags, Resource Health, the activity log), and until 2026-11-28 each call
/// site wrote out the same request/authorise/send/parse block. Pass the <c>azure-arm</c> HttpClient, which
/// carries the retry pipeline (Host/HttpClients.cs).
/// </summary>
public static class ArmRest
{
    public const string BaseUrl = "https://management.azure.com";

    /// <param name="pathOrUrl">A resource path with its query (<c>/subscriptions/…?api-version=…</c>), or a full
    /// URL (an Advisor <c>nextLink</c>).</param>
    /// <returns>The status and, on 2xx, the parsed body. Dispose it to release the document.</returns>
    public static async Task<ArmResponse> GetAsync(HttpClient client, string token, string pathOrUrl, CancellationToken ct)
    {
        var url = pathOrUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? pathOrUrl : BaseUrl + pathOrUrl;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            return new ArmResponse(response.StatusCode, null);

        await using var body = await response.Content.ReadAsStreamAsync(ct);
        return new ArmResponse(response.StatusCode, await JsonDocument.ParseAsync(body, cancellationToken: ct));
    }
}

/// <summary>An ARM GET result: <see cref="Body"/> is null unless the status was 2xx.</summary>
public sealed record ArmResponse(HttpStatusCode Status, JsonDocument? Body) : IDisposable
{
    /// <summary>The parsed root, or default (<see cref="JsonValueKind.Undefined"/>) when there is no body.</summary>
    public JsonElement Root => Body?.RootElement ?? default;

    public bool Ok => Body is not null;

    public void Dispose() => Body?.Dispose();
}
