using FluentValidation;

namespace PoPunkouterSoftware.Shared;

/// <summary>
/// Validated sign-in roster search query model.
/// </summary>
public sealed class SignInSearchFilter
{
    public string Query { get; set; } = string.Empty;
}

/// <summary>
/// Validates roster filter strings in both WASM UI and shared verification.
/// </summary>
public sealed class SignInSearchFilterValidator : AbstractValidator<SignInSearchFilter>
{
    public SignInSearchFilterValidator()
    {
        RuleFor(x => x.Query)
            .MaximumLength(64)
            .WithMessage("Filter must be 64 characters or fewer.")
            .Must(q => q is null || (!q.Contains('<') && !q.Contains('>')))
            .WithMessage("Filter cannot contain '<' or '>' characters.");
    }
}
