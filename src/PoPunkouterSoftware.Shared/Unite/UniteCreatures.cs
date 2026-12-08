namespace PoPunkouterSoftware.Shared;

/// <summary>UNITE creature ids every project agrees on.</summary>
public static class UniteCreatures
{
    /// <summary>The Unitree R1: the owner's physical robot and the default creature everywhere.</summary>
    public const string R1 = "unitree_r1_a5";

    /// <summary><paramref name="creature"/>, or the R1 when it is empty.</summary>
    public static string OrDefault(string? creature) => string.IsNullOrEmpty(creature) ? R1 : creature;
}
