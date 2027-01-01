using System.Globalization;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>One parent model row on UNITE Home: every created model, with its in-progress and complete behaviors.</summary>
public sealed record HomeModelRow(
    UniteInventoryItemDto Model,
    List<UniteInventoryItemDto> CompleteBehaviours,
    List<UniteInventoryItemDto> InProgressItems)
{
    public string Id => Model.Id;
    public string Name => Model.Name;
    public int CompleteCount => CompleteBehaviours.Count;
    public int InProgressCount => InProgressItems.Count;
    public bool HasComplete => CompleteBehaviours.Count > 0;
    public bool HasInProgress => InProgressItems.Count > 0;
    public List<UniteInventoryItemDto> AllBehaviours { get; } = [.. InProgressItems, .. CompleteBehaviours];
}

/// <summary>Selectable model option for adding a behaviour.</summary>
public sealed record BehaviourModelOption(string Id, string Name, string? BodyType);

/// <summary>One behavior positioned in a model's visual inheritance tree (depth 0 = root/standalone, 1+ = child).</summary>
public sealed record BehaviourTreeNode(UniteInventoryItemDto Item, int Depth, bool HasChildren);

/// <summary>Actionable blocker or ready-to-act item surfaced in the UNITE Home "Needs Attention" banner.</summary>
public sealed record UniteAttentionItem(
    string Kind,
    string Tone,
    string Title,
    string Detail,
    string ActionLabel,
    string? Href = null,
    HomeModelRow? Model = null,
    UniteInventoryItemDto? Behaviour = null);

/// <summary>
/// Pure projection and ordering for UNITE Home's master-detail Radzen grid.
/// Parent rows include all created models (including newly imported/idle models with zero behaviors);
/// child rows under each model list in-progress trainings first, followed by complete behaviors
/// (consolidating Complete behaviours and published store brains).
/// </summary>
public static class UniteHomeTree
{
    /// <summary>True when a brain of this row is in the shared brain store.</summary>
    public static bool HasPublished(UniteInventoryItemDto item) => item.InStore || item.PublishedBrain.Length > 0;

    /// <summary>True when this inventory row represents an active training run.</summary>
    public static bool IsTraining(UniteInventoryItemDto item) =>
        item.Status.StartsWith("Training", StringComparison.OrdinalIgnoreCase)
        || item.Status.StartsWith("Running", StringComparison.OrdinalIgnoreCase);

    public static bool IsCompleteBehaviour(UniteInventoryItemDto item) =>
        item.Category == UniteInventoryCategories.Behaviour
        && !IsTraining(item)
        && !string.Equals(item.Status, "In progress", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(item.Status, "Not trained", StringComparison.OrdinalIgnoreCase)
        && !item.Status.StartsWith("Failed", StringComparison.OrdinalIgnoreCase)
        && (HasPublished(item)
            || string.Equals(item.Status, "Complete", StringComparison.OrdinalIgnoreCase));

    public static bool IsPublishedStoreBrain(UniteInventoryItemDto item) =>
        item.Category == UniteInventoryCategories.Brain
        && item.InStore
        && !item.Status.StartsWith("Legacy", StringComparison.OrdinalIgnoreCase);

    public static bool IsInProgressItem(UniteInventoryItemDto item) =>
        (item.Category == UniteInventoryCategories.Training && IsTraining(item))
        || (item.Category == UniteInventoryCategories.Behaviour
            && (IsTraining(item)
                || string.Equals(item.Status, "In progress", StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.Status, "Not trained", StringComparison.OrdinalIgnoreCase)
                || item.Status.StartsWith("Failed", StringComparison.OrdinalIgnoreCase)));

    /// <summary>True when the behavior/brain has a finished trained policy that can be viewed in 3D (even if it failed some or all tests).</summary>
    public static bool CanWatchIn3D(UniteInventoryItemDto item) =>
        IsCompleteBehaviour(item)
        || IsPublishedStoreBrain(item)
        || (item.Category == UniteInventoryCategories.Behaviour
            && !IsTraining(item)
            && !string.IsNullOrWhiteSpace(PlayablePolicySha256(item)));

    /// <summary>True when the behavior passed all mandatory evaluated corners (10/10 for R1, 5/5 mandatory for non-R1) and has a fresh (unpublished) candidate ready to mark Complete.</summary>
    public static bool IsReadyToComplete(UniteInventoryItemDto item) =>
        item.Category == UniteInventoryCategories.Behaviour
        && !IsCompleteBehaviour(item)
        && !IsTraining(item)
        && item.Corners.Count > 0
        && UniteCorners.AllMandatoryPassed(item.ModelId, item.Corners, item.Skill)
        && !string.IsNullOrWhiteSpace(item.PolicySha256)
        && (string.IsNullOrWhiteSpace(item.PublishedSha256)
            || !string.Equals(item.PolicySha256, item.PublishedSha256, StringComparison.OrdinalIgnoreCase))
        && !string.IsNullOrWhiteSpace(item.BehaviourId);

    /// <summary>
    /// 1-based position in the Software Factory's waiting queue (1 = next to start), or null when not queued.
    /// Falls back to <c>priorities.json</c> immediately after a Restart click before the next cycle rewrites <c>status.json</c>.
    /// </summary>
    public static int? QueuePosition(UniteInventoryItemDto item, FactoryStatusDto? factory)
    {
        if (factory is null
            || item.Category != UniteInventoryCategories.Behaviour
            || IsCompleteBehaviour(item)
            || IsTraining(item)
            || IsReadyToComplete(item))
        {
            return null;
        }

        var behId = item.BehaviourId;
        var expectedId = !string.IsNullOrWhiteSpace(behId) ? $"behaviour:{behId}" : null;

        bool MatchesQueue(FactoryQueueDto q)
        {
            if (!string.IsNullOrWhiteSpace(behId) && !string.IsNullOrWhiteSpace(q.Behaviour))
                return string.Equals(q.Behaviour, behId, StringComparison.OrdinalIgnoreCase);
            if (expectedId is not null && string.Equals(q.Id, expectedId, StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.IsNullOrWhiteSpace(q.Behaviour))
                return false;
            return !string.IsNullOrWhiteSpace(item.ModelId) && !string.IsNullOrWhiteSpace(item.Skill)
                && string.Equals(q.Creature, item.ModelId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(q.Skill, item.Skill, StringComparison.OrdinalIgnoreCase);
        }

        var rank = 0;
        var seenInQueue = false;
        foreach (var q in factory.Queue)
        {
            var matched = MatchesQueue(q);
            if (matched)
                seenInQueue = true;
            if (q.Status is not (null or "" or "queued"))
                continue;
            rank++;
            if (matched)
                return rank;
        }

        // If the factory explicitly lists this behavior as gave_up/blocked/training, never treat stale priorities.json entries as queued.
        if (seenInQueue)
            return null;

        if (expectedId is not null && factory.Priorities?.Order is { Count: > 0 } order)
        {
            var idx = order.FindIndex(id => string.Equals(id, expectedId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
                return idx + 1;
        }

        return null;
    }

    /// <summary>True when a behavior is incomplete, not actively running, not 100% ready, and not already #1 in the queue.</summary>
    public static bool CanStartOrRestart(UniteInventoryItemDto item, int? queuePosition = null) =>
        item.Category == UniteInventoryCategories.Behaviour
        && !IsCompleteBehaviour(item)
        && !IsTraining(item)
        && !IsReadyToComplete(item)
        && queuePosition != 1
        && !string.Equals(item.Status, "Retired", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(item.BehaviourId);

    /// <summary>
    /// Software Factory link for a queued or actively training behavior so clicking its status chip jumps straight to
    /// <c>/global/factory</c> and highlights that exact training row.
    /// </summary>
    public static string? FactoryLink(UniteInventoryItemDto item, int? queuePosition = null, FactoryStatusDto? factory = null)
    {
        if (queuePosition is null && !IsTraining(item) && LiveTrainingFor(item, factory) is null)
            return null;
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(item.BehaviourId))
            parts.Add($"behaviour={Uri.EscapeDataString(item.BehaviourId)}");
        if (!string.IsNullOrWhiteSpace(item.ModelId))
            parts.Add($"model={Uri.EscapeDataString(item.ModelId)}");
        if (!string.IsNullOrWhiteSpace(item.Skill))
            parts.Add($"skill={Uri.EscapeDataString(item.Skill)}");
        return parts.Count > 0 ? $"/global/factory?{string.Join('&', parts)}" : "/global/factory";
    }

    /// <summary>Action button text for a stopped/untrained behavior: "Start" before any eval/failure, else "Restart".</summary>
    public static string StartButtonLabel(UniteInventoryItemDto item) =>
        string.Equals(item.Status, "Not trained", StringComparison.OrdinalIgnoreCase)
        || (item.Corners.Count == 0 && !item.Status.StartsWith("Failed", StringComparison.OrdinalIgnoreCase))
            ? "Start"
            : "Restart";

    /// <summary>Corner check ratio string (e.g. "8/10", "5/5", or "5/5 (+3/5 opt)"), or null when no corners have been evaluated yet.</summary>
    public static string? CornerScoreText(UniteInventoryItemDto item)
    {
        if (item.Corners.Count == 0)
            return null;
        var (mandatory, optional) = UniteCorners.Split(item.ModelId, item.Corners, item.Skill);
        var reqPass = mandatory.Count(kv => kv.Value);
        if (optional.Count == 0)
            return string.Create(CultureInfo.InvariantCulture, $"{reqPass}/{mandatory.Count}");
        var optPass = optional.Count(kv => kv.Value);
        return string.Create(CultureInfo.InvariantCulture, $"{reqPass}/{mandatory.Count} (+{optPass}/{optional.Count} opt)");
    }

    /// <summary>Bonus hardening check score string (e.g. "+4/5 bonus"), or null when no bonus checks exist.</summary>
    public static string? BonusScoreText(UniteInventoryItemDto item) =>
        item.BonusCorners.Count > 0
            ? string.Create(CultureInfo.InvariantCulture, $"+{item.BonusCorners.Count(kv => kv.Value)}/{item.BonusCorners.Count} bonus")
            : null;

    /// <summary>Canonical display order for the 5 bonus hardening checks.</summary>
    public static IReadOnlyList<string> BonusCornerOrder { get; } =
        ["shove_hard", "shove_rapid", "tip_knock", "slip_shove", "rough_slope_shove"];

    public static IEnumerable<KeyValuePair<string, bool>> OrderedBonusCorners(IReadOnlyDictionary<string, bool> bonus) =>
        bonus.OrderBy(kv =>
        {
            for (var i = 0; i < BonusCornerOrder.Count; i++)
            {
                if (string.Equals(BonusCornerOrder[i], kv.Key, StringComparison.Ordinal))
                    return i;
            }
            return BonusCornerOrder.Count;
        }).ThenBy(kv => kv.Key, StringComparer.Ordinal);

    /// <summary>Short summary of failed mandatory checks next to corner dots (optional failures never block Complete).</summary>
    public static string? FailedChecksSummary(UniteInventoryItemDto item)
    {
        if (item.Corners.Count == 0)
            return null;
        var (mandatory, _) = UniteCorners.Split(item.ModelId, item.Corners, item.Skill);
        var failed = mandatory
            .Where(kv => !kv.Value)
            .Select(kv => GlobalBrainStore.CornerLabel(kv.Key, item.ModelId))
            .ToList();
        return failed.Count switch
        {
            0 => null,
            1 or 2 => $"failed: {string.Join(", ", failed)}",
            _ => $"{failed.Count} failed",
        };
    }

    /// <summary>A training run stuck at 0/null iterations for at least 15 minutes is flagged as Stalled.</summary>
    public const double StallThresholdSeconds = 900.0;

    /// <summary>True when a factory training run has stayed in "starting" with no completed iterations for >= 15 minutes.</summary>
    public static bool IsStalledRun(FactoryTrainingDto? run) =>
        run is not null
        && (run.Iter is null or <= 0)
        && (run.ElapsedS ?? 0) >= StallThresholdSeconds;

    /// <summary>All active factory runs currently stalled in startup (>= 15 min without completing iteration 1).</summary>
    public static List<FactoryTrainingDto> AllStalledRuns(FactoryStatusDto? factory) =>
        factory?.Training is { Count: > 0 } runs
            ? [.. runs.Where(IsStalledRun).OrderByDescending(r => r.ElapsedS ?? 0)]
            : [];

    /// <summary>
    /// Plain-language line under the status chip clarifying whether the previous run finished training 100%,
    /// whether a retry is running or queued, and what step the live run is on.
    /// </summary>
    public static string? StatusDetailLine(UniteInventoryItemDto item, int? queuePosition = null, FactoryStatusDto? factory = null, bool showTechnical = true)
    {
        if (item.Category != UniteInventoryCategories.Behaviour)
            return null;

        var score = CornerScoreText(item);
        if (IsCompleteBehaviour(item) || IsReadyToComplete(item))
        {
            var bonus = BonusScoreText(item);
            if (!showTechnical)
                return bonus is not null ? $"Passed {score ?? "all"} · {bonus}" : (score is not null ? $"Passed {score} checks" : "Complete");
            if (score is not null)
                return bonus is not null ? $"Trained 100% · {score} checks passed · {bonus}" : $"Trained 100% · {score} checks passed";
            return bonus is not null ? $"Trained 100% · complete · {bonus}" : "Trained 100% · complete";
        }

        var live = LiveTrainingFor(item, factory);
        if (live is not null)
        {
            if (IsStalledRun(live))
                return $"Stuck in startup for {UnitePlainText.FormatElapsed(live.ElapsedS ?? 0)}";
            var step = live is { Iter: > 0 and var iter, Iters: > 0 and var total }
                ? (showTechnical
                    ? string.Create(CultureInfo.InvariantCulture, $"step {iter:N0}/{total:N0}")
                    : string.Create(CultureInfo.InvariantCulture, $"{(int)Math.Clamp(Math.Round(100.0 * iter / total), 0, 100)}% complete"))
                : "starting up";
            return score is not null ? $"{step} · retrying ({score})" : step;
        }

        if (IsTraining(item))
            return score is not null ? $"Retrying ({score})" : "Training now";

        if (queuePosition is > 0)
            return score is not null
                ? (showTechnical ? $"Last run finished · retrying ({score})" : $"Queued · last run {score}")
                : "Waiting to start";

        if (score is not null)
            return showTechnical ? $"Last run finished · needs retry ({score})" : $"Needs retry ({score})";

        return string.Equals(item.Status, "Not trained", StringComparison.OrdinalIgnoreCase)
            ? "Click Start to queue"
            : null;
    }

    /// <summary>
    /// Matches the most informative active factory training run to a UNITE Home behavior row:
    /// always prefers an actively progressing run (<c>Iter &gt; 0</c>) over a stalled startup run so stale or stuck attempts
    /// never hide live progress.
    /// </summary>
    public static FactoryTrainingDto? LiveTrainingFor(UniteInventoryItemDto item, FactoryStatusDto? factory)
    {
        if (factory?.Training is not { Count: > 0 } runs)
            return null;
        return runs
            .Where(t =>
                (!string.IsNullOrWhiteSpace(item.BehaviourId) && string.Equals(t.Behaviour, item.BehaviourId, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(item.ModelId) && !string.IsNullOrWhiteSpace(item.Skill)
                    && string.Equals(t.Creature, item.ModelId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(t.Skill, item.Skill, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(t => t.Iter is > 0)
            .ThenByDescending(t => !IsStalledRun(t))
            .ThenByDescending(t => t.Iter ?? -1)
            .ThenByDescending(t => t.StartedAt ?? DateTimeOffset.MinValue)
            .FirstOrDefault();
    }

    /// <summary>
    /// Status chip label for UNITE Home child rows: training always shows the active run's percentage (<c>Training · 58%</c>)
    /// or <c>Stalled · 1h 30m</c> when stuck in startup, while evaluated rows show <c>X/Y</c>.
    /// </summary>
    public static string StatusBadgeText(UniteInventoryItemDto item, int? queuePosition = null, FactoryStatusDto? factory = null)
    {
        if (IsReadyToComplete(item))
            return CornerScoreText(item) is { } readyScore ? $"Complete · {readyScore}" : "Complete";

        var live = LiveTrainingFor(item, factory);
        if (live is not null)
        {
            if (IsStalledRun(live))
                return $"Stalled · {UnitePlainText.FormatElapsed(live.ElapsedS ?? 0)}";
            if (live is { Iter: > 0 and var iter, Iters: > 0 and var total })
            {
                var pct = (int)Math.Clamp(Math.Round(100.0 * iter / total), 0, 100);
                return string.Create(CultureInfo.InvariantCulture, $"Training · {pct}%");
            }
            return "Training · starting";
        }
        if (IsTraining(item))
        {
            if (item.ProgressPercent is { } p && !double.IsNaN(p) && !double.IsInfinity(p))
            {
                var pct = (int)Math.Clamp(Math.Round(p), 0, 100);
                return string.Create(CultureInfo.InvariantCulture, $"Training · {pct}%");
            }
            return item.Status;
        }

        if (queuePosition is > 0 and var pos)
        {
            return CornerScoreText(item) is { } score
                ? string.Create(CultureInfo.InvariantCulture, $"Queued #{pos} · {score}")
                : string.Create(CultureInfo.InvariantCulture, $"Queued #{pos}");
        }

        if (string.Equals(item.Status, "In progress", StringComparison.OrdinalIgnoreCase))
        {
            if (CornerScoreText(item) is { } score)
                return $"Stopped · {score}";
            if (item.ProgressPercent is { } p && !double.IsNaN(p) && !double.IsInfinity(p))
                return string.Create(CultureInfo.InvariantCulture, $"Stopped · {(int)Math.Clamp(Math.Round(p), 0, 100)}%");
            return "Stopped";
        }

        return item.Status;
    }

    /// <summary>Severity tone slug for UNITE Home child rows (green for ready, warn for stalled, blue for active training/queued).</summary>
    public static string StatusBadgeTone(UniteInventoryItemDto item, int? queuePosition = null, FactoryStatusDto? factory = null)
    {
        if (IsReadyToComplete(item))
            return "good";
        var live = LiveTrainingFor(item, factory);
        if (live is not null)
            return IsStalledRun(live) ? "warn" : "info";
        if (queuePosition is > 0)
            return "info";
        return item.Tone;
    }

    /// <summary>
    /// Orders a model's behaviors into an inheritance tree (root base skills -> child skills -> grandchildren,
    /// followed by standalone / posture / from-scratch behaviors) so lineage is immediately scannable.
    /// </summary>
    public static List<BehaviourTreeNode> BuildBehaviourTree(IReadOnlyList<UniteInventoryItemDto> behaviours)
    {
        if (behaviours.Count == 0)
            return [];

        var childrenByParentId = new Dictionary<string, List<UniteInventoryItemDto>>(StringComparer.OrdinalIgnoreCase);
        var hasResolvedParent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var child in behaviours)
        {
            if (child.BaseBehaviours.Count == 0)
                continue;
            var directParentLabel = child.BaseBehaviours[^1].Trim();
            var parentSlug = directParentLabel.ToLowerInvariant().Replace(' ', '_');
            var parent = behaviours.FirstOrDefault(p =>
                !string.Equals(p.Id, child.Id, StringComparison.OrdinalIgnoreCase)
                && (string.Equals(p.Name, directParentLabel, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.Skill, parentSlug, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.Skill?.Replace('_', ' '), directParentLabel, StringComparison.OrdinalIgnoreCase)));
            if (parent is null)
                continue;
            if (!childrenByParentId.TryGetValue(parent.Id, out var list))
                childrenByParentId[parent.Id] = list = [];
            list.Add(child);
            hasResolvedParent.Add(child.Id);
        }

        int RootRank(UniteInventoryItemDto b)
        {
            var hasKids = childrenByParentId.TryGetValue(b.Id, out var kids) && kids.Count > 0;
            if (hasKids || b.IsBaseSkill)
                return 0;
            if (IsTraining(b) || IsInProgressItem(b))
                return 1;
            if (b.BaseBehaviours.Count > 0)
                return 2;
            return 3;
        }

        var roots = behaviours
            .Where(b => !hasResolvedParent.Contains(b.Id))
            .OrderBy(RootRank)
            .ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var result = new List<BehaviourTreeNode>(behaviours.Count);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Visit(UniteInventoryItemDto node, int depth)
        {
            if (!visited.Add(node.Id))
                return;
            var kids = childrenByParentId.TryGetValue(node.Id, out var list)
                ? list.OrderByDescending(k => childrenByParentId.ContainsKey(k.Id) || k.IsBaseSkill)
                      .ThenBy(k => k.Name, StringComparer.OrdinalIgnoreCase)
                      .ToList()
                : [];
            result.Add(new BehaviourTreeNode(node, Math.Min(depth, 4), kids.Count > 0));
            if (depth < 4)
            {
                foreach (var k in kids)
                    Visit(k, depth + 1);
            }
        }

        foreach (var root in roots)
            Visit(root, 0);

        // Safety net for any cycle: append unvisited items at depth 0.
        foreach (var item in behaviours)
        {
            if (visited.Add(item.Id))
                result.Add(new BehaviourTreeNode(item, 0, false));
        }

        return result;
    }

    /// <summary>Collects actionable items for the UNITE Home "Needs Attention" strip (stalled runs, ready-to-complete behaviors, cloud meshes ahead of local).</summary>
    public static List<UniteAttentionItem> BuildAttentionItems(
        IReadOnlyList<HomeModelRow> models,
        FactoryStatusDto? factory,
        bool isLocalPc)
    {
        var items = new List<UniteAttentionItem>();

        foreach (var stalled in AllStalledRuns(factory))
        {
            var creature = UniteStepper.ModelName(stalled.Creature ?? "");
            var skill = !string.IsNullOrWhiteSpace(stalled.Skill)
                ? BehaviourInheritance.FormatSkillLabel(stalled.Skill)
                : (stalled.Behaviour ?? "Training run");
            var hasNewerActive = factory?.Training.Any(other =>
                !string.Equals(other.RunId, stalled.RunId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(other.Creature, stalled.Creature, StringComparison.OrdinalIgnoreCase)
                && string.Equals(other.Skill, stalled.Skill, StringComparison.OrdinalIgnoreCase)
                && other.Iter is > 0) == true;
            var detail = hasNewerActive
                ? $"Old attempt stuck {UnitePlainText.FormatElapsed(stalled.ElapsedS ?? 0)} in starting (newer attempt is active)"
                : $"Stuck in starting for {UnitePlainText.FormatElapsed(stalled.ElapsedS ?? 0)} with 0 iterations";
            var href = $"/global/factory?model={Uri.EscapeDataString(stalled.Creature ?? "")}&skill={Uri.EscapeDataString(stalled.Skill ?? "")}";
            items.Add(new UniteAttentionItem(
                "stalled",
                "warn",
                $"Stalled run: {creature} · {skill}",
                detail,
                "Open Factory",
                Href: href));
        }

        foreach (var model in models)
        {
            foreach (var beh in model.AllBehaviours.Where(b => IsReadyToComplete(b) && !IsCompleteBehaviour(b)))
            {
                var score = CornerScoreText(beh) ?? "all";
                items.Add(new UniteAttentionItem(
                    "complete",
                    "good",
                    $"Ready to complete: {model.Name} · {beh.Name}",
                    $"Passed {score} required checks — ready to publish and export",
                    "Mark Complete",
                    Model: model,
                    Behaviour: beh));
            }

            if (isLocalPc && model.Model.CloudMeshAhead)
            {
                var lv = model.Model.MeshDetailLevel;
                items.Add(new UniteAttentionItem(
                    "sync-mesh",
                    "info",
                    $"Cloud mesh ahead: {model.Name}",
                    $"Mesh Lv {lv} was refined on Azure and can be synced into your local repo",
                    $"Sync Lv{lv}",
                    Model: model));
            }
        }

        return items;
    }

    /// <summary>Completion percentage (0–100) for an in-progress behavior: mandatory corner pass rate, else live run progress, else 0.</summary>
    public static int CompletionPercent(UniteInventoryItemDto item)
    {
        if (item.Corners.Count > 0)
        {
            var (mandatory, _) = UniteCorners.Split(item.ModelId, item.Corners, item.Skill);
            if (mandatory.Count > 0)
            {
                var passed = mandatory.Count(kv => kv.Value);
                return (int)Math.Clamp(Math.Round(100.0 * passed / mandatory.Count), 0, 100);
            }
        }

        if (item.ProgressPercent is { } p && !double.IsNaN(p) && !double.IsInfinity(p))
            return (int)Math.Clamp(Math.Round(p), 0, 100);

        return 0;
    }

    /// <summary>
    /// Where/how a behavior is being trained (e.g. <c>Google Colab</c>, <c>Google Cloud</c>, <c>Laptop</c>),
    /// shown beneath the status badge on UNITE Home when available.
    /// </summary>
    public static string StatusTargetText(UniteInventoryItemDto item, FactoryStatusDto? factory = null)
    {
        if (LiveTrainingFor(item, factory) is { Device: { Length: > 0 } liveDevice })
            return TrainingTargets.DeviceLabel(liveDevice);
        if (!string.IsNullOrWhiteSpace(item.Where))
            return TrainingTargets.DeviceLabel(item.Where);
        if (!string.IsNullOrWhiteSpace(item.TrainingTarget))
            return TrainingTargets.Describe(item.TrainingTarget, item.Id);
        return "";
    }

    /// <summary>Policy hash to play for a complete behavior or brain (prefers its published brain hash).</summary>
    public static string PlayablePolicySha256(UniteInventoryItemDto item) =>
        !string.IsNullOrWhiteSpace(item.PublishedSha256) ? item.PublishedSha256 : item.PolicySha256;

    /// <summary>
    /// Builds the Home model rows: every created model (including newly imported/idle models with 0 complete behaviors
    /// and 0 active runs). Under each model, only complete behaviors are listed (deduplicated against matching store
    /// brains so each skill/brain appears once).
    /// </summary>
    public static List<HomeModelRow> BuildHomeModels(
        IReadOnlyList<UniteInventoryItemDto> items,
        IReadOnlyList<FactoryTrainingDto>? factoryTraining = null)
    {
        var models = items
            .Where(IsModel)
            .ToList();
        var nonModels = items
            .Where(i => !IsModel(i))
            .ToList();

        var rows = new List<HomeModelRow>(models.Count);
        foreach (var model in models)
        {
            var own = nonModels
                .Where(i => string.Equals(i.ModelId, model.Id, StringComparison.Ordinal))
                .ToList();

            var complete = new List<UniteInventoryItemDto>();
            var coveredBrainNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var coveredShas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var beh in own.Where(i => IsCompleteBehaviour(i) || IsReadyToComplete(i)).OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
            {
                complete.Add(beh);
                if (!string.IsNullOrWhiteSpace(beh.PublishedBrain))
                    coveredBrainNames.Add(beh.PublishedBrain);
                if (!string.IsNullOrWhiteSpace(beh.PublishedSha256))
                    coveredShas.Add(beh.PublishedSha256);
                if (!string.IsNullOrWhiteSpace(beh.PolicySha256))
                    coveredShas.Add(beh.PolicySha256);
            }

            foreach (var brain in own.Where(IsPublishedStoreBrain).OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
            {
                var dupByName = !string.IsNullOrWhiteSpace(brain.Name) && coveredBrainNames.Contains(brain.Name);
                var dupBySha = !string.IsNullOrWhiteSpace(brain.PolicySha256) && coveredShas.Contains(brain.PolicySha256);
                if (dupByName || dupBySha)
                    continue;
                complete.Add(brain);
                if (!string.IsNullOrWhiteSpace(brain.Name))
                    coveredBrainNames.Add(brain.Name);
                if (!string.IsNullOrWhiteSpace(brain.PolicySha256))
                    coveredShas.Add(brain.PolicySha256);
            }

            complete.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

            var activeTrainingBehaviourIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var completeBehaviourIds = complete
                .Select(c => !string.IsNullOrWhiteSpace(c.BehaviourId) ? c.BehaviourId : c.Id)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var inProgress = new List<UniteInventoryItemDto>();

            foreach (var run in own
                .Where(i => i.Category == UniteInventoryCategories.Training && IsTraining(i))
                .OrderByDescending(i => i.UpdatedAt)
                .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
            {
                inProgress.Add(run);
                if (!string.IsNullOrWhiteSpace(run.BehaviourId))
                    activeTrainingBehaviourIds.Add(run.BehaviourId);
            }

            foreach (var beh in own
                .Where(i => i.Category == UniteInventoryCategories.Behaviour && IsInProgressItem(i))
                .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
            {
                var key = !string.IsNullOrWhiteSpace(beh.BehaviourId) ? beh.BehaviourId : beh.Id;
                if (completeBehaviourIds.Contains(key))
                    continue;
                if (string.IsNullOrWhiteSpace(key) || activeTrainingBehaviourIds.Add(key))
                    inProgress.Add(beh);
            }

            if (factoryTraining is { Count: > 0 })
            {
                foreach (var ft in factoryTraining.Where(t => string.Equals(t.Creature, model.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    if (!string.IsNullOrWhiteSpace(ft.Behaviour) && !activeTrainingBehaviourIds.Add(ft.Behaviour))
                    {
                        if (ft.BaseBehaviours.Count > 0)
                        {
                            var existing = inProgress.FirstOrDefault(i =>
                                string.Equals(i.BehaviourId, ft.Behaviour, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(i.Id, ft.Behaviour, StringComparison.OrdinalIgnoreCase));
                            if (existing is not null && existing.BaseBehaviours.Count == 0)
                                existing.BaseBehaviours = [.. ft.BaseBehaviours];
                        }
                        continue;
                    }
                    inProgress.Add(FactoryTrainingToItem(model.Id, ft));
                }
            }

            rows.Add(new HomeModelRow(model, complete, inProgress));
        }

        return rows;
    }

    private static UniteInventoryItemDto FactoryTrainingToItem(string modelId, FactoryTrainingDto ft)
    {
        var row = TrainingNowRow.From(ft);
        var pct = row.Percent;
        var status = pct is { } p ? $"Training · {p}%" : "Training";
        return new UniteInventoryItemDto
        {
            Category = UniteInventoryCategories.Training,
            Id = !string.IsNullOrWhiteSpace(ft.RunId) ? ft.RunId : (!string.IsNullOrWhiteSpace(ft.Behaviour) ? ft.Behaviour : $"{modelId}_{ft.Skill}"),
            BehaviourId = ft.Behaviour ?? "",
            ModelId = modelId,
            Name = !string.IsNullOrWhiteSpace(ft.Skill) ? ft.Skill.Replace('_', ' ') : row.Title,
            Skill = ft.Skill ?? "",
            Status = status,
            Tone = "info",
            Details = string.Join(" · ", row.Facts),
            Where = !string.IsNullOrWhiteSpace(ft.Device) ? TrainingTargets.DeviceLabel(ft.Device) : "Factory",
            BaseBehaviours = [.. ft.BaseBehaviours],
        };
    }

    public static bool IsActiveRun(UniteInventoryItemDto item) =>
        item.Category == UniteInventoryCategories.Training
        && item.Status.StartsWith("Running", StringComparison.OrdinalIgnoreCase);

    private static bool IsModel(UniteInventoryItemDto item) =>
        item.Category is UniteInventoryCategories.Model or UniteInventoryCategories.GeneratedObject;

    public static string ItemLine(UniteInventoryItemDto item, bool isNestedRun, bool includeWhere = true)
    {
        var where = item.DeployedTo.Count > 0
            ? $"in {string.Join(", ", item.DeployedTo)}"
            : (isNestedRun || !includeWhere) ? "" : item.Where;
        return string.Join(" · ", new[] { item.Details, where }.Where(p => !string.IsNullOrWhiteSpace(p)));
    }
}
