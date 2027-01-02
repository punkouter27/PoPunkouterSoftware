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

    /// <summary>Every trainable skill right now: the built-in catalog plus any AI-generated skills in storage.</summary>
    public List<UniteSkillDto> Skills { get; set; } = [];

    /// <summary>True when this host has Azure AI configured to generate new skill reward plug-ins on demand.</summary>
    public bool CanGenerateSkills { get; set; }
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

    /// <summary>Optional minimum training hours floor (0.25–12 h) used to scale planned iterations and queue estimates.</summary>
    public double? MinTrainingHours { get; set; }

    /// <summary>
    /// Optional explicit parent skill override for warm-start inheritance: null/empty = auto, <c>"none"</c> = train from scratch,
    /// or a skill id such as <c>"stand"</c> or <c>"walk"</c>.
    /// </summary>
    public string? ParentSkill { get; set; }

    /// <summary>
    /// When true and <see cref="MinTrainingHours"/> scales iterations beyond the standard base schedule (on non-posture skills),
    /// the extra time runs adaptive push &amp; shove hardening after the base curriculum finishes.
    /// </summary>
    public bool HardenExtraTime { get; set; }

    /// <summary>When true, enables SuperMimic differentiable world-model RL (<c>--algo supermimic</c>).</summary>
    public bool UseSuperMimic { get; set; }

    /// <summary>When true, injects rank-8 LoRA PEFT adapters during training (<c>--peft-rank 8</c>; merged before ONNX export).</summary>
    public bool UseLoRaPeft { get; set; }

    /// <summary>When true, enables AMP style reward discrimination (<c>--amp-motions auto</c>).</summary>
    public bool UseAmpStyle { get; set; }

    /// <summary>
    /// True once the owner clicks Start (or the factory/batch creates it). Manually added behaviours stay false
    /// until Start is clicked so they never jump onto the priority queue automatically.
    /// </summary>
    public bool Queued { get; set; } = true;

    /// <summary>
    /// Described on Step 2 with a skill that does not exist in the catalog or generated skill store yet.
    /// </summary>
    public bool NeedsCode { get; set; }

    /// <summary>True when this behaviour's skill was generated in-site by the LLM skill builder.</summary>
    public bool IsGeneratedSkill { get; set; }

    /// <summary>True when the generated skill passed a local MuJoCo smoke check.</summary>
    public bool SkillVerified { get; set; }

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

/// <summary>Optional command-range overrides for a plug-in skill.</summary>
public sealed class UniteSkillCommandDto
{
    public double[]? Vx { get; set; }
    public double[]? Vy { get; set; }
    public double[]? Wz { get; set; }
    public double? StillProb { get; set; }
}

/// <summary>One trainable skill (from <c>unite/skills/catalog.json</c> or generated in-site by the LLM).</summary>
public sealed class UniteSkillDto
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";

    /// <summary>The contract.json <c>kind</c> values it fits: always humanoid (the Unitree R1).</summary>
    public List<string> BodyTypes { get; set; } = [];
    public List<string> Words { get; set; } = [];

    /// <summary>Plug-ins only: the built-in skill whose task it extends.</summary>
    public string? Base { get; set; }

    /// <summary>Plug-ins only: optional command-range overrides.</summary>
    public UniteSkillCommandDto? Command { get; set; }

    /// <summary>Plug-ins only: <c>&lt;file&gt;.py:&lt;fn&gt;</c>, the reward plug-in.</summary>
    public string? Reward { get; set; }

    /// <summary>True when generated on demand by the site's LLM and stored in <c>UniteBehaviours</c>.</summary>
    public bool Generated { get; set; }

    /// <summary>True when the generated plug-in passed a MuJoCo smoke test on the PC.</summary>
    public bool SmokeVerified { get; set; }

    /// <summary>SHA-256 of the generated Python reward code, when <see cref="Generated"/> is true.</summary>
    public string? CodeSha256 { get; set; }

    /// <summary>True when this plug-in defines a vectorized <c>reward_torch(state)</c> function for Warp GPU training.</summary>
    public bool SupportsGpu { get; set; }

    public bool IsPlugin => !string.IsNullOrEmpty(Reward) || Generated;
}

/// <summary>Full details of an AI-generated skill stored in <c>UniteBehaviours</c>, shown on Steps 2 and 3.</summary>
public sealed class GeneratedSkillSummaryDto
{
    public string SkillId { get; set; } = "";
    public string Label { get; set; } = "";
    public string Base { get; set; } = BehaviourSkills.Stand;
    public List<string> BodyTypes { get; set; } = [];
    public List<string> Words { get; set; } = [];
    public UniteSkillCommandDto? Command { get; set; }
    public string Code { get; set; } = "";
    public string CodeSha256 { get; set; } = "";
    public string Model { get; set; } = "";
    public bool SmokeVerified { get; set; }
    public List<string> SmokeTerms { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Body of <c>POST /api/global/behaviours/{id}/generate-skill</c>.</summary>
public sealed class GenerateSkillRequest
{
    /// <summary>Optional tuning notes when regenerating an existing AI-generated skill.</summary>
    public string? Feedback { get; set; }

    /// <summary>Optional live rollout diagnostics (peak torque, jitter, failed corners, fall time) from Step 5.</summary>
    public string? TelemetrySummary { get; set; }

    /// <summary>Optional compact JPEG data URL captured from the Step 5 3D canvas for multimodal rollout critique.</summary>
    public string? KeyframeDataUrl { get; set; }
}

/// <summary>Body of <c>PUT /api/global/behaviours/{id}/skill-code</c>.</summary>
public sealed class UpdateSkillCodeRequest
{
    public string Code { get; set; } = "";
}

/// <summary>Response of <c>POST /api/global/behaviours/{id}/generate-skill</c>.</summary>
public sealed class GenerateSkillResponse
{
    public bool Ok { get; set; }
    public string? Message { get; set; }
    public GeneratedSkillSummaryDto? Skill { get; set; }
    public UniteBehaviourDto? Behaviour { get; set; }
}

public sealed class UniteSkillCatalogFile
{
    public List<UniteSkillDto> Skills { get; set; } = [];
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, ReadCommentHandling = JsonCommentHandling.Skip)]
[JsonSerializable(typeof(UniteSkillCatalogFile))]
internal sealed partial class UniteSkillCatalogJsonContext : JsonSerializerContext;

/// <summary>
/// The trainer's skills: <c>unite/skills/catalog.json</c> (compiled into this assembly) merged with any
/// AI-generated skills stored at runtime in <c>UniteBehaviours</c>. A behaviour added on the site describes
/// a new skill that the site's LLM generates and validates into a trainable reward plug-in.
/// </summary>
public static class BehaviourSkills
{
    public const string Stand = "stand";

    /// <summary>Built-in standing base skills that a plug-in reward may extend.</summary>
    public static readonly IReadOnlyList<string> StandingBases = ["stand", "walk", "footwork", "hold_centre"];

    private static readonly Lazy<IReadOnlyList<UniteSkillDto>> CatalogValue = new(Load);

    /// <summary>Built-in trainable skills, in catalog order.</summary>
    public static IReadOnlyList<UniteSkillDto> Catalog => CatalogValue.Value;

    /// <summary>Built-in catalog merged with optional runtime/AI-generated skills (built-ins win on id collision).</summary>
    public static IReadOnlyList<UniteSkillDto> All(IEnumerable<UniteSkillDto>? extra = null)
    {
        if (extra is null)
            return Catalog;
        var seen = new HashSet<string>(Catalog.Select(s => s.Id), StringComparer.Ordinal);
        var merged = new List<UniteSkillDto>(Catalog);
        foreach (var s in extra)
        {
            if (BehaviourIds.IsValid(s.Id) && seen.Add(s.Id))
                merged.Add(s);
        }
        return merged;
    }

    private static IReadOnlyList<UniteSkillDto> Load()
    {
        using var stream = typeof(BehaviourSkills).Assembly.GetManifestResourceStream("UniteSkillCatalog.json")
            ?? throw new InvalidOperationException("The UNITE skill catalog (unite/skills/catalog.json) is not embedded.");
        var file = JsonSerializer.Deserialize(stream, UniteSkillCatalogJsonContext.Default.UniteSkillCatalogFile);
        return file?.Skills ?? [];
    }

    public static UniteSkillDto? Find(string? skill, IEnumerable<UniteSkillDto>? extra = null) =>
        string.IsNullOrEmpty(skill) ? null : All(extra).FirstOrDefault(s => s.Id == skill);

    /// <summary>True when no built-in or generated trainer code exists for this skill yet.</summary>
    public static bool NeedsCode(string? skill, IEnumerable<UniteSkillDto>? extra = null) => Find(skill, extra) is null;

    /// <summary>A reward plug-in (CPU trainer only).</summary>
    public static bool IsPlugin(string? skill, IEnumerable<UniteSkillDto>? extra = null) => Find(skill, extra)?.IsPlugin == true;

    /// <summary>Whether the skill suits that body type; an unknown body type (not loaded yet) is not held against it.</summary>
    public static bool Fits(string? skill, string? bodyType, IEnumerable<UniteSkillDto>? extra = null) =>
        Find(skill, extra) is { } s && (string.IsNullOrEmpty(bodyType) || s.BodyTypes.Contains(bodyType, StringComparer.Ordinal));

    public static string Label(string skill, IEnumerable<UniteSkillDto>? extra = null) => Find(skill, extra)?.Label ?? skill;

    /// <summary>
    /// Matches a behaviour title (e.g. "Walk", "Walk slowly", "Stand up") against built-in catalog skills that fit
    /// <paramref name="bodyType"/>, using exact id/label matches first and then longest catalog <c>words</c> phrase match.
    /// </summary>
    public static UniteSkillDto? MatchBuiltIn(string? title, string? bodyType = null)
    {
        if (string.IsNullOrWhiteSpace(title))
            return null;
        var clean = title.Trim().ToLowerInvariant();
        var slug = MakeId(null, clean);
        var fitting = Catalog
            .Where(s => string.IsNullOrEmpty(bodyType) || s.BodyTypes.Contains(bodyType, StringComparer.OrdinalIgnoreCase))
            .ToList();

        // 1. Exact id or label match
        var exact = fitting.FirstOrDefault(s =>
            string.Equals(s.Id, slug, StringComparison.OrdinalIgnoreCase)
            || string.Equals(s.Label, clean, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return exact;

        // 2. Longest keyword/phrase match from catalog.json `words` (so "walk slowly" beats "walk")
        UniteSkillDto? best = null;
        var bestLen = 0;
        foreach (var s in fitting)
        {
            foreach (var word in s.Words)
            {
                if (string.IsNullOrWhiteSpace(word))
                    continue;
                var w = word.Trim().ToLowerInvariant();
                if (w.Length > bestLen && clean.Contains(w, StringComparison.Ordinal))
                {
                    best = s;
                    bestLen = w.Length;
                }
            }
        }
        return best;
    }

    /// <summary>Default built-in starter locomotion/posture skill id for a creature body type.</summary>
    public static string DefaultBuiltInForBodyType(string? bodyType) =>
        string.Equals(bodyType, "worm", StringComparison.OrdinalIgnoreCase) ? "crawl_patrol" : "walk";

    /// <summary>
    /// The skill id of a new behaviour: its name as a slug (the plug-in will use it). A name an existing skill already
    /// has ("Stand") gets the model in front, then a number, so a new behaviour never trains with someone else's rules.
    /// </summary>
    public static string NewSkillId(string? name, string? creature = null, IReadOnlyCollection<UniteSkillDto>? extra = null)
    {
        var id = MakeId(null, name);
        if (NeedsCode(id, extra))
            return id;
        var ownName = MakeId(creature, name);
        id = ownName;
        for (var n = 2; !NeedsCode(id, extra); n++)
        {
            var suffix = $"_{n}";
            id = ownName[..Math.Min(ownName.Length, BehaviourIds.MaxLength - suffix.Length)] + suffix;
        }
        return id;
    }

    /// <summary>A behaviour id from the model and the name: <c>unitree_r1_a5_walk_slowly</c>.</summary>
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

    /// <summary>Optional minimum training hours floor (0.25–12 h) used to scale planned iterations and queue estimates.</summary>
    public double? MinTrainingHours { get; set; }

    /// <summary>
    /// Optional explicit parent skill override: null/empty = auto-resolve inheritance chain, <c>"none"</c> = train from scratch,
    /// or a skill id such as <c>"stand"</c> or <c>"walk"</c>.
    /// </summary>
    public string? ParentSkill { get; set; }

    /// <summary>
    /// When true and <see cref="MinTrainingHours"/> scales iterations beyond the standard base schedule (on non-posture skills),
    /// the extra time runs adaptive push &amp; shove hardening after the base curriculum finishes.
    /// </summary>
    public bool HardenExtraTime { get; set; } = true;

    /// <summary>Optional: enables SuperMimic differentiable world-model RL (<c>--algo supermimic</c>). Default off for from-scratch PPO (8-way ablation showed plain PPO wins from scratch).</summary>
    public bool UseSuperMimic { get; set; }

    /// <summary>Optional: injects rank-8 LoRA PEFT adapters (<c>--peft-rank 8</c>; merged before ONNX export). Default off for from-scratch training (best for fine-tuning existing brains).</summary>
    public bool UseLoRaPeft { get; set; }

    /// <summary>Optional: enables AMP style discriminator reward (<c>--amp-motions auto</c>). Default off from scratch (best after a Stand base).</summary>
    public bool UseAmpStyle { get; set; }

    /// <summary>
    /// When creating a behaviour: false (default) keeps it off the Software Factory queue until the owner clicks Start.
    /// Factory auto-create and Prepare batch pass true.
    /// </summary>
    public bool Queued { get; set; }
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
        When(x => x.MinTrainingHours.HasValue, () =>
            RuleFor(x => x.MinTrainingHours!.Value)
                .InclusiveBetween(0.25, 12.0)
                .WithMessage("Minimum training hours must be between 0.25 and 12 (or leave blank for default)."));
        When(x => !string.IsNullOrWhiteSpace(x.ParentSkill), () =>
            RuleFor(x => x.ParentSkill)
                .Must(p => string.Equals(p!.Trim(), BehaviourInheritance.ScratchParent, StringComparison.OrdinalIgnoreCase)
                    || BehaviourIds.IsValid(p!.Trim()))
                .WithMessage("Pick a valid parent skill, leave Auto, or choose From scratch."));
    }
}

/// <summary>
/// Canonical parent-skill inheritance rules shared by the trainer plan, live inventory, and UI drawer.
/// Root balance skills (<c>stand</c>, <c>crawl</c>) and scratch-only recovery skills (<c>get_up</c>) train from scratch;
/// locomotion and upper-body standing skills build on their parent chain (e.g. <c>Stand → Walk → Run</c>,
/// <c>Stand → Hold Centre</c>, <c>Stand → Slap Strike</c>).
/// </summary>
public static class BehaviourInheritance
{
    public const string ScratchParent = "none";

    private static readonly HashSet<string> ScratchOnlySkills = new(StringComparer.OrdinalIgnoreCase)
    {
        "get_up", "getup",
    };

    private static readonly HashSet<string> RootBaseSkills = new(StringComparer.OrdinalIgnoreCase)
    {
        "stand", "crawl",
    };

    private static readonly HashSet<string> WalkBaseSkills = new(StringComparer.OrdinalIgnoreCase)
    {
        "trotting_pace", "trot", "run", "scuttle", "sprint_start", "banked_turn",
        "hurdle_jump", "slope_climb", "walk_slow", "footwork",
    };

    private static readonly HashSet<string> StandBaseSkills = new(StringComparer.OrdinalIgnoreCase)
    {
        "walk", "hold_centre", "slap_strike", "bow_play", "sit_down", "hop_in_place",
        "paw_wave", "crouch_low", "turn_spin", "dribble", "shoot", "sprint",
    };

    public static string? NormaliseParent(string? parentSkill)
    {
        if (string.IsNullOrWhiteSpace(parentSkill))
            return null;
        var trimmed = parentSkill.Trim().ToLowerInvariant();
        return trimmed.Length == 0 ? null : trimmed;
    }

    /// <summary>True when the skill's start state conflicts with standing/walking (e.g. supine get-up recovery).</summary>
    public static bool IsScratchOnlySkill(string? skill) =>
        !string.IsNullOrWhiteSpace(skill) && ScratchOnlySkills.Contains(skill.Trim());

    /// <summary>True when the user explicitly forced training from scratch via <c>ParentSkill = "none"</c>.</summary>
    public static bool IsExplicitScratch(string? explicitParent) =>
        string.Equals(explicitParent?.Trim(), ScratchParent, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves the direct parent skill id for <paramref name="skill"/>, or null when the skill is a root base,
    /// posture skill, scratch-only skill, or explicitly configured as <c>"none"</c>.
    /// </summary>
    public static string? ResolveDirectParent(string? skill, string? explicitParent = null, string? generatedBase = null)
    {
        if (IsExplicitScratch(explicitParent))
            return null;

        var self = skill?.Trim();
        if (!string.IsNullOrWhiteSpace(explicitParent))
        {
            var chosen = explicitParent.Trim();
            return !string.IsNullOrWhiteSpace(self) && string.Equals(chosen, self, StringComparison.OrdinalIgnoreCase)
                ? null
                : chosen;
        }

        if (string.IsNullOrWhiteSpace(self))
            return null;
        if (IsScratchOnlySkill(self) || RootBaseSkills.Contains(self) || TrainingSchedule.IsPostureSkill(self))
            return null;

        if (!string.IsNullOrWhiteSpace(generatedBase))
        {
            var gen = generatedBase.Trim();
            if (!string.Equals(gen, self, StringComparison.OrdinalIgnoreCase) && !IsExplicitScratch(gen))
                return gen;
        }

        if (WalkBaseSkills.Contains(self))
            return "walk";
        if (string.Equals(self, "crawl_patrol", StringComparison.OrdinalIgnoreCase))
            return "crawl";
        if (StandBaseSkills.Contains(self))
            return "stand";
        return null;
    }

    /// <summary>
    /// Returns the ordered inheritance chain of ancestor skill ids from root ancestor to direct parent
    /// (e.g. <c>["stand", "walk"]</c> for <c>run</c>, <c>["stand"]</c> for <c>walk</c>, <c>[]</c> for <c>stand</c>).
    /// </summary>
    public static List<string> ResolveChain(
        string? skill,
        string? explicitParent = null,
        string? generatedBase = null,
        Func<string, (string? ExplicitParent, string? GeneratedBase)>? lookup = null)
    {
        var chain = new List<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(skill))
            visited.Add(skill.Trim());

        var current = ResolveDirectParent(skill, explicitParent, generatedBase);
        const int maxDepth = 6;
        while (!string.IsNullOrWhiteSpace(current) && chain.Count < maxDepth && visited.Add(current))
        {
            chain.Add(current);
            var (nextParent, nextGen) = lookup?.Invoke(current) ?? (null, null);
            current = ResolveDirectParent(current, nextParent, nextGen);
        }

        chain.Reverse();
        return chain;
    }

    public static string FormatSkillLabel(string skill)
    {
        var text = skill.Trim().Replace('_', ' ');
        return text.Length > 0 ? char.ToUpperInvariant(text[0]) + text[1..] : text;
    }
}

/// <summary>One of the 8 (2×2×2) combinations of the three RL training power-up checkboxes.</summary>
public sealed record RlMatrixCombo(
    string Slug,
    string Tag,
    string ShortTag,
    bool UseSuperMimic,
    bool UseLoRaPeft,
    bool UseAmpStyle);

/// <summary>
/// Canonical 8-way (2×2×2) RL power-up comparison matrix: every combination of
/// SuperMimic, LoRA PEFT, and AMP Style, from pure baseline PPO (0/3) to all 3 enabled (3/3).
/// </summary>
public static class UniteRlMatrix
{
    public static readonly IReadOnlyList<RlMatrixCombo> Combos =
    [
        new("ppo", "PPO 0/3", "0/3 PPO", false, false, false),
        new("amp", "AMP", "AMP", false, false, true),
        new("lora", "LoRA", "LoRA", false, true, false),
        new("lora_amp", "LoRA+AMP", "LoRA+AMP", false, true, true),
        new("sm", "SuperMimic", "SM", true, false, false),
        new("sm_amp", "SM+AMP", "SM+AMP", true, false, true),
        new("sm_lora", "SM+LoRA", "SM+LoRA", true, true, false),
        new("all3", "All 3: SM+LoRA+AMP", "ALL 3", true, true, true),
    ];

    public static string MakeBehaviourId(string creature, string baseTitleOrSkill, string comboSlug)
    {
        var suffix = $"_mx_{comboSlug}";
        var prefix = BehaviourSkills.MakeId(creature, baseTitleOrSkill);
        var maxPrefix = Math.Max(4, BehaviourIds.MaxLength - suffix.Length);
        if (prefix.Length > maxPrefix)
            prefix = prefix[..maxPrefix].TrimEnd('_');
        return $"{prefix}{suffix}";
    }

    public static string MakeTitle(string baseTitle, RlMatrixCombo combo)
    {
        var suffix = $" [{combo.Tag}]";
        var maxBase = Math.Max(4, UniteBehaviourEditRequestValidator.MaxTitle - suffix.Length);
        var trimmed = baseTitle.Trim();
        if (trimmed.Length > maxBase)
            trimmed = trimmed[..maxBase].TrimEnd();
        return $"{trimmed}{suffix}";
    }

    public static string DefaultSkillForBodyType(string? bodyType, IEnumerable<UniteSkillDto>? extra = null)
    {
        string[] preferred = bodyType switch
        {
            "worm" => ["crawl_patrol", "crawl"],
            "arachnid" => ["scuttle", "stand", "walk"],
            "quadruped" => ["trot", "walk", "hold_centre", "stand"],
            _ => ["walk", "hold_centre", "stand"],
        };
        foreach (var candidate in preferred)
        {
            if (BehaviourSkills.Fits(candidate, bodyType, extra))
                return candidate;
        }
        return BehaviourSkills.All(extra)
            .FirstOrDefault(s => s.BodyTypes.Count == 0 || BehaviourSkills.Fits(s.Id, bodyType, extra))?.Id
            ?? BehaviourSkills.Stand;
    }

    public static bool IsMatrixBehaviourId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Contains("_mx_", StringComparison.OrdinalIgnoreCase);

    /// <summary>Extracts the shared matrix group key (everything before <c>_mx_</c>) from a matrix behaviour or brain id.</summary>
    public static string? GroupPrefix(string? nameOrId)
    {
        if (string.IsNullOrWhiteSpace(nameOrId))
            return null;
        var idx = nameOrId.IndexOf("_mx_", StringComparison.OrdinalIgnoreCase);
        return idx > 0 ? nameOrId[..idx] : null;
    }
}

/// <summary>Request body for <c>POST /api/global/behaviours/rl-matrix</c>: creates all 8 checkbox combinations in one click.</summary>
public sealed class CreateRlMatrixRequest
{
    public string Creature { get; set; } = "";
    public string? Skill { get; set; }
    public string? BaseTitle { get; set; }
    public string? Requirements { get; set; }
    public string? ParentSkill { get; set; }
    public double? MinTrainingHours { get; set; }
    public bool Queued { get; set; } = true;
}

/// <summary>Response of <c>POST /api/global/behaviours/rl-matrix</c>.</summary>
public sealed class CreateRlMatrixResponse
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    public string Creature { get; set; } = "";
    public string Skill { get; set; } = "";
    public int CreatedCount { get; set; }
    public int SkippedCount { get; set; }
    public List<UniteBehaviourDto> Behaviours { get; set; } = [];
}
