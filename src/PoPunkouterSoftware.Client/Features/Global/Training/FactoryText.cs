namespace PoPunkouterSoftware.Client;

/// <summary>Display name helper for Software Factory runs.</summary>
public static class FactoryText
{
    /// <summary>"stand on R1" rather than "unitree_r1_a5_stand".</summary>
    public static string RunName(string? skill, string? creature, string? fallback)
    {
        if (skill is not { Length: > 0 })
            return string.IsNullOrWhiteSpace(fallback) ? "—" : fallback;
        var who = creature switch
        {
            null or "" => null,
            _ when creature.StartsWith("unitree_r1", StringComparison.Ordinal) => "R1",
            _ => creature.Replace('_', ' '),
        };
        return who is null ? skill.Replace('_', ' ') : $"{skill.Replace('_', ' ')} on {who}";
    }
}
