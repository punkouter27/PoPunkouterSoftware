using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>
/// Where a training run starts by default, and what that costs, in ONE place (owner, 2026-12-10). The training panel,
/// the "Create &amp; Train" bar and "Fix what you see" each had their own rule: the bar avoided the laptop on ARM64, the
/// fix forced the laptop whenever there was one, and the panel chose Google Cloud for a behaviour with no run yet.
/// </summary>
public static class UniteTrainingDefaults
{
    /// <summary>A Spot CPU VM, as the training page has always quoted it.</summary>
    public const double CloudUsdPerHour = 0.08;

    /// <summary>For a behaviour with no history: the laptop when this app runs on one that can train (free), else Google Cloud.</summary>
    public static string Target(bool laptopAvailable, bool isArm64) =>
        laptopAvailable && !isArm64 ? TrainingTargets.Laptop : TrainingTargets.Cloud;

    /// <summary>
    /// For one behaviour: where Google Cloud would refuse it, the laptop; where its last run was (a checkpoint lives
    /// where it was trained); else <see cref="Target(bool, bool)"/>.
    /// </summary>
    public static string Target(UniteBehaviourDetailDto detail)
    {
        if (!detail.LaptopAvailable)
            return TrainingTargets.Cloud;
        if (detail.CloudProblem is not null)
            return TrainingTargets.Laptop;
        if (detail.IsArm64)
            return TrainingTargets.Cloud;
        return detail.Sessions.FirstOrDefault()?.Target is { } last && TrainingTargets.IsKnown(last)
            ? last
            : Target(detail.LaptopAvailable, detail.IsArm64);
    }

    /// <summary>What a run on <paramref name="target"/> costs, for the line beside a Start button.</summary>
    public static string Describe(string target, double cloudHours) => target == TrainingTargets.Cloud
        ? string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"On Google Cloud for up to {cloudHours:0.##} h (about ${cloudHours * CloudUsdPerHour:0.00}, covered by the monthly credit)")
        : "On this laptop (free)";
}
