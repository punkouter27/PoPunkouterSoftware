namespace PoPunkouterSoftware.Client;

/// <summary>The factory's words for runs and verdicts, shared by Training · Now and Training · History.</summary>
public static class FactoryText
{
    public static string Dash(string? text) => string.IsNullOrWhiteSpace(text) ? "—" : text;

    public static StatusTone VerdictTone(string verdict) => verdict switch
    {
        "promote" => StatusTone.Good,
        "retry" => StatusTone.Warn,
        "give_up" => StatusTone.Bad,
        _ => StatusTone.Muted,
    };

    public static string VerdictLabel(string verdict) => verdict switch
    {
        "promote" => "Use it",
        "retry" => "Try again",
        "give_up" => "Give up",
        _ => verdict,
    };

    /// <summary>"stand on R1" rather than "unitree_r1_a5_stand".</summary>
    public static string RunName(string? skill, string? creature, string? fallback)
    {
        if (skill is not { Length: > 0 })
            return Dash(fallback);
        var who = creature switch
        {
            null or "" => null,
            _ when creature.StartsWith("unitree_r1", StringComparison.Ordinal) => "R1",
            _ => creature.Replace('_', ' '),
        };
        return who is null ? skill.Replace('_', ' ') : $"{skill.Replace('_', ' ')} on {who}";
    }
}
