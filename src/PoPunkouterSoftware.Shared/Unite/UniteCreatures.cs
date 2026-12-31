namespace PoPunkouterSoftware.Shared;

/// <summary>UNITE creature ids every project agrees on.</summary>
public static class UniteCreatures
{
    /// <summary>The Unitree R1: the owner's physical robot and the default creature everywhere.</summary>
    public const string R1 = "unitree_r1_a5";

    /// <summary><paramref name="creature"/>, or the R1 when it is empty.</summary>
    public static string OrDefault(string? creature) => string.IsNullOrEmpty(creature) ? R1 : creature;
}

/// <summary>Hard capacity limits shared by UNITE Home, API endpoints, and the factory.</summary>
public static class UniteLimits
{
    /// <summary>Maximum number of models allowed on UNITE Home.</summary>
    public const int MaxModels = 10;

    /// <summary>Maximum number of behaviors allowed per model on UNITE Home (10 core + room for an 8-way RL Matrix).</summary>
    public const int MaxBehaviorsPerModel = 20;
}
