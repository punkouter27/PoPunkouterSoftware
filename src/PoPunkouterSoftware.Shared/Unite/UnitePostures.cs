namespace PoPunkouterSoftware.Shared;

/// <summary>
/// How the R1 is held while a skill runs (UNITE postures, <c>unite/postures.json</c>): hung on the gantry stand,
/// lying on its back on the mat, or standing free on its own feet. A skill not in postures.json is free standing (stand,
/// walk and every earlier skill). The skill lists mirror postures.json; UnitePosturesTests fails when they drift.
/// </summary>
public static class UnitePostures
{
    public const string Gantry = "gantry";
    public const string Supine = "supine";
    public const string Standing = "standing";

    private static readonly HashSet<string> GantrySkills = new(StringComparer.OrdinalIgnoreCase)
    {
        "air_kick", "air_march", "air_squat", "air_step", "ankle_flex", "arm_reach", "arm_wave",
        "cheer", "elbow_curl", "gantry_hold", "head_look", "head_skills", "leg_swing", "waist_twist", "wrist_turn",
    };

    private static readonly HashSet<string> SupineSkills = new(StringComparer.OrdinalIgnoreCase)
    {
        "supine_arm_raise", "supine_dead_bug", "supine_glute_bridge", "supine_hold", "supine_leg_cycle",
    };

    /// <summary>The skill's posture, or null when there is no skill to judge.</summary>
    public static string? Of(string? skill) =>
        string.IsNullOrWhiteSpace(skill) ? null
        : GantrySkills.Contains(skill) ? Gantry
        : SupineSkills.Contains(skill) ? Supine
        : Standing;

    /// <summary>The words shown before a brain's name: "On stand", "Lying down" or "Free standing".</summary>
    public static string Label(string? posture) => posture switch
    {
        Gantry => "On stand",
        Supine => "Lying down",
        Standing => "Free standing",
        _ => "",
    };
}
