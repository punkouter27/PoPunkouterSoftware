namespace PoPunkouterSoftware.Client;

/// <summary>
/// UNITE single-page navigation helper: all UNITE workflow functionality lives on <c>/global/home</c>.
/// </summary>
public static class UniteStepper
{
    public const string HomePath = "/global/home";

    /// <summary>Builds a URL carrying any selected model / behaviour query parameters.</summary>
    public static string Href(string path, string? model, string? behaviour)
    {
        var query = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(model))
            query.Add($"model={Uri.EscapeDataString(model)}");
        if (!string.IsNullOrWhiteSpace(behaviour))
            query.Add($"behaviour={Uri.EscapeDataString(behaviour)}");
        return query.Count == 0 ? path : $"{path}?{string.Join('&', query)}";
    }

    /// <summary>Opens one item of Home's list (a brain by its policy hash, an unlinked run) at a stage.</summary>
    public static string ItemHref(string category, string id, string tab) =>
        $"{HomePath}?item={Uri.EscapeDataString($"{category}:{id}")}&tab={tab}";

    // Everything new is added on Home; Training and Brains only link to its forms (owner 2026-12-15).
    public const string AddMesh = "mesh";
    public const string AddModel = "model";
    public const string AddBehaviour = "behaviour";

    /// <summary>Home's mesh upload, for one of the factory's requests.</summary>
    public static string AddMeshHref(string requestId) => $"{HomePath}?add={AddMesh}&request={Uri.EscapeDataString(requestId)}";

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
