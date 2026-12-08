using FluentValidation;

namespace PoPunkouterSoftware.Shared;

// ─── Delete behaviour / Delete model / Delete ALL training and models (owner, 2026-12-08) ─────────────────────
// Published brains are never deleted here: the brain store (stpobrains) and docs/unite/brains.json are what the
// Unreal apps and PoRobotTrain load. The Unitree R1 model is never deleted (the physical robot twin).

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

    /// <summary>Files or models left in place, and why (plain words).</summary>
    public List<string> Notes { get; set; } = [];
}
