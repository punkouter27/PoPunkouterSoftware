using System.Globalization;
using System.Text.RegularExpressions;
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

/// <summary>
/// Pure projection and ordering for UNITE Home's master-detail Radzen grid.
/// Parent rows include all created models (including newly imported/idle models with zero behaviors);
/// child rows under each model list in-progress trainings first, followed by complete behaviors
/// (consolidating Complete behaviours and published store brains).
/// </summary>
public static partial class UniteHomeTree
{
    public static bool IsCompleteBehaviour(UniteInventoryItemDto item) =>
        item.Category == UniteInventoryCategories.Behaviour
        && (UniteStages.HasPublished(item)
            || string.Equals(item.Status, "Complete", StringComparison.OrdinalIgnoreCase));

    public static bool IsPublishedStoreBrain(UniteInventoryItemDto item) =>
        item.Category == UniteInventoryCategories.Brain
        && item.InStore
        && !item.Status.StartsWith("Legacy", StringComparison.OrdinalIgnoreCase);

    public static bool IsInProgressItem(UniteInventoryItemDto item) =>
        (item.Category == UniteInventoryCategories.Training && UniteStages.IsTraining(item))
        || (item.Category == UniteInventoryCategories.Behaviour
            && (UniteStages.IsTraining(item)
                || string.Equals(item.Status, "In progress", StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.Status, "Not trained", StringComparison.OrdinalIgnoreCase)
                || item.Status.StartsWith("Failed", StringComparison.OrdinalIgnoreCase)));

    /// <summary>True when the behavior/brain has a finished trained policy that can be viewed in 3D (even if it failed some or all tests).</summary>
    public static bool CanWatchIn3D(UniteInventoryItemDto item) =>
        IsCompleteBehaviour(item)
        || IsPublishedStoreBrain(item)
        || (item.Category == UniteInventoryCategories.Behaviour
            && !UniteStages.IsTraining(item)
            && !string.IsNullOrWhiteSpace(PlayablePolicySha256(item)));

    /// <summary>True when the behavior passed all evaluated corners (100%) and has a candidate ready to mark Complete.</summary>
    public static bool IsReadyToComplete(UniteInventoryItemDto item) =>
        item.Category == UniteInventoryCategories.Behaviour
        && !IsCompleteBehaviour(item)
        && !UniteStages.IsTraining(item)
        && item.Corners.Count > 0
        && item.Corners.Values.All(pass => pass)
        && !string.IsNullOrWhiteSpace(item.PolicySha256)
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
            || UniteStages.IsTraining(item)
            || IsReadyToComplete(item))
        {
            return null;
        }

        var behId = item.BehaviourId;
        var expectedId = !string.IsNullOrWhiteSpace(behId) ? $"behaviour:{behId}" : null;

        bool MatchesQueue(FactoryQueueDto q) =>
            (!string.IsNullOrWhiteSpace(behId) && string.Equals(q.Behaviour, behId, StringComparison.OrdinalIgnoreCase))
            || (expectedId is not null && string.Equals(q.Id, expectedId, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(item.ModelId) && !string.IsNullOrWhiteSpace(item.Skill)
                && string.Equals(q.Creature, item.ModelId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(q.Skill, item.Skill, StringComparison.OrdinalIgnoreCase));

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
        && !UniteStages.IsTraining(item)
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
        if (queuePosition is null && !UniteStages.IsTraining(item) && LiveTrainingFor(item, factory) is null)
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

    /// <summary>Corner check ratio string (e.g. "8/10", "5/5"), or null when no corners have been evaluated yet.</summary>
    public static string? CornerScoreText(UniteInventoryItemDto item) =>
        item.Corners.Count > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{item.Corners.Count(kv => kv.Value)}/{item.Corners.Count}")
            : null;

    /// <summary>Short summary of failed checks next to corner dots (e.g. "failed: Slippery" or "3 failed").</summary>
    public static string? FailedChecksSummary(UniteInventoryItemDto item)
    {
        if (item.Corners.Count == 0)
            return null;
        var failed = item.Corners
            .Where(kv => !kv.Value)
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => GlobalBrainStore.CornerLabel(kv.Key, item.ModelId))
            .ToList();
        return failed.Count switch
        {
            0 => null,
            1 or 2 => $"failed: {string.Join(", ", failed)}",
            _ => $"{failed.Count} failed",
        };
    }

    /// <summary>
    /// Plain-language line under the status chip clarifying whether the previous run finished training 100%,
    /// whether a retry is running or queued, and what step the live run is on.
    /// </summary>
    public static string? StatusDetailLine(UniteInventoryItemDto item, int? queuePosition = null, FactoryStatusDto? factory = null)
    {
        if (item.Category != UniteInventoryCategories.Behaviour)
            return null;

        var score = CornerScoreText(item);
        if (IsCompleteBehaviour(item) || IsReadyToComplete(item))
            return score is not null ? $"Trained 100% · {score} checks passed" : "Trained 100% · complete";

        var live = LiveTrainingFor(item, factory);
        if (live is not null)
        {
            var step = live is { Iter: > 0 and var iter, Iters: > 0 and var total }
                ? string.Create(CultureInfo.InvariantCulture, $"step {iter:N0}/{total:N0}")
                : "starting up";
            return score is not null ? $"{step} · retrying ({score})" : step;
        }

        if (UniteStages.IsTraining(item))
            return score is not null ? $"Retrying ({score})" : "Training now";

        if (queuePosition is > 0)
            return score is not null ? $"Last run finished · retrying ({score})" : "Waiting to start";

        if (score is not null)
            return $"Last run finished · needs retry ({score})";

        return string.Equals(item.Status, "Not trained", StringComparison.OrdinalIgnoreCase)
            ? "Not trained yet"
            : null;
    }

    /// <summary>Matches an active factory training run to a UNITE Home behavior row by id or (model, skill).</summary>
    public static FactoryTrainingDto? LiveTrainingFor(UniteInventoryItemDto item, FactoryStatusDto? factory)
    {
        if (factory?.Training is not { Count: > 0 } runs)
            return null;
        return runs.FirstOrDefault(t =>
            (!string.IsNullOrWhiteSpace(item.BehaviourId) && string.Equals(t.Behaviour, item.BehaviourId, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(item.ModelId) && !string.IsNullOrWhiteSpace(item.Skill)
                && string.Equals(t.Creature, item.ModelId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(t.Skill, item.Skill, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Status chip label for UNITE Home child rows: training always shows a percentage (<c>Training · 42%</c>),
    /// while behavior test checks always show <c>X/Y</c> (<c>Ready · 5/5</c>, <c>Queued #1 · 8/10</c>, <c>Stopped · 8/10</c>).
    /// </summary>
    public static string StatusBadgeText(UniteInventoryItemDto item, int? queuePosition = null, FactoryStatusDto? factory = null)
    {
        if (IsReadyToComplete(item))
            return CornerScoreText(item) is { } readyScore ? $"Complete · {readyScore}" : "Complete";

        var live = LiveTrainingFor(item, factory);
        if (live is { Iter: { } iter, Iters: > 0 and var total })
        {
            var pct = (int)Math.Clamp(Math.Round(100.0 * iter / total), 0, 100);
            return string.Create(CultureInfo.InvariantCulture, $"Training · {pct}%");
        }
        if (UniteStages.IsTraining(item))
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

    /// <summary>Severity tone slug for UNITE Home child rows (green for ready, blue for training/queued).</summary>
    public static string StatusBadgeTone(UniteInventoryItemDto item, int? queuePosition = null, FactoryStatusDto? factory = null) =>
        IsReadyToComplete(item) ? "good"
        : LiveTrainingFor(item, factory) is not null || queuePosition is > 0 ? "info"
        : item.Tone;

    /// <summary>Completion percentage (0–100) for an in-progress behavior: evaluated corner pass rate, else live run progress, else 0.</summary>
    public static int CompletionPercent(UniteInventoryItemDto item)
    {
        if (item.Corners.Count > 0)
        {
            var passed = item.Corners.Count(kv => kv.Value);
            return (int)Math.Clamp(Math.Round(100.0 * passed / item.Corners.Count), 0, 100);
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
                .Where(i => i.Category == UniteInventoryCategories.Training && UniteStages.IsTraining(i))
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
                        continue;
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
        };
    }

    public static bool ForcesRunsOpen(string filter, string? search) =>
        string.Equals(filter, UniteInventoryCategories.Training, StringComparison.Ordinal)
        || !string.IsNullOrWhiteSpace(search);

    public static bool IsActiveRun(UniteInventoryItemDto item) =>
        item.Category == UniteInventoryCategories.Training
        && item.Status.StartsWith("Running", StringComparison.OrdinalIgnoreCase);

    public static List<UniteInventoryItemDto> OrderChildren(
        IReadOnlyList<UniteInventoryItemDto> items,
        string filter,
        string? search,
        IReadOnlySet<string> expandedBehaviours,
        string? pinnedRunId = null)
    {
        var ordered = new List<UniteInventoryItemDto>(items.Count);
        var behaviours = items.Where(i => i.Category == UniteInventoryCategories.Behaviour)
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var runsByBehaviour = items.Where(i => i.Category == UniteInventoryCategories.Training && !string.IsNullOrWhiteSpace(i.BehaviourId))
            .GroupBy(i => i.BehaviourId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.UpdatedAt).ToList(), StringComparer.Ordinal);
        var placedRuns = new HashSet<string>(StringComparer.Ordinal);
        var showRuns = ForcesRunsOpen(filter, search);

        foreach (var b in behaviours)
        {
            ordered.Add(b);
            if (runsByBehaviour.TryGetValue(b.BehaviourId, out var runs))
            {
                var showAll = showRuns || expandedBehaviours.Contains(b.BehaviourId);
                foreach (var r in runs)
                {
                    placedRuns.Add(r.Id);
                    if (showAll || string.Equals(r.Id, pinnedRunId, StringComparison.Ordinal))
                        ordered.Add(r);
                }
            }
        }

        ordered.AddRange(items.Where(i => i.Category == UniteInventoryCategories.Training && !placedRuns.Contains(i.Id))
            .OrderByDescending(i => i.UpdatedAt));
        ordered.AddRange(items.Where(i => i.Category == UniteInventoryCategories.Brain)
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase));
        ordered.AddRange(items.Where(i => i.Category is not (UniteInventoryCategories.Behaviour or UniteInventoryCategories.Training or UniteInventoryCategories.Brain)));
        return ordered;
    }

    public static string DisplayName(UniteInventoryItemDto item, bool isNestedRun, TimeZoneInfo? timeZone = null)
    {
        if (!isNestedRun)
            return item.Name;

        var stamp = FormatRunTimestamp(item, timeZone);
        if (stamp is null)
            return item.Id.Length > 0 ? item.Id : item.Name;

        return string.IsNullOrWhiteSpace(item.Where)
            ? stamp
            : $"{stamp} · {item.Where}";
    }

    /// <summary>The items that belong to no model in the inventory: deployed brains whose model is gone, orphan runs, AI skills.</summary>
    public static List<UniteInventoryItemDto> Unlinked(IReadOnlyCollection<UniteInventoryItemDto> items)
    {
        var models = items.Where(IsModel).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        return [.. items.Where(i => !IsModel(i) && (string.IsNullOrWhiteSpace(i.ModelId) || !models.Contains(i.ModelId)))];
    }

    private static bool IsModel(UniteInventoryItemDto item) =>
        item.Category is UniteInventoryCategories.Model or UniteInventoryCategories.GeneratedObject;

    public static string ItemLine(UniteInventoryItemDto item, bool isNestedRun, bool includeWhere = true)
    {
        var where = item.DeployedTo.Count > 0
            ? $"in {string.Join(", ", item.DeployedTo)}"
            : (isNestedRun || !includeWhere) ? "" : item.Where;
        return string.Join(" · ", new[] { item.Details, where }.Where(p => !string.IsNullOrWhiteSpace(p)));
    }

    private static string? FormatRunTimestamp(UniteInventoryItemDto item, TimeZoneInfo? timeZone)
    {
        if (item.UpdatedAt is { } when)
        {
            var local = TimeZoneInfo.ConvertTime(when, timeZone ?? TimeZoneInfo.Local);
            return local.ToString("MMM d, HH:mm", CultureInfo.InvariantCulture);
        }

        var match = RunIdTimestampRegex().Match(item.Id);
        if (match.Success && DateTime.TryParseExact(
                match.Groups[1].Value, "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return parsed.ToString("MMM d, HH:mm", CultureInfo.InvariantCulture);
        }

        return null;
    }

    [GeneratedRegex(@"_(\d{8}_\d{6})$")]
    private static partial Regex RunIdTimestampRegex();
}
