namespace PoPunkouterSoftware.Client;

/// <summary>
/// UNITE single-page navigation (owner, 2026-12-08): all UNITE workflow functionality (models, generated objects,
/// behaviours, training, live 3D viewer, Mark Complete and Export to repos) lives on <c>/global/home</c>.
/// </summary>
public static class UniteStepper
{
    public const string HomePath = "/global/home";
    public const string ModelPath = HomePath;
    public const string BehaviourPath = HomePath;
    public const string StartPath = HomePath;
    public const string StatusPath = HomePath;
    public const string ViewPath = HomePath;
    public const string LegacyViewPath = HomePath;
    public const string ExportPath = HomePath;

    /// <summary>One navigation item in the UNITE bar.</summary>
    public sealed record Step(int Number, string Label, string Path, string[]? Also = null)
    {
        public IEnumerable<string> Paths => Also is null ? [Path] : [Path, .. Also];
    }

    public static readonly Step[] Steps =
    [
        new(0, "Home", HomePath),
    ];

    public static bool NeedsModel(Step step) => false;
    public static bool NeedsBehaviour(Step step) => false;
    public static bool NeedsRun(Step step) => false;
    public static string? LockReason(Step step, string? model, string? behaviour, string? run = null) => null;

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

    public static string From(string href, int step) => $"{href}{(href.Contains('?') ? '&' : '?')}from={step}";

    public static string? RedirectReason(string? from) => null;

    /// <summary>A model's display name: the known Unitree names, else the id in words.</summary>
    public static string ModelName(string id) => id switch
    {
        GlobalBrainStore.DefaultCreature => "Unitree R1",
        { Length: > 0 } => char.ToUpperInvariant(id[0]) + id[1..].Replace('_', ' '),
        _ => id,
    };
}
