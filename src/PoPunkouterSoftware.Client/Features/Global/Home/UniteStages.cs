using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>Where one stage of a behaviour's journey stands.</summary>
public enum StageState
{
    /// <summary>Not reached yet.</summary>
    Todo,

    /// <summary>The stage to work on now.</summary>
    Current,

    Done,

    /// <summary>Reached, and something there needs fixing (a failed test condition).</summary>
    Problem,
}

/// <summary>One stage in the inspector's progress strip.</summary>
public sealed record UniteStage(string Key, int Number, string Label, StageState State, string? Note);

/// <summary>
/// The four stages every behaviour goes through on UNITE Home, and where a row stands in them (owner, 2026-12-10). The
/// inspector's tabs were four plain chips: nothing said which were done, which one was next, or why Ship was empty.
/// </summary>
public static class UniteStages
{
    public const string Describe = "build";
    public const string Train = "train";
    public const string Test = "watch";
    public const string Ship = "ship";

    public static bool IsKnown(string? key) => key is Describe or Train or Test or Ship;

    /// <summary>True when a brain of this row is in the shared brain store (so Ship has something to work with).</summary>
    public static bool HasPublished(UniteInventoryItemDto item) => item.InStore || item.PublishedBrain.Length > 0;

    /// <summary>
    /// True when the brain this row would play IS the published one: there is nothing left to mark Complete. False for
    /// a behaviour being improved, whose newest brain is not its Complete version.
    /// </summary>
    public static bool CurrentIsPublished(UniteInventoryItemDto item)
    {
        if (item.InStore)
            return true;
        if (item.PublishedBrain.Length == 0)
            return false;
        if (item.PublishedSha256.Length > 0 && item.PolicySha256.Length > 0)
            return string.Equals(item.PublishedSha256, item.PolicySha256, StringComparison.OrdinalIgnoreCase);
        // The store's list has not caught up with a brain just marked Complete: the behaviour's status says it.
        return string.Equals(item.Status, "Complete", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsTraining(UniteInventoryItemDto item) =>
        item.Status.StartsWith("Training", StringComparison.OrdinalIgnoreCase)
        || item.Status.StartsWith("Running", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<UniteStage> For(UniteInventoryItemDto item)
    {
        var hasBrain = item.PolicySha256.Length > 0 || HasPublished(item);
        var published = CurrentIsPublished(item);
        var passed = item.Corners.Count(kv => kv.Value);
        var total = item.Corners.Count;

        var train = IsTraining(item) ? (StageState.Current, "running")
            : hasBrain ? (StageState.Done, (string?)null)
            : (StageState.Current, null);

        // Test ends with Mark Complete: a brain that passed every test condition is still "now" until it is Complete.
        var score = total > 0 ? $"{passed}/{total}" : null;
        var test = !hasBrain ? (StageState.Todo, (string?)null)
            : published ? (StageState.Done, score)
            : passed < total ? (StageState.Problem, score)
            : (StageState.Current, score);

        var ship = !HasPublished(item) ? (StageState.Todo, (string?)null)
            : item.InPlayground || item.DeployedTo.Count > 0
                ? (StageState.Done, item.DeployedTo.Count > 0 ? $"{item.DeployedTo.Count} app{(item.DeployedTo.Count == 1 ? "" : "s")}" : "Playground")
            : (StageState.Current, null);

        // Only one stage is "now": the first that is not done. A later one waits.
        if (train.Item1 == StageState.Current && test.Item1 == StageState.Current)
            test = (StageState.Todo, test.Item2);
        if (test.Item1 is StageState.Current or StageState.Problem && ship.Item1 == StageState.Current && !published)
            ship = (StageState.Todo, ship.Item2);

        return
        [
            new(Describe, 1, "Describe", StageState.Done, null),
            new(Train, 2, "Train", train.Item1, train.Item2),
            new(Test, 3, "Test in 3D", test.Item1, test.Item2),
            new(Ship, 4, "Ship", ship.Item1, ship.Item2),
        ];
    }

    /// <summary>The stage to open for a row: the first that is not done, else Ship.</summary>
    public static string Next(UniteInventoryItemDto item) =>
        For(item).FirstOrDefault(s => s.State is StageState.Current or StageState.Problem)?.Key ?? Ship;
}
