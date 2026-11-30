using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Pure logic behind the behaviour list: the one-time seed from the crawl's R1 skills backlog, and the join of
/// the owner's records with the crawl's evidence. No I/O, so every rule here is unit-tested directly.
/// </summary>
public static class UniteBehaviourCatalog
{
    /// <summary>The only creature in the workshop (owner's decision, 2026-11-30): the physical Unitree R1.</summary>
    public const string R1 = "unitree_r1_a5";

    /// <summary>
    /// Records for the R1 skills the crawl knows (<c>config/unite_skills.json</c>). A skill that already has a brain
    /// starts <see cref="BehaviourStatuses.InProgress"/>; nothing is seeded as Complete, because only the owner says that.
    /// </summary>
    public static List<UniteBehaviourRecord> Seed(IEnumerable<GlobalUniteSkillDto> skills, DateTimeOffset now) =>
        skills
            .Where(s => s.Creature == R1 && IsValidId(s.Id))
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
    /// The list the page shows: live (not retired) records joined to the crawl's skill evidence by id, grouped
    /// Complete → In progress → Not trained, most important first within a group.
    /// </summary>
    public static List<UniteBehaviourDto> Project(IEnumerable<UniteBehaviourRecord> records, IEnumerable<GlobalUniteSkillDto> skills)
    {
        var evidence = skills.Where(s => s.Id.Length > 0).DistinctBy(s => s.Id).ToDictionary(s => s.Id, StringComparer.Ordinal);
        return records
            .Where(r => !r.Retired)
            .Select(r =>
            {
                evidence.TryGetValue(r.Id, out var skill);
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

    /// <summary>
    /// A behaviour id is the table's partition key: a lowercase slug (<c>r1_walk</c>), which also keeps it out of
    /// the characters Table Storage forbids in a key (<c>/ \ # ?</c>).
    /// </summary>
    public static bool IsValidId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 64 && char.IsAsciiLetterLower(id[0])
        && id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '-');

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
