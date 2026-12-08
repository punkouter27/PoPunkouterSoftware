using System.Text.Json.Serialization;

namespace PoPunkouterSoftware.Shared;

/// <summary>
/// Environment/config carrier returned by <c>/api/config</c>.
/// </summary>
public sealed record ConfigResponse(
    [property: JsonPropertyName("apiBase")] string ApiBase,
    [property: JsonPropertyName("isMockMode")] bool IsMockMode,
    [property: JsonPropertyName("managementActionsEnabled")] bool ManagementActionsEnabled);

/// <summary>
/// Minimal RFC 7807 ProblemDetails shape used to surface structured error messages.
/// </summary>
public sealed record ProblemResponse(
    [property: JsonPropertyName("detail")] string? Detail,
    [property: JsonPropertyName("title")] string? Title = null,
    [property: JsonPropertyName("status")] int? Status = null);
