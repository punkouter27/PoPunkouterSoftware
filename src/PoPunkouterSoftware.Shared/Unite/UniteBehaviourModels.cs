using System.Text.Json;
using System.Text.Json.Serialization;
using FluentValidation;

namespace PoPunkouterSoftware.Shared;

/// <summary>
/// The owner-set lifecycle of a UNITE behaviour (docs/prd.md §4). Only the owner moves a behaviour to
/// <see cref="Complete"/>; <see cref="InProgress"/> starts when training first produces a result.
/// </summary>
public static class BehaviourStatuses
{
    public const string NotTrained = "not-trained";
    public const string InProgress = "in-progress";
    public const string Complete = "complete";

    /// <summary>In page order: done first, then what is moving, then what has not started.</summary>
    public static readonly IReadOnlyList<string> All = [Complete, InProgress, NotTrained];

    public static string Label(string? status) => status switch
    {
        Complete => "Complete",
        InProgress => "In progress",
        _ => "Not trained",
    };
}

/// <summary>What <c>GET /api/global/behaviours</c> returns: the R1 behaviour workshop list.</summary>
public sealed class UniteBehaviourListDto
{
    public List<UniteBehaviourDto> Behaviours { get; set; } = [];

    /// <summary>
    /// False when the behaviour table could not be reached: the list is then the seed from the last crawl,
    /// and nothing the owner changes can be saved until storage is back.
    /// </summary>
    public bool Saved { get; set; }

    /// <summary>When the crawl that supplied the evidence (badges, corners, brain counts) ran.</summary>
    public DateTimeOffset? Crawled { get; set; }
}

/// <summary>One behaviour: the owner's record (status, requirements, versions) joined to the crawl's evidence.</summary>
public sealed class UniteBehaviourDto
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Creature { get; set; } = "";
    public string Skill { get; set; } = "";
    public string Description { get; set; } = "";
    public int Importance { get; set; }

    /// <summary>One of <see cref="BehaviourStatuses"/>.</summary>
    public string Status { get; set; } = BehaviourStatuses.NotTrained;

    /// <summary>What the version being trained must do; frozen into each version when it is marked Complete.</summary>
    public string Requirements { get; set; } = "";

    /// <summary>
    /// Described on Step 2 but its skill is not in the trainer's catalog yet: it cannot train until Claude Code writes
    /// its reward plug-in (docs/unite/tasks/README.md).
    /// </summary>
    public bool NeedsCode { get; set; }

    /// <summary>The newest Complete version number, or null when none has been approved yet.</summary>
    public int? LatestVersion { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>UNITE's own tier for the best brain found (none, dev, release, portable, robot-ready): shown as a badge.</summary>
    public string Tier { get; set; } = "none";

    /// <summary>The best brain the crawl found for this skill, in the store or a run folder; null when none.</summary>
    public GlobalUniteSkillEvidenceDto? Best { get; set; }
    public int StoreBrains { get; set; }
    public int LocalRuns { get; set; }
}

/// <summary>
/// A behaviour id (and a skill name) is a lowercase slug such as <c>r1_walk</c>. The id is the table's partition key,
/// so this also keeps it out of the characters Table Storage forbids in a key (<c>/ \ # ?</c>).
/// </summary>
public static class BehaviourIds
{
    public const int MaxLength = 64;

    public static bool IsValid(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= MaxLength && char.IsAsciiLetterLower(id[0])
        && id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '-');
}

/// <summary>One trainable skill of <c>docs/unite/tasks/catalog.json</c>.</summary>
public sealed class UniteSkillDto
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";

    /// <summary>The contract.json <c>kind</c> values it fits: humanoid, quadruped, worm.</summary>
    public List<string> BodyTypes { get; set; } = [];
    public List<string> Words { get; set; } = [];

    /// <summary>Plug-ins only: the built-in skill whose task it extends.</summary>
    public string? Base { get; set; }

    /// <summary>Plug-ins only: <c>&lt;file&gt;.py:&lt;fn&gt;</c>, the reward Claude Code wrote for a requested behaviour.</summary>
    public string? Reward { get; set; }

    public bool IsPlugin => !string.IsNullOrEmpty(Reward);
}

public sealed class UniteSkillCatalogFile
{
    public List<UniteSkillDto> Skills { get; set; } = [];
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, ReadCommentHandling = JsonCommentHandling.Skip)]
[JsonSerializable(typeof(UniteSkillCatalogFile))]
internal sealed partial class UniteSkillCatalogJsonContext : JsonSerializerContext;

/// <summary>
/// The trainer's skills (owner, 2026-12-03): <c>docs/unite/tasks/catalog.json</c>, compiled into this assembly, is the one
/// list the trainer runs and Step 2 offers. A behaviour picks a skill that fits its model's body type, or describes a
/// new one: its skill is then not in the catalog, it <see cref="NeedsCode"/>, and Claude Code writes the reward plug-in
/// later (docs/unite/tasks/README.md). The site never generates code.
/// </summary>
public static class BehaviourSkills
{
    public const string Stand = "stand";

    private static readonly Lazy<IReadOnlyList<UniteSkillDto>> CatalogValue = new(Load);

    /// <summary>Every trainable skill, in catalog order.</summary>
    public static IReadOnlyList<UniteSkillDto> Catalog => CatalogValue.Value;

    private static IReadOnlyList<UniteSkillDto> Load()
    {
        using var stream = typeof(BehaviourSkills).Assembly.GetManifestResourceStream("UniteSkillCatalog.json")
            ?? throw new InvalidOperationException("The UNITE skill catalog (docs/unite/tasks/catalog.json) is not embedded.");
        var file = JsonSerializer.Deserialize(stream, UniteSkillCatalogJsonContext.Default.UniteSkillCatalogFile);
        return file?.Skills ?? [];
    }

    public static UniteSkillDto? Find(string? skill) =>
        string.IsNullOrEmpty(skill) ? null : Catalog.FirstOrDefault(s => s.Id == skill);

    /// <summary>True when no trainer code exists for this skill yet: a behaviour described on Step 2, waiting for Claude Code.</summary>
    public static bool NeedsCode(string? skill) => Find(skill) is null;

    /// <summary>A reward plug-in (CPU trainer only).</summary>
    public static bool IsPlugin(string? skill) => Find(skill)?.IsPlugin == true;

    /// <summary>Whether the skill suits that body type; an unknown body type (not loaded yet) is not held against it.</summary>
    public static bool Fits(string? skill, string? bodyType) =>
        Find(skill) is { } s && (string.IsNullOrEmpty(bodyType) || s.BodyTypes.Contains(bodyType, StringComparer.Ordinal));

    /// <summary>The catalog skills a model of this body type can train.</summary>
    public static IEnumerable<UniteSkillDto> For(string? bodyType) => Catalog.Where(s => Fits(s.Id, bodyType));

    /// <summary>The first skill for this body type whose words the description contains, or null (then it is new).</summary>
    public static string? Infer(string? text, string? bodyType = null)
    {
        var t = (text ?? "").ToLowerInvariant();
        return For(bodyType).FirstOrDefault(s => s.Words.Any(w => t.Contains(w, StringComparison.Ordinal)))?.Id;
    }

    public static string Label(string skill) => Find(skill)?.Label ?? skill;

    /// <summary>The skill id of a new behaviour described on Step 2: its name as a slug (the plug-in will use it).</summary>
    public static string NewSkillId(string? name) => MakeId(null, name);

    /// <summary>A behaviour id from the model and the name: <c>rigged_grandma_walk_slowly</c>.</summary>
    public static string MakeId(string? creature, string? name)
    {
        var slug = new string((name ?? "").ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray());
        while (slug.Contains("__", StringComparison.Ordinal)) slug = slug.Replace("__", "_", StringComparison.Ordinal);
        slug = slug.Trim('_');
        var id = string.IsNullOrEmpty(creature) ? slug : string.IsNullOrEmpty(slug) ? creature : $"{creature}_{slug}";
        if (id.Length == 0 || !char.IsAsciiLetterLower(id[0])) id = "b_" + id;
        return id.Length <= BehaviourIds.MaxLength ? id : id[..BehaviourIds.MaxLength].TrimEnd('_');
    }
}

/// <summary>
/// The add / edit form's body (<c>POST /api/global/behaviours</c>, <c>PUT /api/global/behaviours/{id}</c>).
/// The creature is taken only when the behaviour is created (empty = the Unitree R1) and never changes.
/// </summary>
public sealed class UniteBehaviourEditRequest
{
    public string Id { get; set; } = "";

    /// <summary>
    /// The UNITE creature (model) it trains, set once when it is created; empty means the Unitree R1
    /// (<c>unitree_r1_a5</c>). It cannot change afterwards.
    /// </summary>
    public string Creature { get; set; } = "";

    /// <summary>The trainer's <c>--skill</c> name; changeable only while nothing has been trained.</summary>
    public string Skill { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public int Importance { get; set; } = 5;

    /// <summary>What this version must do. Frozen into the version when it is marked Complete.</summary>
    public string Requirements { get; set; } = "";
}

/// <summary>The same rules in the form (inline messages) and the endpoint (400), so the two cannot drift.</summary>
public sealed class UniteBehaviourEditRequestValidator : AbstractValidator<UniteBehaviourEditRequest>
{
    public const int MaxTitle = 80;
    public const int MaxDescription = 1000;
    public const int MaxRequirements = 2000;

    public UniteBehaviourEditRequestValidator()
    {
        RuleFor(x => x.Id)
            .Must(BehaviourIds.IsValid)
            .WithMessage($"Use a short lowercase id like r1_walk: letters, digits, _ or -, starting with a letter, at most {BehaviourIds.MaxLength}.");
        RuleFor(x => x.Creature)
            .Must(c => string.IsNullOrEmpty(c) || BehaviourIds.IsValid(c))
            .WithMessage("Pick a UNITE model.");
        RuleFor(x => x.Skill)
            .Must(BehaviourIds.IsValid)
            .WithMessage("Use the trainer's skill name, lowercase, e.g. walk or hold_centre.");
        RuleFor(x => x.Title)
            .Must(t => !string.IsNullOrWhiteSpace(t)).WithMessage("Give it a title.")
            .MaximumLength(MaxTitle).WithMessage($"Keep the title to {MaxTitle} characters.");
        RuleFor(x => x.Importance)
            .InclusiveBetween(1, 10).WithMessage("Importance is 1 to 10.");
        RuleFor(x => x.Description)
            .MaximumLength(MaxDescription).WithMessage($"Keep the description to {MaxDescription} characters.");
        RuleFor(x => x.Requirements)
            .Must(r => !string.IsNullOrWhiteSpace(r)).WithMessage("Say what this behaviour must do: it is what you judge it against.")
            .MaximumLength(MaxRequirements).WithMessage($"Keep the requirements to {MaxRequirements} characters.");
    }
}
