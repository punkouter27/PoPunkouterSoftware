using PoPunkouterSoftware.Client;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Unit;

/// <summary>UNITE Home child table simplification: collapsed runs by default, concise nested labels, and 0/N No pass badge.</summary>
public sealed class UniteHomeTreeTests
{
    private static UniteInventoryItemDto Behaviour(string id, string name) => new()
    {
        Category = UniteInventoryCategories.Behaviour,
        Id = id,
        BehaviourId = id,
        Name = name,
        ModelId = "unitree_r1_a5",
        Status = "In progress",
        Details = "supine_glute_bridge · no version yet",
    };

    private static UniteInventoryItemDto Run(string id, string behaviourId, string status, DateTimeOffset updatedAt, string where = "Laptop") => new()
    {
        Category = UniteInventoryCategories.Training,
        Id = id,
        BehaviourId = behaviourId,
        Name = $"Glute Bridge ({id})",
        ModelId = "unitree_r1_a5",
        Status = status,
        Where = where,
        Details = "Stopped after 2 rounds.",
        UpdatedAt = updatedAt,
    };

    [Fact]
    public void OrderChildren_HidesNestedRunsByDefault_ButKeepsRunningExpandedFilteredAndOrphanRuns()
    {
        var beh = Behaviour("b1", "Glute Bridge");
        var finished = Run("r_win", "b1", "Finished", new(2026, 12, 9, 23, 53, 12, TimeSpan.Zero));
        var noPass = Run("r_zero", "b1", "No pass", new(2026, 12, 9, 23, 29, 14, TimeSpan.Zero));
        var failed = Run("r_fail", "b1", "Failed", new(2026, 12, 9, 22, 15, 0, TimeSpan.Zero));
        var running = Run("r_live", "b1", "Running · 40%", new(2026, 12, 9, 23, 59, 0, TimeSpan.Zero));
        var orphan = Run("r_orphan", "", "Orphan folder", new(2026, 12, 9, 21, 0, 0, TimeSpan.Zero));

        var collapsed = UniteHomeTree.OrderChildren([beh, finished, noPass, failed, orphan], "all", "", new HashSet<string>());
        collapsed.Select(i => i.Id).Should().Equal("b1", "r_orphan");

        var withActive = UniteHomeTree.OrderChildren([beh, finished, running, failed], "all", "", new HashSet<string>());
        withActive.Select(i => i.Id).Should().Equal("b1", "r_live");

        var expanded = UniteHomeTree.OrderChildren([beh, finished, noPass, failed], "all", "", new HashSet<string> { "b1" });
        expanded.Select(i => i.Id).Should().Equal("b1", "r_win", "r_zero", "r_fail");

        var trainingFilter = UniteHomeTree.OrderChildren([beh, finished, failed], UniteInventoryCategories.Training, "", new HashSet<string>());
        trainingFilter.Select(i => i.Id).Should().Equal("b1", "r_win", "r_fail");

        var searched = UniteHomeTree.OrderChildren([beh, finished, failed], "all", "fail", new HashSet<string>());
        searched.Select(i => i.Id).Should().Equal("b1", "r_win", "r_fail");

        var pinned = UniteHomeTree.OrderChildren([beh, finished, failed], "all", "", new HashSet<string>(), pinnedRunId: "r_fail");
        pinned.Select(i => i.Id).Should().Equal("b1", "r_fail");
    }

    [Fact]
    public void DisplayNameAndItemLine_ShortenNestedRunsWithoutRepeatingTarget()
    {
        var run = Run("unitree_r1_a5_glute_bridge_20261209_235312", "b1", "Finished",
            new(2026, 12, 9, 23, 53, 12, TimeSpan.Zero), where: "Laptop");

        UniteHomeTree.DisplayName(run, isNestedRun: true, TimeZoneInfo.Utc).Should().Be("Dec 9, 23:53 · Laptop");
        UniteHomeTree.DisplayName(run, isNestedRun: false, TimeZoneInfo.Utc).Should().Be("Glute Bridge (unitree_r1_a5_glute_bridge_20261209_235312)");
        UniteHomeTree.ItemLine(run, isNestedRun: true).Should().Be("Stopped after 2 rounds.");
        UniteHomeTree.ItemLine(run, isNestedRun: false).Should().Be("Stopped after 2 rounds. · Laptop");

        var runWithoutDate = Run("unitree_r1_a5_glute_bridge_20261209_221500", "b1", "Failed", default, where: "Laptop");
        runWithoutDate.UpdatedAt = null;
        UniteHomeTree.DisplayName(runWithoutDate, isNestedRun: true, TimeZoneInfo.Utc).Should().Be("Dec 9, 22:15 · Laptop");
    }

    [Fact]
    public void RunStatusResolve_MarksZeroPassFinishedRunsAsWarningNoPass()
    {
        var zeroPass = new Dictionary<string, bool> { ["nominal"] = false, ["push"] = false };
        var allPass = new Dictionary<string, bool> { ["nominal"] = true, ["push"] = true };
        var partialPass = new Dictionary<string, bool> { ["nominal"] = true, ["push"] = false };

        UniteRunStatus.Resolve(SessionStates.Finished, null, zeroPass).Should().Be(("No pass", "warn"));
        UniteRunStatus.Resolve(SessionStates.Finished, null, allPass).Should().Be(("Finished", "good"));
        UniteRunStatus.Resolve(SessionStates.Finished, null, partialPass).Should().Be(("Finished", "good"));
        UniteRunStatus.Resolve(SessionStates.Finished, null, new Dictionary<string, bool>()).Should().Be(("Finished", "good"));
        UniteRunStatus.Resolve(SessionStates.Running, 42.4, null).Should().Be(("Running · 42%", "info"));
        UniteRunStatus.Resolve(SessionStates.Failed, null, null).Should().Be(("Failed", "bad"));
        UniteRunStatus.Resolve(SessionStates.Stopped, null, null).Should().Be(("Stopped", "warn"));
    }
}
