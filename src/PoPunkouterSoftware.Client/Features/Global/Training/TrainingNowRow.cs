using System.Globalization;
using System.Text.RegularExpressions;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>
/// One line of live in-progress work on Software Factory and UNITE Home:
/// covers both active model creation/import jobs (<see cref="Kind"/> = <c>"model"</c>) and live behavior training runs
/// (<see cref="Kind"/> = <c>"behavior"</c>). <see cref="BehaviourId"/> is what Stop acts on.
/// </summary>
public sealed partial record TrainingNowRow(
    string Key,
    string Title,
    double? Percent,
    IReadOnlyList<string> Facts,
    string? BehaviourId,
    string? Tooltip = null,
    string? ModelId = null,
    bool IsRunning = true,
    string Kind = "behavior",
    DateTimeOffset? EstimatedEnd = null,
    IReadOnlyList<string>? BaseBehaviours = null,
    bool IsStalled = false)
{
    public bool IsModel => string.Equals(Kind, "model", StringComparison.OrdinalIgnoreCase);

    public static TrainingNowRow From(ModelImportJobDto job, DateTimeOffset? now = null)
    {
        var total = job.Steps.Count;
        var done = job.Steps.Count(s => s.State == ModelImportStates.Done);
        var active = job.Steps.FirstOrDefault(s => s.State == ModelImportStates.Running);
        double? percent = total > 0
            ? Math.Min(99d, Math.Round(100d * (done + (active is not null ? 0.5 : 0)) / total))
            : null;
        var facts = new List<string>(3);
        if (active is not null)
            facts.Add(ModelImportSteps.Label(active.Name, job.Primitive));
        else if (total > 0)
            facts.Add($"{done}/{total} steps");
        var elapsed = (now ?? DateTimeOffset.UtcNow) - job.StartedAt;
        if (elapsed > TimeSpan.FromSeconds(1))
            facts.Add(GlobalFormat.Elapsed(elapsed));
        var name = !string.IsNullOrWhiteSpace(job.ModelId) ? UniteStepper.ModelName(job.ModelId) : "Model";
        var title = !string.IsNullOrWhiteSpace(job.FileName) ? $"{name} · {job.FileName}" : name;
        return new(
            $"model-job:{job.Id}",
            title,
            percent,
            facts,
            BehaviourId: null,
            Tooltip: job.Log.LastOrDefault(),
            ModelId: job.ModelId,
            IsRunning: true,
            Kind: "model");
    }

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
        DateTimeOffset? estimatedEnd = run.EtaMinutes is > 0 and var etaMin ? DateTimeOffset.UtcNow.AddMinutes(etaMin) : null;
        return new(run.Id, $"{UniteStepper.ModelName(run.ModelId)} · {run.Name}", run.ProgressPercent, facts, run.BehaviourId, ModelId: run.ModelId, IsRunning: true, Kind: "behavior", EstimatedEnd: estimatedEnd, BaseBehaviours: run.BaseBehaviours);
    }

    public static TrainingNowRow From(FactoryTrainingDto run, DateTimeOffset? now = null)
    {
        var facts = new List<string>(4);
        var backend = run.Device?.ToLowerInvariant() switch
        {
            ComputeBackendIds.ColabGpu => "Google Colab GPU",
            "gpu" or ComputeBackendIds.GcpGpu => "Google Cloud GPU",
            "cpu" or ComputeBackendIds.GcpCpu => "Google Cloud CPU",
            ComputeBackendIds.LaptopGpu => "Laptop GPU",
            ComputeBackendIds.LaptopCpu => "Laptop CPU",
            _ => null,
        };
        if (backend is not null)
            facts.Add(backend);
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
        DateTimeOffset? estimatedEnd = null;
        if (run.Iter is > 0 and var doneIter && run.Iters is > 0 and var totalIter && doneIter < totalIter)
        {
            double? paceSec = null;
            if (!string.IsNullOrWhiteSpace(run.LastLine)
                && WallSecRegex().Match(run.LastLine) is { Success: true } wallMatch
                && double.TryParse(wallMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var wallSec)
                && wallSec > 0)
            {
                paceSec = wallSec;
            }
            else if (run.ElapsedS is > 0 and var elSec)
            {
                paceSec = elSec;
            }

            if (paceSec is > 0 and var sec)
            {
                var remainingSec = sec * (totalIter - doneIter) / doneIter;
                estimatedEnd = (now ?? DateTimeOffset.UtcNow).AddSeconds(remainingSec);
                var rem = TimeSpan.FromSeconds(remainingSec);
                facts.Add(rem.TotalMinutes < 90
                    ? string.Create(CultureInfo.InvariantCulture, $"~{Math.Max(1, Math.Round(rem.TotalMinutes)):0}m left")
                    : string.Create(CultureInfo.InvariantCulture, $"~{rem.TotalHours:0.0}h left"));
            }
        }
        // Show live setup phase (e.g. cloning/compiling) before iter 1 starts so 0% never looks stuck.
        if ((run.Iter is null or 0) && !string.IsNullOrWhiteSpace(run.LastLine) && !run.LastLine.TrimStart().StartsWith("iter ", StringComparison.OrdinalIgnoreCase))
        {
            facts.Add(run.LastLine.Trim());
        }
        else if (!string.IsNullOrWhiteSpace(run.LastLine))
        {
            if (EpLenRegex().Match(run.LastLine) is { Success: true } epMatch
                && double.TryParse(epMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var epSec))
                facts.Add(string.Create(CultureInfo.InvariantCulture, $"ep {epSec:0.0}s"));
            if (FallsPerMinRegex().Match(run.LastLine) is { Success: true } fallsMatch
                && double.TryParse(fallsMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var falls))
                facts.Add(string.Create(CultureInfo.InvariantCulture, $"{falls:0.0} falls/min"));
        }
        var stalled = UniteHomeTree.IsStalledRun(run);
        if (stalled)
            facts.Add("stalled in startup");
        return new(run.RunId ?? run.Behaviour ?? "run", FactoryText.RunName(run.Skill, run.Creature, run.Behaviour), percent, facts, run.Behaviour, run.LastLine, ModelId: run.Creature, IsRunning: true, Kind: "behavior", EstimatedEnd: estimatedEnd, BaseBehaviours: run.BaseBehaviours, IsStalled: stalled);
    }

    [GeneratedRegex(@"\bwall=([0-9]+(?:\.[0-9]+)?)s\b", RegexOptions.CultureInvariant)]
    private static partial Regex WallSecRegex();

    [GeneratedRegex(@"\bep=([0-9]+(?:\.[0-9]+)?)s\b", RegexOptions.CultureInvariant)]
    private static partial Regex EpLenRegex();

    [GeneratedRegex(@"\bfalls/min=([0-9]+(?:\.[0-9]+)?)\b", RegexOptions.CultureInvariant)]
    private static partial Regex FallsPerMinRegex();
}
