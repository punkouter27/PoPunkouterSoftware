namespace PoPunkouterSoftware.Client;

/// <summary>
/// The six steps of the /global (Unite) flow (owner, 2026-12-01): one page per step, the picks carried in the URL
/// (<c>?model=&lt;creature id&gt;&amp;behaviour=&lt;behaviour id&gt;</c>) so any step opens directly and every stepper link keeps them.
/// </summary>
public static class UniteStepper
{
    public const string ModelPath = "/global/discover";
    public const string BehaviourPath = "/global/behaviours";
    public const string StartPath = "/global/start";
    public const string StatusPath = "/global/training";
    public const string ViewPath = "/global/results";
    public const string ExportPath = "/global/export";

    /// <summary>One numbered step; <paramref name="Also"/> are other paths that light it (the 3D viewer is part of View).</summary>
    public sealed record Step(int Number, string Label, string Path, string[]? Also = null)
    {
        public IEnumerable<string> Paths => Also is null ? [Path] : [Path, .. Also];
    }

    public static readonly Step[] Steps =
    [
        new(1, "Pick model", ModelPath, ["/global/discover/model"]),
        new(2, "Pick behaviour", BehaviourPath),
        new(3, "Start training", StartPath),
        new(4, "Training status", StatusPath),
        new(5, "View in 3D", ViewPath, ["/global/unite/live"]),
        new(6, "Export to repos", ExportPath),
    ];

    /// <summary>
    /// Steps that only make sense for a picked model: Step 2 lists that model's behaviours (owner, 2026-12-02), so
    /// the stepper locks it until Step 1 has a pick and the page itself sends a bare visit back to Step 1.
    /// </summary>
    public static bool NeedsModel(Step step) => step.Path == BehaviourPath;

    /// <summary><paramref name="path"/> with the picks that are set, e.g. <c>/global/start?model=g1&amp;behaviour=g1_walk</c>.</summary>
    public static string Href(string path, string? model, string? behaviour)
    {
        var query = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(model))
            query.Add($"model={Uri.EscapeDataString(model)}");
        if (!string.IsNullOrWhiteSpace(behaviour))
            query.Add($"behaviour={Uri.EscapeDataString(behaviour)}");
        return query.Count == 0 ? path : $"{path}?{string.Join('&', query)}";
    }

    /// <summary>A model's display name: the known Unitree names, else the id in words.</summary>
    public static string ModelName(string id) => id switch
    {
        GlobalBrainStore.DefaultCreature => "Unitree R1",
        "go2" => "Unitree Go2",
        { Length: > 0 } => char.ToUpperInvariant(id[0]) + id[1..].Replace('_', ' '),
        _ => id,
    };
}
