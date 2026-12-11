namespace PoPunkouterSoftware.Client;

/// <summary>
/// UNITE single-page navigation helper: all UNITE workflow functionality lives on <c>/global/home</c>.
/// </summary>
public static class UniteStepper
{
    public const string HomePath = "/global/home";

    public sealed record Step(int Number, string Label, string Path, string[]? Also = null)
    {
        public IEnumerable<string> Paths => Also is null ? [Path] : [Path, .. Also];
    }

    public static readonly Step[] Steps = [new(0, "Home", HomePath)];

    /// <summary>Builds a URL carrying any selected model / behaviour / run query parameters.</summary>
    public static string Href(string path, string? model, string? behaviour, string? run = null)
    {
        var query = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(model))
            query.Add($"model={Uri.EscapeDataString(model)}");
        if (!string.IsNullOrWhiteSpace(behaviour))
            query.Add($"behaviour={Uri.EscapeDataString(behaviour)}");
        if (!string.IsNullOrWhiteSpace(run))
            query.Add($"run={Uri.EscapeDataString(run)}");
        return query.Count == 0 ? path : $"{path}?{string.Join('&', query)}";
    }

    /// <summary>A model's display name: the known Unitree names, else the id in words.</summary>
    public static string ModelName(string id) => id switch
    {
        GlobalBrainStore.DefaultCreature => "Unitree R1",
        { Length: > 0 } => char.ToUpperInvariant(id[0]) + id[1..].Replace('_', ' '),
        _ => id,
    };
}
