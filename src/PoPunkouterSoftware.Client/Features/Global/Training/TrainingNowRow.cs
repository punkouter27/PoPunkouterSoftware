using System.Globalization;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>
/// One line of the "Training now" strip (<c>TrainingNowStrip</c>), shared by UNITE Home and Training · Now. Home reads its
/// rows from the inventory, the factory from status.json; <see cref="BehaviourId"/> is what Stop and Open live act on.
/// </summary>
public sealed record TrainingNowRow(
    string Key,
    string Title,
    double? Percent,
    IReadOnlyList<string> Facts,
    string? BehaviourId,
    string? Tooltip = null,
    string? ModelId = null,
    bool IsRunning = true)
{
    public static TrainingNowRow From(UniteInventoryItemDto run)
    {
        var facts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(run.Where))
            facts.Add(run.Where);
        if (run.EnvSteps is { } steps)
            facts.Add(string.Create(CultureInfo.InvariantCulture, $"{steps / 1e6:0.0}M steps"));
        if (run.EpisodeSeconds is { } sec)
            facts.Add(string.Create(CultureInfo.InvariantCulture, $"{sec:0.0}s up"));
        if (run.EtaMinutes is { } eta)
            facts.Add(eta < 90 ? string.Create(CultureInfo.InvariantCulture, $"ETA {eta:0}m") : string.Create(CultureInfo.InvariantCulture, $"ETA {eta / 60:0.0}h"));
        return new(run.Id, $"{UniteStepper.ModelName(run.ModelId)} · {run.Name}", run.ProgressPercent, facts, run.BehaviourId, ModelId: run.ModelId, IsRunning: true);
    }

    public static TrainingNowRow From(FactoryTrainingDto run)
    {
        var facts = new List<string>(3);
        if (string.Equals(run.Device, ComputeBackendIds.ColabGpu, StringComparison.OrdinalIgnoreCase))
            facts.Add("Google Colab GPU");
        double? percent = null;
        if (run.Iter is { } iter && run.Iters is > 0 and var total)
        {
            percent = Math.Min(100d, 100d * iter / total);
            facts.Add(string.Create(CultureInfo.InvariantCulture, $"step {iter:N0}/{total:N0}"));
        }
        if (run.ElapsedS is { } elapsed)
        {
            var budget = run.HoursBudget is { } hours ? string.Create(CultureInfo.InvariantCulture, $" of {hours:0.#}h") : "";
            facts.Add(GlobalFormat.Elapsed(TimeSpan.FromSeconds(elapsed)) + budget);
        }
        return new(run.RunId ?? run.Behaviour ?? "run", FactoryText.RunName(run.Skill, run.Creature, run.Behaviour), percent, facts, run.Behaviour, run.LastLine, ModelId: run.Creature, IsRunning: true);
    }
}
