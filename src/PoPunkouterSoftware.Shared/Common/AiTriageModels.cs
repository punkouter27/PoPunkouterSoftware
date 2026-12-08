using System.Text.Json.Serialization;
using FluentValidation;

namespace PoPunkouterSoftware.Shared;

/// <summary>
/// Request body for the ad-hoc <c>POST /api/diag/ai</c> rewrite endpoint.
/// </summary>
public sealed record AiTriageAdHocRequest(
    [property: JsonPropertyName("attentionItems")] IReadOnlyList<string> AttentionItems);

/// <summary>
/// Response payload from <c>POST /api/diag/ai</c>.
/// </summary>
public sealed record AiTriageAdHocResponse(
    [property: JsonPropertyName("available")] bool Available,
    [property: JsonPropertyName("summary")] string? Summary);

/// <summary>
/// Rules for the ad-hoc <c>POST /api/diag/ai</c> rewrite. The same validator runs in the WASM
/// client (before the request leaves, so the error shows inline beside the Rewrite button) and
/// on the endpoint (which answers <c>Results.ValidationProblem</c>). The ceilings are a cost
/// guard as much as a shape check: the endpoint is anonymous and every accepted call is a paid
/// completion, so an oversized list would buy an oversized prompt.
/// </summary>
public sealed class AiTriageAdHocRequestValidator : AbstractValidator<AiTriageAdHocRequest>
{
    public const int MaxItems = 50;
    public const int MaxItemLength = 500;

    public AiTriageAdHocRequestValidator()
    {
        RuleFor(x => x.AttentionItems)
            .NotNull()
            .WithMessage("There is no attention list to rewrite yet.")
            .Must(items => items is null || items.Count <= MaxItems)
            .WithMessage($"Too many attention items to rewrite (at most {MaxItems}).");
        RuleForEach(x => x.AttentionItems)
            .NotEmpty()
            .WithMessage("An attention item is blank.")
            .MaximumLength(MaxItemLength)
            .WithMessage($"An attention item is longer than {MaxItemLength} characters.");
    }
}
