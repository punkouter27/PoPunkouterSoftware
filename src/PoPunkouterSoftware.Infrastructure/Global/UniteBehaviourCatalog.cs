using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Pure logic behind the behaviour list: the one-time seed from the crawl's R1 skills backlog, and the join of
/// the owner's records with the crawl's evidence. No I/O, so every rule here is unit-tested directly.
/// </summary>
public static class UniteBehaviourCatalog
{
    /// <summary>
    /// The owner's physical Unitree R1: the creature the crawl's skills backlog is seeded for, and the default for a new
    /// behaviour that names none. Every UNITE model with a contract can be trained (owner, 2026-12-01).
    /// </summary>
    public const string R1 = UniteCreatures.R1;

    /// <summary>The creature a new behaviour trains: the request's, or the R1 when it names none.</summary>
    public static string CreatureOf(UniteBehaviourEditRequest request) =>
        string.IsNullOrWhiteSpace(request.Creature) ? R1 : request.Creature.Trim();

    /// <summary>
    /// Records for the R1 skills the crawl knows (<c>config/unite_skills.json</c>). A skill that already has a brain
    /// starts <see cref="BehaviourStatuses.InProgress"/>; nothing is seeded as Complete, because only the owner says that.
    /// </summary>
    public static List<UniteBehaviourRecord> Seed(IEnumerable<GlobalUniteSkillDto> skills, DateTimeOffset now) =>
        skills
            .Where(s => s.Backlog && s.Creature == R1 && IsValidId(s.Id))
            .DistinctBy(s => s.Id)
            .Select(s => new UniteBehaviourRecord
            {
                Id = s.Id,
                Title = s.Title.Length > 0 ? s.Title : s.Skill,
                Creature = R1,
                Skill = s.Skill,
                Description = s.Description,
                Importance = Math.Clamp(s.Importance, 1, 10),
                Status = s.Best is null ? BehaviourStatuses.NotTrained : BehaviourStatuses.InProgress,
                Requirements = s.Description,
                UpdatedAt = now,
            })
            .ToList();

    /// <summary>
    /// The list the page shows: live (not retired) records joined to the crawl's skill evidence by id, else by model +
    /// skill (a behaviour the R1 backlog does not list, such as one saved before the backlog was cut to the R1), grouped Complete → In progress → Not trained,
    /// most important first within a group.
    /// </summary>
    public static List<UniteBehaviourDto> Project(IEnumerable<UniteBehaviourRecord> records, IEnumerable<GlobalUniteSkillDto> skills,
        IEnumerable<UniteSkillDto>? dynamicSkills = null)
    {
        var all = skills.Where(s => s.Id.Length > 0).ToList();
        var evidence = all.DistinctBy(s => s.Id).ToDictionary(s => s.Id, StringComparer.Ordinal);
        var byPair = all.Where(s => s.Creature.Length > 0 && s.Skill.Length > 0)
            .DistinctBy(s => (s.Creature, s.Skill))
            .ToDictionary(s => (s.Creature, s.Skill));
        var extra = dynamicSkills?.ToList();
        return records
            .Where(r => !r.Retired)
            .Select(r =>
            {
                if (!evidence.TryGetValue(r.Id, out var skill))
                    byPair.TryGetValue((UniteCreatures.OrDefault(r.Creature), r.Skill), out skill);
                var found = BehaviourSkills.Find(r.Skill, extra);
                return new UniteBehaviourDto
                {
                    Id = r.Id,
                    Title = r.Title,
                    Creature = r.Creature,
                    Skill = r.Skill,
                    Description = r.Description,
                    Importance = r.Importance,
                    Status = Normalise(r.Status),
                    Requirements = r.Requirements,
                    MinTrainingHours = r.MinTrainingHours,
                    ParentSkill = r.ParentSkill,
                    HardenExtraTime = r.HardenExtraTime,
                    UseSuperMimic = r.UseSuperMimic,
                    UseLoRaPeft = r.UseLoRaPeft,
                    UseAmpStyle = r.UseAmpStyle,
                    Queued = r.Queued,
                    NeedsCode = found is null,
                    IsGeneratedSkill = found?.Generated == true,
                    SkillVerified = found?.SmokeVerified == true,
                    LatestVersion = r.LatestVersion,
                    UpdatedAt = r.UpdatedAt,
                    Tier = skill?.Status is { Length: > 0 } tier ? tier : "none",
                    Best = skill?.Best,
                    StoreBrains = skill?.StoreBrains ?? 0,
                    LocalRuns = skill?.LocalRuns ?? 0,
                };
            })
            .OrderBy(b => Order(b.Status))
            .ThenByDescending(b => b.Importance)
            .ThenBy(b => b.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>A behaviour id must be a valid table key; the rule is shared with the form (<see cref="BehaviourIds"/>).</summary>
    public static bool IsValidId(string? id) => BehaviourIds.IsValid(id);

    /// <summary>
    /// A new planned behaviour for the request's creature (<see cref="CreatureOf"/>; the endpoint checks it is a known UNITE
    /// model first), always <see cref="BehaviourStatuses.NotTrained"/>.
    /// </summary>
    public static UniteBehaviourRecord Create(UniteBehaviourEditRequest request, DateTimeOffset now) => new()
    {
        Id = request.Id,
        Title = request.Title.Trim(),
        Creature = CreatureOf(request),
        Skill = request.Skill,
        Description = request.Description.Trim(),
        Importance = request.Importance,
        Status = BehaviourStatuses.NotTrained,
        Requirements = request.Requirements.Trim(),
        MinTrainingHours = request.MinTrainingHours,
        ParentSkill = BehaviourInheritance.NormaliseParent(request.ParentSkill),
        HardenExtraTime = request.HardenExtraTime,
        UseSuperMimic = request.UseSuperMimic,
        UseLoRaPeft = request.UseLoRaPeft,
        UseAmpStyle = request.UseAmpStyle,
        Queued = request.Queued,
        UpdatedAt = now,
    };

    /// <summary>
    /// The edited record, or the reason the edit is refused. Title, description and importance can change any time.
    /// The skill can change only while nothing has been trained (it names the trainer's task). The requirements of a
    /// Complete behaviour are frozen in its version: changing them is "Improve", which opens the next version.
    /// </summary>
    public static (UniteBehaviourRecord? Record, string? Problem) Edit(
        UniteBehaviourRecord current, UniteBehaviourEditRequest request, DateTimeOffset now)
    {
        if (current.Retired)
            return (null, $"{current.Title} is retired and can no longer be edited.");
        if (!string.IsNullOrWhiteSpace(request.Creature) && request.Creature.Trim() != current.Creature)
            return (null, $"The model cannot change after a behaviour is created: {current.Title} trains '{current.Creature}'. Add a new behaviour for '{request.Creature.Trim()}'.");
        if (request.Skill != current.Skill && current.Status != BehaviourStatuses.NotTrained)
            return (null, $"The skill can change only before training starts: {current.Title} already has training results for '{current.Skill}'.");

        var requirements = request.Requirements.Trim();
        if (requirements != current.Requirements && current.Status == BehaviourStatuses.Complete)
            return (null, $"{current.Title} is Complete, so its requirements are frozen in v{current.LatestVersion}. Use Improve to set new requirements for the next version.");

        return (current with
        {
            Title = request.Title.Trim(),
            Skill = request.Skill,
            Description = request.Description.Trim(),
            Importance = request.Importance,
            Requirements = requirements,
            MinTrainingHours = request.MinTrainingHours,
            ParentSkill = BehaviourInheritance.NormaliseParent(request.ParentSkill),
            HardenExtraTime = request.HardenExtraTime,
            UseSuperMimic = request.UseSuperMimic,
            UseLoRaPeft = request.UseLoRaPeft,
            UseAmpStyle = request.UseAmpStyle,
            Queued = current.Queued,
            UpdatedAt = now,
        }, null);
    }

    /// <summary>
    /// Why Delete behaviour is refused, or null when it may go (owner, 2026-12-08: delete for real, history included;
    /// until then a behaviour with runs was only retired). Never while one of its runs is training: the trainer would
    /// keep writing into files that are being deleted. Brains already published to the brain store are not touched.
    /// </summary>
    public static string? DeleteProblem(UniteBehaviourRecord current, bool training) =>
        training ? $"{current.Title} is training now. Stop it on Step 3 first, then delete it." : null;

    /// <summary>An unknown stored status reads as Not trained, never as Complete.</summary>
    public static string Normalise(string? status) =>
        status is BehaviourStatuses.Complete or BehaviourStatuses.InProgress ? status : BehaviourStatuses.NotTrained;

    private static int Order(string status) => status switch
    {
        BehaviourStatuses.Complete => 0,
        BehaviourStatuses.InProgress => 1,
        _ => 2,
    };
}
