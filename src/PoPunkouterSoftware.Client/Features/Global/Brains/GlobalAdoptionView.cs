using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>The "Adoption by repo" section's logic on /global/unite, kept out of the markup so the Unit tier can test it.</summary>
public static class GlobalAdoptionView
{
    /// <summary>UNITE-scoped repos (Unreal apps and PoRobotTrain), in the crawler's order.</summary>
    public static List<GlobalAdoptionRepoDto> RlRepos(GlobalAdoptionDto adoption) =>
        adoption.Repos.Where(r => r.Class is not GlobalAdoptionClass.NoRl and not GlobalAdoptionClass.OutOfScope).ToList();

    /// <summary>Unity and other non-UNITE RL repos (excluded from UNITE adoption totals), by name.</summary>
    public static List<string> OutOfScopeNames(GlobalAdoptionDto adoption) =>
        adoption.Repos.Where(r => r.Class == GlobalAdoptionClass.OutOfScope).Select(r => r.Name).ToList();

    /// <summary>The repos with no RL at all, by name.</summary>
    public static List<string> NoRlNames(GlobalAdoptionDto adoption) =>
        adoption.Repos.Where(r => r.Class == GlobalAdoptionClass.NoRl).Select(r => r.Name).ToList();

    /// <summary>The one-line lead: "2 of 11 RL repos on UNITE".</summary>
    public static string Headline(GlobalAdoptionSummaryDto summary) =>
        $"{summary.OnUnite} of {summary.RlRepos} RL repo{(summary.RlRepos == 1 ? "" : "s")} on UNITE";

    /// <summary>The class breakdown after the headline; classes with no repo are left out.</summary>
    public static string Breakdown(GlobalAdoptionSummaryDto summary)
    {
        var parts = new List<string>();
        if (summary.UniteNative > 0)
            parts.Add($"{summary.UniteNative} native");
        if (summary.Adopting > 0)
            parts.Add($"{summary.Adopting} adopting");
        if (summary.ConsumerOnly > 0)
            parts.Add($"{summary.ConsumerOnly} consumer only (ML-Agents)");
        if (summary.NotStarted > 0)
            parts.Add($"{summary.NotStarted} not started");
        return string.Join(" · ", parts);
    }

    public static StatusTone ClassTone(string klass) => klass switch
    {
        GlobalAdoptionClass.Native => StatusTone.Good,
        GlobalAdoptionClass.Adopting => StatusTone.Info,
        GlobalAdoptionClass.NotStarted => StatusTone.Warn,
        _ => StatusTone.Muted,
    };

    /// <summary>ok, missing or na: drives the tick's look (<c>data-state</c>) and its screen-reader word.</summary>
    public static string State(GlobalAdoptionCheckDto check) => !check.Applies ? "na" : check.Ok ? "ok" : "missing";

    public static string Mark(GlobalAdoptionCheckDto check) => State(check) switch
    {
        "ok" => "✓",
        "na" => "–",
        _ => "✗",
    };

    public static string StateWord(GlobalAdoptionCheckDto check) => State(check) switch
    {
        "ok" => "done",
        "na" => "does not apply",
        _ => "not yet",
    };

    /// <summary>The tick's hover text: what was found where (or why not), then the rule part it comes from.</summary>
    public static string Title(GlobalAdoptionCheckDto check)
    {
        var files = new List<string>();
        if (!string.IsNullOrEmpty(check.Evidence))
            files.Add(check.Evidence);
        files.AddRange(check.Extra.Select(e => $"test: {e}"));
        var where = files.Count > 0 ? string.Join(", ", files) : "no file found";
        return $"{check.Label} ({check.Part}): {StateWord(check)}. {where}. {check.Detail}".TrimEnd();
    }
}
