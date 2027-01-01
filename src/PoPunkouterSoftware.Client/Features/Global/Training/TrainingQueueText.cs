using System.Globalization;
using System.Text.RegularExpressions;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>
/// The words of the Training page's queue (owner, 2026-12-16): every row names its model, says when and where it
/// should start, and one line says why nothing is starting yet. Times are the viewer's local time.
/// </summary>
public static partial class TrainingQueueText
{
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    [GeneratedRegex(@"\s*\((?:factory[\s_][^\)]*\d{8}[\s_]\d{6}|[a-z0-9_]+_\d{8}_\d{6})\)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingRunIdRegex();

    /// <summary>Removes trailing internal run IDs like "(factory colab go2 bow play 20261227 211150)" from display titles.</summary>
    public static string StripRunId(string? title) =>
        string.IsNullOrWhiteSpace(title) ? "" : TrailingRunIdRegex().Replace(title, "").Trim();

    public static bool IsModel(FactoryQueueDto q) =>
        string.Equals(q.Kind, "model", StringComparison.OrdinalIgnoreCase)
        || string.Equals(q.Kind, "audience", StringComparison.OrdinalIgnoreCase)
        || (q.Id?.StartsWith("request:", StringComparison.OrdinalIgnoreCase) == true);

    public static string TypeLabel(FactoryQueueDto q) => IsModel(q) ? "Model" : "Behavior";

    public static StatusTone TypeTone(FactoryQueueDto q) => IsModel(q) ? StatusTone.Info : StatusTone.Muted;

    public static string? RequestId(FactoryQueueDto q) =>
        q.Id is { Length: > 8 } id && id.StartsWith("request:", StringComparison.OrdinalIgnoreCase)
            ? id["request:".Length..]
            : null;

    public static string Model(FactoryQueueDto q)
    {
        if (!string.IsNullOrWhiteSpace(q.Creature))
            return UniteStepper.ModelName(q.Creature);

        var title = q.Title ?? "";
        var sepIdx = title.IndexOf(" · ", StringComparison.Ordinal);
        if (sepIdx > 0)
            return title[..sepIdx].Trim();
        var colonIdx = title.IndexOf(": ", StringComparison.Ordinal);
        if (colonIdx > 0)
            return UniteStepper.ModelName(title[..colonIdx].Trim());

        var rawId = q.Behaviour;
        if (string.IsNullOrWhiteSpace(rawId) && q.Id is { Length: > 0 } id)
        {
            if (id.StartsWith("behaviour:", StringComparison.OrdinalIgnoreCase))
                rawId = id["behaviour:".Length..];
            else if (id.StartsWith("every:", StringComparison.OrdinalIgnoreCase))
                rawId = id["every:".Length..].Split('-', 2)[0];
        }
        if (!string.IsNullOrWhiteSpace(rawId))
        {
            if (!string.IsNullOrWhiteSpace(q.Skill))
            {
                var suffix = "_" + q.Skill;
                if (rawId.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && rawId.Length > suffix.Length)
                    return UniteStepper.ModelName(rawId[..^suffix.Length]);
            }
            var parts = rawId.Split('_', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
                return UniteStepper.ModelName(string.Join('_', parts[..^1]));
        }
        return "—";
    }

    /// <summary>The behaviour's own name: "Kim: stand" is "stand" in Kim's row, with raw run IDs stripped.</summary>
    public static string Behaviour(FactoryQueueDto q)
    {
        var title = StripRunId(q.Title ?? q.Behaviour ?? q.Skill ?? q.Id ?? "item");
        if (!string.IsNullOrWhiteSpace(q.Creature))
        {
            var model = UniteStepper.ModelName(q.Creature);
            foreach (var prefix in new[] { model + ": ", model + " · ", q.Creature + ": " })
            {
                if (title.Length > prefix.Length && title.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    var rest = title[prefix.Length..].Replace('_', ' ');
                    return char.ToUpperInvariant(rest[0]) + rest[1..];
                }
            }
        }
        var dot = title.IndexOf(" · ", StringComparison.Ordinal);
        if (dot > 0 && string.IsNullOrWhiteSpace(q.Creature))
        {
            var rest = title[(dot + 3)..].Replace('_', ' ');
            return rest.Length > 0 ? char.ToUpperInvariant(rest[0]) + rest[1..] : title;
        }
        return title.Replace('_', ' ');
    }

    /// <summary>"Kick (Kim)" for sentences.</summary>
    public static string Name(FactoryQueueDto q) => $"{Behaviour(q)} ({Model(q)})";

    public static string LaneLabel(string? lane) => lane switch
    {
        "laptop_gpu" or "laptop_cpu" or "laptop" => "This laptop (GPU)",
        "colab_gpu" => "Google Colab",
        "cloud" => "Google Cloud",
        null or "" => "—",
        _ => lane,
    };

    /// <summary>"11:35 PM", "1:05 AM tomorrow" or "9:00 AM, Dec 19", in local time.</summary>
    public static string Clock(DateTimeOffset when, DateTimeOffset now)
    {
        var local = when.ToLocalTime();
        var days = (local.Date - now.ToLocalTime().Date).Days;
        var time = local.ToString("h:mm tt", Us);
        return days switch
        {
            0 => time,
            1 => time + " tomorrow",
            _ => time + local.ToString(", MMM d", Us),
        };
    }

    private static bool IsFullScore(string? scoreText)
    {
        if (string.IsNullOrWhiteSpace(scoreText))
            return false;
        var parts = scoreText.Split('/');
        return parts.Length == 2
            && int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var passed)
            && int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var total)
            && total > 0 && passed >= total;
    }

    /// <summary>
    /// Status badge text: active training shows its progress percentage (<c>Training now · 42%</c>,
    /// or <c>Hardening · 62%</c> when already passing all checks), while queued/waiting rows show their best score (<c>Next · 8/10</c>).
    /// </summary>
    public static string StatusLabel(FactoryQueueDto q, IReadOnlyDictionary<string, FactoryQueueDto> byId, bool isNext,
        int? trainingPercent = null, string? scoreText = null, bool isLiveTraining = false)
    {
        var isTraining = isLiveTraining || q.Status == "training";
        var label = q switch
        {
            { Status: "building" } => "Building",
            _ when isTraining && IsFullScore(scoreText) => "Hardening",
            _ when isTraining => "Training now",
            _ when IsModel(q) => isNext ? "Next to create" : "Needs model",
            { WaitingFor: { } parent } => byId.TryGetValue(parent, out var p) ? $"Waits for {Behaviour(p)}" : "Waits for another item",
            _ when isNext => "Next",
            _ => "Waiting",
        };
        if (IsModel(q))
            return label;
        if (isTraining)
            return trainingPercent is { } pct ? $"{label} · {pct}%" : $"{label} · starting";
        return !string.IsNullOrWhiteSpace(scoreText) ? $"{label} · {scoreText}" : label;
    }

    public static StatusTone Tone(FactoryQueueDto q, bool isNext, bool isLiveTraining = false) => q switch
    {
        { Status: "building" or "training" } => StatusTone.Info,
        _ when isLiveTraining => StatusTone.Info,
        _ when IsModel(q) => isNext ? StatusTone.Good : StatusTone.Warn,
        { WaitingFor: not null } => StatusTone.Muted,
        _ when isNext => StatusTone.Good,
        _ => StatusTone.Muted,
    };

    /// <summary>The Starts column: when and where, or why there is no time.</summary>
    public static string Starts(FactoryQueueDto q, IReadOnlyList<FactoryLaneDto> lanes, IReadOnlyDictionary<string, FactoryQueueDto> byId,
        DateTimeOffset now, bool paused = false, DateTimeOffset? nextCycleAt = null, DateTimeOffset? estimatedEnd = null,
        string? previousName = null, bool isLiveTraining = false)
    {
        if (q.Status == "building")
            return "building now";
        if (IsModel(q))
            return "create model";
        if (isLiveTraining || q.Status == "training")
        {
            var end = estimatedEnd ?? lanes.FirstOrDefault(l => l.Creature == q.Creature && l.Skill == q.Skill && l.BusyUntil is not null)?.BusyUntil;
            if (end is not { } finish)
                return "running";
            if (finish > now)
                return $"ends about {Clock(finish, now)}";
            return now - finish <= TimeSpan.FromMinutes(10) ? "finishing soon" : "checking status";
        }
        if (q.WaitingFor is { } parent)
            return byId.TryGetValue(parent, out var p) ? $"after {Behaviour(p)} passes" : "after the item it needs passes";
        if (q.StartsAt is { } at)
            return $"about {Clock(at, now)} · {LaneLabel(q.Lane)}";
        if (paused)
            return "stopped";
        if (!string.IsNullOrWhiteSpace(previousName))
            return $"in queue · after {previousName}";
        return nextCycleAt is { } check && check > now && lanes.Any(l => l.On)
            ? $"next check at {Clock(check, now)}"
            : "waiting for a free lane";
    }

    /// <summary>One line above the queue: what starts next, when, and what it is waiting for.</summary>
    public static string? WaitingLine(FactoryStatusDto status, IReadOnlyList<FactoryQueueDto> rows, DateTimeOffset now,
        int activeCount = 0, IReadOnlySet<string>? liveIds = null)
    {
        if (!status.HasRun || status.Factory.Paused)
            return null; // the paused banner says it
        if (status.Factory.Mode == "over_budget")
            return "Nothing new starts: the spending cap is reached.";
        if (rows.FirstOrDefault(q => q.CanMove && !IsModel(q) && q.Status is null or "" or "queued" && q.WaitingFor is null
                && (liveIds is null || q.Id is not { Length: > 0 } id || !liveIds.Contains(id))) is not { } next)
            return "Nothing is waiting to start.";
        if (next.StartsAt is not { } at)
        {
            var staleNothingQueued = !string.IsNullOrWhiteSpace(status.Factory.WhyNot)
                && status.Factory.WhyNot.Contains("nothing is queued", StringComparison.OrdinalIgnoreCase);
            if (status.Factory.WhyNot is { Length: > 0 } w && !staleNothingQueued)
                return $"{Name(next)} has no start time: {w}.";
            if (activeCount > 0)
                return $"Up next: {Name(next)} — starts once a lane finishes.";
            if (status.Factory.NextCycleAt is { } nextCheck && nextCheck > now && status.Factory.Lanes.Any(l => l.On))
                return $"Up next: {Name(next)} — waiting for the next check at {Clock(nextCheck, now)}.";
            return $"Up next: {Name(next)} — waiting for a free machine.";
        }

        var line = $"Next to start: {Name(next)}, about {Clock(at, now)} on {LaneLabel(next.Lane)}.";
        var lane = status.Factory.Lanes.FirstOrDefault(l => l.Id == next.Lane);
        var reasons = new List<string>(2);
        if (lane?.BusyUntil is { } busy && busy > now)
        {
            var what = lane.Skill is { Length: > 0 } skill && lane.Creature is { Length: > 0 } c
                ? $" with {skill.Replace('_', ' ')} on {UniteStepper.ModelName(c)}{(lane.Manual ? " (started by hand)" : "")}"
                : "";
            reasons.Add($"{LaneLabel(lane.Id)} is busy until about {Clock(busy, now)}{what}");
        }
        if (lane is { Manual: true } || status.Factory.CoolDownUntil > now)
            reasons.Add("the factory waits 15 min after a run started by hand ends");
        if (reasons.Count == 0)
            reasons.Add(status.Factory.NextCycleAt is { } check && at <= check.AddMinutes(1)
                ? "it starts at the next check"
                : "it waits its turn");
        return $"{line} {char.ToUpperInvariant(reasons[0][0])}{reasons[0][1..]}{(reasons.Count > 1 ? ", and " + reasons[1] : "")}.";
    }

    /// <summary>
    /// True when <paramref name="row"/> matches the Software Factory highlight query parameters (<c>?behaviour=...&amp;model=...&amp;skill=...</c>).
    /// When a specific behaviour or skill is requested, highlights only that exact training row; otherwise matches all rows for <paramref name="highlightModel"/>.
    /// </summary>
    public static bool IsHighlighted(FactoryQueueDto row, string? highlightBehaviour, string? highlightModel, string? highlightSkill)
    {
        if (!string.IsNullOrWhiteSpace(highlightBehaviour) || !string.IsNullOrWhiteSpace(highlightSkill))
        {
            if (!string.IsNullOrWhiteSpace(highlightBehaviour))
            {
                if (string.Equals(row.Behaviour, highlightBehaviour, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(row.Id, $"behaviour:{highlightBehaviour}", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            if (!string.IsNullOrWhiteSpace(highlightModel) && !string.IsNullOrWhiteSpace(highlightSkill))
            {
                if (string.Equals(row.Creature, highlightModel, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(row.Skill, highlightSkill, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        return !string.IsNullOrWhiteSpace(highlightModel)
            && string.Equals(row.Creature, highlightModel, StringComparison.OrdinalIgnoreCase);
    }
}
