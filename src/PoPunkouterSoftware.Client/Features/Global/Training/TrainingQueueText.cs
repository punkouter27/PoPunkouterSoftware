using System.Globalization;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>
/// The words of the Training page's queue (owner, 2026-12-16): every row names its model, says when and where it
/// should start, and one line says why nothing is starting yet. Times are the viewer's local time.
/// </summary>
public static class TrainingQueueText
{
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    public static string Model(FactoryQueueDto q) => string.IsNullOrWhiteSpace(q.Creature) ? "—" : UniteStepper.ModelName(q.Creature);

    /// <summary>The behaviour's own name: "Kim: stand" is "stand" in Kim's row.</summary>
    public static string Behaviour(FactoryQueueDto q)
    {
        var title = q.Title ?? q.Behaviour ?? q.Skill ?? q.Id ?? "item";
        if (!string.IsNullOrWhiteSpace(q.Creature))
        {
            var model = UniteStepper.ModelName(q.Creature);
            foreach (var prefix in new[] { model + ": ", model + " · ", q.Creature + ": " })
            {
                if (title.Length > prefix.Length && title.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return char.ToUpperInvariant(title[prefix.Length]) + title[(prefix.Length + 1)..];
            }
        }
        return title;
    }

    /// <summary>"Kick (Kim)" for sentences.</summary>
    public static string Name(FactoryQueueDto q) => $"{Behaviour(q)} ({Model(q)})";

    public static string LaneLabel(string? lane) => lane switch
    {
        "colab_gpu" => "Google Colab",
        "cloud" => "Google Cloud",
        null or "" => "—",
        _ => lane,
    };

    /// <summary>"11:35 PM", "tomorrow 1:05 AM" or "Dec 19 9:00 AM", in local time.</summary>
    public static string Clock(DateTimeOffset when, DateTimeOffset now)
    {
        var local = when.ToLocalTime();
        var days = (local.Date - now.ToLocalTime().Date).Days;
        var time = local.ToString("h:mm tt", Us);
        return days switch
        {
            0 => time,
            1 => "tomorrow " + time,
            _ => local.ToString("MMM d ", Us) + time,
        };
    }

    public static string StatusLabel(FactoryQueueDto q, IReadOnlyDictionary<string, FactoryQueueDto> byId, bool isNext) => q switch
    {
        { Status: "training" } => "Training now",
        { IsHeld: true } => "On hold",
        { WaitingFor: { } parent } => byId.TryGetValue(parent, out var p) ? $"Waits for {Behaviour(p)}" : "Waits for another item",
        _ when isNext => "Next",
        _ => "Waiting",
    };

    public static StatusTone Tone(FactoryQueueDto q, bool isNext) => q switch
    {
        { Status: "training" } => StatusTone.Info,
        { IsHeld: true } => StatusTone.Warn,
        { WaitingFor: not null } => StatusTone.Muted,
        _ when isNext => StatusTone.Good,
        _ => StatusTone.Muted,
    };

    /// <summary>The Starts column: when and where, or why there is no time.</summary>
    public static string Starts(FactoryQueueDto q, IReadOnlyList<FactoryLaneDto> lanes, IReadOnlyDictionary<string, FactoryQueueDto> byId,
        DateTimeOffset now)
    {
        if (q.Status == "training")
        {
            var lane = lanes.FirstOrDefault(l => l.Creature == q.Creature && l.Skill == q.Skill && l.BusyUntil is not null);
            return lane?.BusyUntil is { } end ? $"ends about {Clock(end, now)}" : "running";
        }
        if (q.IsHeld)
            return "not until you resume it";
        if (q.WaitingFor is { } parent)
            return byId.TryGetValue(parent, out var p) ? $"after {Behaviour(p)} passes" : "after the item it needs passes";
        return q.StartsAt is { } at
            ? $"about {Clock(at, now)} · {LaneLabel(q.Lane)}"
            : "no time yet";
    }

    /// <summary>One line above the queue: what starts next, when, and what it is waiting for.</summary>
    public static string? WaitingLine(FactoryStatusDto status, IReadOnlyList<FactoryQueueDto> rows, DateTimeOffset now)
    {
        if (!status.HasRun || status.Factory.Paused)
            return null; // the paused banner says it
        if (status.Factory.Mode == "over_budget")
            return "Nothing new starts: the spending cap is reached.";
        if (rows.FirstOrDefault(q => q.CanMove && q.Status is null or "" or "queued" && q.WaitingFor is null) is not { } next)
            return "Nothing is waiting to start.";
        if (next.StartsAt is not { } at)
        {
            var why = status.Factory.WhyNot is { Length: > 0 } w ? w : "no machine can take it right now";
            return $"{Name(next)} has no start time: {why}.";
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
}
