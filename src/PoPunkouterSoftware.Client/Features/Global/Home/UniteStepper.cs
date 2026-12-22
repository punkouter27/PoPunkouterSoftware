namespace PoPunkouterSoftware.Client;

/// <summary>
/// UNITE single-page navigation helper: all UNITE workflow functionality lives on <c>/global/home</c>.
/// </summary>
public static class UniteStepper
{
    public const string HomePath = "/global/home";

    // Everything new is added on Home; Training and Brains only link to its forms (owner 2026-12-15).
    public const string AddMesh = "mesh";
    public const string AddModel = "model";
    public const string AddBehaviour = "behaviour";

    /// <summary>Home's Add model with the description filled in.</summary>
    public static string AddModelHref(string describe) => $"{HomePath}?add={AddModel}&text={Uri.EscapeDataString(describe)}";

    /// <summary>Home's Add behaviour with the name and what it should learn filled in.</summary>
    public static string AddBehaviourHref(string title, string? learn) =>
        $"{HomePath}?add={AddBehaviour}&title={Uri.EscapeDataString(title)}&text={Uri.EscapeDataString(learn ?? "")}";

    /// <summary>A model's display name: the known Unitree names, else the id in words.</summary>
    public static string ModelName(string id) => id switch
    {
        GlobalBrainStore.DefaultCreature => "Unitree R1",
        { Length: > 0 } => char.ToUpperInvariant(id[0]) + id[1..].Replace('_', ' '),
        _ => id,
    };
}
