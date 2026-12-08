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
    public const string LegacyViewPath = "/global/unite/live";
    /// <summary>Step 6 is the brain library (owner, 2026-12-08): its default view is the Complete brains with Export to repo.</summary>
    public const string ExportPath = "/global/brains";

    /// <summary>One numbered step; <paramref name="Also"/> are other paths that light it (the 3D viewer is part of View).</summary>
    public sealed record Step(int Number, string Label, string Path, string[]? Also = null)
    {
        public IEnumerable<string> Paths => Also is null ? [Path] : [Path, .. Also];
    }

    public static readonly Step[] Steps =
    [
        new(1, "Pick model", ModelPath, ["/global"]),
        new(2, "Pick behaviour", BehaviourPath),
        new(3, "Start training", StartPath),
        new(4, "Training status", StatusPath),
        new(5, "View finished behaviour", ViewPath, [LegacyViewPath]),
        new(6, "Brains & export", ExportPath),
    ];

    /// <summary>
    /// Steps that only make sense for a picked model: Step 2 lists that model's behaviours (owner, 2026-12-02), so
    /// the stepper locks it until Step 1 has a pick and the page itself sends a bare visit back to Step 1.
    /// </summary>
    public static bool NeedsModel(Step step) => step.Path == BehaviourPath;

    /// <summary>
    /// Step 3 trains one behaviour of one model (owner, 2026-12-02: "do not allow user to navigate to step 3 unless they
    /// selected from step 1 and 2"): the stepper locks it until both are picked, and the page sends a bare visit back.
    /// </summary>
    public static bool NeedsBehaviour(Step step) => step.Path == StartPath;

    /// <summary>
    /// Step 5 shows one finished behaviour (owner, 2026-12-03: "only works if you select a behaviour from step 4"): it
    /// needs the run picked on Step 4 (<c>?run=</c>), so the stepper locks it until then and a bare visit goes to Step 4.
    /// </summary>
    public static bool NeedsRun(Step step) => step.Path == ViewPath;

    /// <summary>Why <paramref name="step"/> is locked for these picks, or null when it opens.</summary>
    public static string? LockReason(Step step, string? model, string? behaviour, string? run = null) =>
        NeedsModel(step) && string.IsNullOrEmpty(model) ? "Pick a model on Step 1 first"
        : NeedsBehaviour(step) && string.IsNullOrEmpty(model) ? "Pick a model on Step 1 and a behaviour on Step 2 first"
        : NeedsBehaviour(step) && string.IsNullOrEmpty(behaviour) ? "Pick a behaviour on Step 2 first"
        : NeedsRun(step) && string.IsNullOrEmpty(run) ? "Pick a finished behaviour on Step 4 first"
        : null;

    /// <summary>
    /// <paramref name="path"/> with the picks that are set, e.g. <c>/global/start?model=g1&amp;behaviour=g1_walk</c>;
    /// <paramref name="run"/> is the finished run picked on Step 4 (Step 5 and its 3D viewer).
    /// </summary>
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

    /// <summary>
    /// <paramref name="href"/> plus <c>from=&lt;step&gt;</c>: a step opened without its pick sends you to the step that picks
    /// it, and the page shell says why (<see cref="RedirectReason"/>) instead of switching pages without a word.
    /// </summary>
    public static string From(string href, int step) => $"{href}{(href.Contains('?') ? '&' : '?')}from={step}";

    /// <summary>Why a redirected visit landed here (<c>?from=</c>), or null for a normal visit.</summary>
    public static string? RedirectReason(string? from) => from switch
    {
        "2" => "Step 2 · Pick behaviour lists one model's behaviours, so pick a model here first.",
        "3" => "Step 3 · Start training trains one behaviour of one model, so pick those first.",
        "5" => "Step 5 · View finished behaviour shows one finished run: pick it below with View in 3D.",
        _ => null,
    };

    /// <summary>A model's display name: the known Unitree names, else the id in words.</summary>
    public static string ModelName(string id) => id switch
    {
        GlobalBrainStore.DefaultCreature => "Unitree R1",
        { Length: > 0 } => char.ToUpperInvariant(id[0]) + id[1..].Replace('_', ' '),
        _ => id,
    };
}
