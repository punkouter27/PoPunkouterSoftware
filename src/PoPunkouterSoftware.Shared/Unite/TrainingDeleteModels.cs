using FluentValidation;

namespace PoPunkouterSoftware.Shared;

// ─── Delete behaviour / Delete model / Delete ALL training and models (owner, 2026-12-08) ─────────────────────
// Only models and published brains deployed to sibling UNITE apps (the Unreal apps and PoRobotTrain) are kept;
// every other model, published brain, behaviour and training run is deleted.

/// <summary>Body of <c>POST /api/global/wipe-all</c>: the owner types the phrase, so one stray click deletes nothing.</summary>
public sealed class WipeAllRequest
{
    /// <summary>The exact phrase that confirms the wipe.</summary>
    public const string Phrase = "DELETE ALL";

    public string Confirm { get; set; } = "";
}

public sealed class WipeAllRequestValidator : AbstractValidator<WipeAllRequest>
{
    public WipeAllRequestValidator()
    {
        RuleFor(x => x.Confirm).Equal(WipeAllRequest.Phrase)
            .WithMessage($"Type {WipeAllRequest.Phrase} to confirm. Nothing was deleted.");
    }
}

/// <summary>What a delete removed, and what it had to leave behind (never a reason to fail: shown to the owner).</summary>
public sealed class TrainingDeleteResultDto
{
    /// <summary>Titles of the behaviours deleted (with their runs, candidates and versions).</summary>
    public List<string> Behaviours { get; set; } = [];

    /// <summary>How many training runs had their files deleted (laptop folders, cloud bucket folders).</summary>
    public int Runs { get; set; }

    /// <summary>Ids of the models deleted.</summary>
    public List<string> Models { get; set; } = [];

    /// <summary>Names of the non-deployed published brains removed from the brain store.</summary>
    public List<string> Brains { get; set; } = [];

    /// <summary>Files, models or deployed brains left in place, and why (plain words).</summary>
    public List<string> Notes { get; set; } = [];
}
