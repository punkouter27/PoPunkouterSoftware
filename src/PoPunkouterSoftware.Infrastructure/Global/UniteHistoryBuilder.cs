using System.Globalization;
using System.Text.RegularExpressions;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Turns the behaviour table and the history log into <c>/global/history</c> (owner 2026-12-10): one row per action, the stat
/// tiles and the charts. Pure, so every number on the page is unit-tested without storage.
/// </summary>
public static partial class UniteHistoryBuilder
{
    /// <summary>Most bars the two ranking panels show.</summary>
    public const int TopN = 6;

    /// <summary>Most machines the speed chart draws (the busiest): more lines and the legend outgrows the plot on a phone.</summary>
    public const int MaxSpeedPlaces = 4;

    /// <summary>All time still spans at least a week, so a young history does not draw one wide bar with repeated day labels.</summary>
    public const int MinAllTimeDays = 7;

    // ─── Rows ────────────────────────────────────────────────────────────────

    /// <summary>Every action the table still holds (training runs, Complete versions, model builds, AI skills).</summary>
    public static List<UniteHistoryEntryDto> FromSnapshot(UniteTableSnapshot s, DateTimeOffset now)
    {
        var byId = s.Records.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var steps = s.Candidates
            .Where(c => !string.IsNullOrEmpty(c.Candidate.RunId))
            .GroupBy(c => c.Candidate.RunId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Max(c => c.Candidate.EnvSteps), StringComparer.Ordinal);

        var list = new List<UniteHistoryEntryDto>();
        list.AddRange(s.Sessions.Select(x => FromSession(byId.GetValueOrDefault(x.BehaviourId), x,
            steps.TryGetValue(x.RunId, out var n) && n > 0 ? n : null, now)));
        list.AddRange(s.Versions.Select(x => FromVersion(byId.GetValueOrDefault(x.BehaviourId), x.BehaviourId, x.Version)));
        list.AddRange(s.ModelJobs.Select(j => FromModelJob(j, now)));
        list.AddRange(s.Skills.Select(FromSkill));
        return list;
    }

    public static UniteHistoryEntryDto FromSession(UniteBehaviourRecord? r, UniteBehaviourSession s, long? envSteps, DateTimeOffset now)
    {
        var where = s.Target == TrainingTargets.Cloud ? "Google Cloud" : "the laptop";
        var action = s.ContinuedFrom is { Length: > 0 } ? $"Continued training on {where}"
            : s.StartedFrom is { Length: > 0 } ? $"Fine-tuned on {where}"
            : $"Trained on {where}";
        var end = s.EndedAt ?? (s.State == SessionStates.Running ? now : null);
        var details = new List<string> { $"Run: {s.RunId}" };
        if (s.ContinuedFrom is { Length: > 0 } c) details.Add($"Continued from: {c}");
        if (s.StartedFrom is { Length: > 0 } f) details.Add($"Started from: {f}");
        if (s.PlannedIterations is { } it) details.Add($"Planned iterations: {it:N0}");
        if (!string.IsNullOrWhiteSpace(s.Checkpoint)) details.Add($"Checkpoint: {s.Checkpoint}{(s.HasCheckpoint ? "" : " (not written yet)")}");
        if (!string.IsNullOrWhiteSpace(s.Note)) details.Add($"Note: {s.Note}");

        return new UniteHistoryEntryDto
        {
            Key = $"{HistoryKinds.Training}:{s.BehaviourId}:{s.RunId}",
            At = s.StartedAt,
            EndedAt = s.EndedAt,
            Kind = HistoryKinds.Training,
            Action = action,
            BehaviourId = s.BehaviourId,
            BehaviourTitle = r?.Title,
            Creature = r?.Creature,
            Skill = r?.Skill,
            Target = s.Target,
            Outcome = s.State switch
            {
                SessionStates.Running => HistoryOutcomes.Running,
                SessionStates.Stopped => HistoryOutcomes.Stopped,
                SessionStates.Failed => HistoryOutcomes.Failed,
                _ => HistoryOutcomes.Ok,
            },
            RunId = s.RunId,
            EnvSteps = envSteps,
            Hours = end is { } e && e >= s.StartedAt ? Math.Round((e - s.StartedAt).TotalHours, 3) : null,
            Details = details,
        };
    }

    public static UniteHistoryEntryDto FromVersion(UniteBehaviourRecord? r, string behaviourId, BehaviourVersionDto v)
    {
        var details = new List<string>();
        if (!string.IsNullOrWhiteSpace(v.BrainName)) details.Add($"Brain: {v.BrainName}");
        if (!string.IsNullOrWhiteSpace(v.PolicySha256)) details.Add($"SHA-256: {v.PolicySha256}");
        if (!string.IsNullOrWhiteSpace(v.Result.Tier)) details.Add($"Tier: {v.Result.Tier}{(v.Result.Portable ? " · portable" : "")}{(v.Result.RobotReady ? " · robot-ready" : "")}");
        if (v.Result.EnvSteps > 0) details.Add($"Trained for: {v.Result.EnvSteps:N0} env steps");
        if (!string.IsNullOrWhiteSpace(v.Requirements)) details.Add($"Requirements: {v.Requirements}");
        if (!string.IsNullOrWhiteSpace(v.ReportPath)) details.Add($"Report: {v.ReportPath}");

        return new UniteHistoryEntryDto
        {
            Key = $"{HistoryKinds.Version}:{behaviourId}:{v.Version}",
            At = v.ApprovedAt,
            Kind = HistoryKinds.Version,
            Action = v.ImprovedFrom is { } from ? $"Improved v{from} → v{v.Version}" : $"Marked Complete v{v.Version}",
            BehaviourId = behaviourId,
            BehaviourTitle = r?.Title,
            Creature = r?.Creature,
            Skill = r?.Skill,
            Target = v.Target,
            RunId = string.IsNullOrEmpty(v.RunId) ? null : v.RunId,
            EnvSteps = v.Result.EnvSteps > 0 ? v.Result.EnvSteps : null,
            Details = details,
        };
    }

    public static UniteHistoryEntryDto FromModelJob(ModelImportJobDto j, DateTimeOffset now)
    {
        var end = j.EndedAt ?? (j.State is ModelImportStates.Running or ModelImportStates.Pending ? now : null);
        var details = new List<string> { $"Job: {j.Id}" };
        if (!j.Primitive && !string.IsNullOrWhiteSpace(j.FileName)) details.Add($"File: {j.FileName} ({j.Bytes / 1024.0 / 1024.0:N1} MB)");
        if (j.Result is { } res) details.Add($"Bodies: {res.Bodies} · joints: {res.Joints}");
        if (!string.IsNullOrWhiteSpace(j.Error)) details.Add($"Error: {j.Error}");
        details.AddRange(j.Log.TakeLast(3).Select(l => $"Log: {l}"));

        return new UniteHistoryEntryDto
        {
            Key = $"{HistoryKinds.Model}:{j.Id}",
            At = j.StartedAt,
            EndedAt = j.EndedAt,
            Kind = HistoryKinds.Model,
            Action = j.Primitive ? $"Built model {j.ModelId} from code" : $"Imported model {j.ModelId}",
            Creature = string.IsNullOrEmpty(j.ModelId) ? null : j.ModelId,
            Outcome = j.State switch
            {
                ModelImportStates.Done => HistoryOutcomes.Ok,
                ModelImportStates.Failed => HistoryOutcomes.Failed,
                _ => HistoryOutcomes.Running,
            },
            Hours = end is { } e && e >= j.StartedAt ? Math.Round((e - j.StartedAt).TotalHours, 3) : null,
            Details = details,
        };
    }

    public static UniteHistoryEntryDto FromSkill(UniteGeneratedSkillRecord s)
    {
        var details = new List<string>();
        if (!string.IsNullOrWhiteSpace(s.Prompt)) details.Add($"Prompt: {s.Prompt}");
        if (!string.IsNullOrWhiteSpace(s.Model)) details.Add($"AI model: {s.Model}");
        if (s.BodyTypes.Count > 0) details.Add($"Body types: {string.Join(", ", s.BodyTypes)}");
        details.Add($"Smoke test: {(s.SmokeVerified ? "passed" : "not passed")}");

        return new UniteHistoryEntryDto
        {
            Key = $"{HistoryKinds.Skill}:{s.SkillId}",
            At = s.UpdatedAt,
            Kind = HistoryKinds.Skill,
            Action = $"AI-generated skill “{(string.IsNullOrWhiteSpace(s.Label) ? s.SkillId : s.Label)}”",
            Skill = s.SkillId,
            Details = details,
        };
    }

    /// <summary>
    /// The table's rows, plus every logged row the table no longer has (marked <see cref="UniteHistoryEntryDto.Archived"/>
    /// when it was a copy taken before a delete). The table wins for a key both hold: it has the latest state.
    /// </summary>
    public static List<UniteHistoryEntryDto> Merge(IEnumerable<UniteHistoryEntryDto> live, IEnumerable<UniteHistoryEntryDto> logged)
    {
        var merged = live.GroupBy(e => e.Key, StringComparer.Ordinal).Select(g => g.First()).ToList();
        var keys = merged.Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in logged)
        {
            if (!keys.Add(entry.Key))
                continue;
            entry.Archived = entry.Kind is HistoryKinds.Training or HistoryKinds.Version or HistoryKinds.Model or HistoryKinds.Skill;
            merged.Add(entry);
        }

        return merged;
    }

    // ─── Page ────────────────────────────────────────────────────────────────

    /// <summary>Filters to the range, prices cloud runs, and builds the tiles, charts and rankings.</summary>
    /// <param name="all">Every merged row (all time: time-to-Complete looks back before the range for a first run).</param>
    /// <param name="days">7, 30, 90, or 0 for all time.</param>
    public static UniteHistoryDto Build(IReadOnlyCollection<UniteHistoryEntryDto> all, int days, DateTimeOffset now,
        double? cloudUsdPerHour, GlobalSpeedDto? speed)
    {
        DateTimeOffset? since = days > 0 ? now.AddDays(-days) : null;
        foreach (var e in all)
            e.CostUsd = e.Kind == HistoryKinds.Training && e.Target == TrainingTargets.Cloud && e.Hours is { } h && cloudUsdPerHour is { } rate
                ? Math.Round(h * rate, 2)
                : null;

        var entries = all.Where(e => since is null || e.At >= since).OrderByDescending(e => e.At).ToList();
        var earliest = entries.Count > 0 ? entries.Min(e => e.At) : now;
        var from = since ?? (earliest < now.AddDays(-MinAllTimeDays) ? earliest : now.AddDays(-MinAllTimeDays));
        var unit = BucketUnit(from, now);
        var buckets = Buckets(from, now, unit);
        var training = entries.Where(e => e.Kind == HistoryKinds.Training).ToList();

        return new UniteHistoryDto
        {
            Generated = now,
            Days = days,
            Since = since,
            Bucket = unit,
            CloudUsdPerHour = cloudUsdPerHour,
            Entries = entries,
            Summary = Summarize(entries, all, cloudUsdPerHour is not null),
            ActionsOverTime = [.. HistoryKinds.All
                .Where(k => entries.Any(e => e.Kind == k))
                .Select(k => Series(HistoryKinds.Label(k), entries.Where(e => e.Kind == k), buckets, unit))],
            TrainingOutcomes = [.. new[] { HistoryOutcomes.Ok, HistoryOutcomes.Stopped, HistoryOutcomes.Failed, HistoryOutcomes.Running }
                .Where(o => training.Any(e => e.Outcome == o))
                .Select(o => Series(o == HistoryOutcomes.Ok ? "Finished" : HistoryOutcomes.Label(o), training.Where(e => e.Outcome == o), buckets, unit))],
            Speed = SpeedSeries(speed, since),
            TopCreatures = [.. training
                .GroupBy(e => e.Creature ?? "(unknown model)", StringComparer.Ordinal)
                .Select(g => new OpsMetricPoint(g.Key, g.Count()))
                .OrderByDescending(p => p.Value).ThenBy(p => p.Label, StringComparer.Ordinal)
                .Take(TopN)],
            TopBehaviours = [.. training
                .Where(e => e.Hours > 0)
                .GroupBy(e => e.BehaviourTitle ?? e.BehaviourId ?? "(unknown)", StringComparer.Ordinal)
                .Select(g => new OpsMetricPoint(g.Key, Math.Round(g.Sum(e => e.Hours ?? 0), 1)))
                .OrderByDescending(p => p.Value).ThenBy(p => p.Label, StringComparer.Ordinal)
                .Take(TopN)],
        };
    }

    public static UniteHistorySummaryDto Summarize(IReadOnlyCollection<UniteHistoryEntryDto> entries,
        IReadOnlyCollection<UniteHistoryEntryDto> all, bool priced)
    {
        var training = entries.Where(e => e.Kind == HistoryKinds.Training).ToList();
        var finished = training.Count(e => e.Outcome == HistoryOutcomes.Ok);
        var stopped = training.Count(e => e.Outcome == HistoryOutcomes.Stopped);
        var failed = training.Count(e => e.Outcome == HistoryOutcomes.Failed);
        var ended = finished + stopped + failed;

        // Time to Complete: from a behaviour's first run (any time) to its first Complete, for behaviours first Completed in range.
        var firstVersions = all.Where(e => e.Kind == HistoryKinds.Version && e.BehaviourId is not null)
            .GroupBy(e => e.BehaviourId!, StringComparer.Ordinal)
            .Select(g => (Id: g.Key, At: g.Min(e => e.At)))
            .Where(v => entries.Any(e => e.Kind == HistoryKinds.Version && e.BehaviourId == v.Id && e.At == v.At))
            .ToList();
        var toComplete = firstVersions
            .Select(v => all.Where(e => e.Kind == HistoryKinds.Training && e.BehaviourId == v.Id && e.At <= v.At)
                .Select(e => (DateTimeOffset?)e.At).Min() is { } first ? (v.At - first).TotalHours : (double?)null)
            .OfType<double>()
            .ToList();

        return new UniteHistorySummaryDto
        {
            TotalActions = entries.Count,
            TrainingRuns = training.Count,
            Completes = entries.Count(e => e.Kind == HistoryKinds.Version),
            Running = training.Count(e => e.Outcome == HistoryOutcomes.Running),
            Finished = finished,
            Stopped = stopped,
            Failed = failed,
            SuccessRate = ended == 0 ? null : Math.Round((double)finished / ended, 4),
            CloudHours = Math.Round(training.Where(e => e.Target == TrainingTargets.Cloud).Sum(e => e.Hours ?? 0), 2),
            LaptopHours = Math.Round(training.Where(e => e.Target == TrainingTargets.Laptop).Sum(e => e.Hours ?? 0), 2),
            EnvSteps = training.Sum(e => e.EnvSteps ?? 0),
            CloudCostUsd = priced ? Math.Round(training.Sum(e => e.CostUsd ?? 0), 2) : null,
            MedianHoursToComplete = Median(toComplete) is { } m ? Math.Round(m, 1) : null,
            BehavioursCompleted = firstVersions.Count,
        };
    }

    public static double? Median(IReadOnlyCollection<double> values)
    {
        if (values.Count == 0)
            return null;
        var sorted = values.Order().ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

    // ─── Time buckets ────────────────────────────────────────────────────────

    /// <summary>Days up to a month, weeks up to two years, months beyond: about 30–100 bars whatever the range.</summary>
    public static string BucketUnit(DateTimeOffset from, DateTimeOffset to) => (to - from).TotalDays switch
    {
        <= 31 => "day",
        <= 730 => "week",
        _ => "month",
    };

    /// <summary>The bucket a moment falls in (UTC; weeks start on Monday).</summary>
    public static DateTime BucketStart(DateTimeOffset at, string unit)
    {
        var day = at.UtcDateTime.Date;
        return unit switch
        {
            "week" => day.AddDays(-(((int)day.DayOfWeek + 6) % 7)),
            "month" => new DateTime(day.Year, day.Month, 1, 0, 0, 0, DateTimeKind.Utc),
            _ => DateTime.SpecifyKind(day, DateTimeKind.Utc),
        };
    }

    /// <summary>Every bucket from <paramref name="from"/> to <paramref name="to"/>: dense, so a quiet day draws as a zero.</summary>
    public static List<DateTime> Buckets(DateTimeOffset from, DateTimeOffset to, string unit)
    {
        var list = new List<DateTime>();
        var last = BucketStart(to, unit);
        for (var b = BucketStart(from, unit); b <= last; b = unit switch { "week" => b.AddDays(7), "month" => b.AddMonths(1), _ => b.AddDays(1) })
            list.Add(DateTime.SpecifyKind(b, DateTimeKind.Utc));
        return list;
    }

    private static UniteHistorySeriesDto Series(string name, IEnumerable<UniteHistoryEntryDto> entries, List<DateTime> buckets, string unit)
    {
        var counts = entries.GroupBy(e => BucketStart(e.At, unit)).ToDictionary(g => g.Key, g => g.Count());
        return new UniteHistorySeriesDto
        {
            Name = name,
            Points = [.. buckets.Select(b => new UniteHistoryPointDto { Bucket = b, Value = counts.GetValueOrDefault(b) })],
        };
    }

    // ─── Speed ───────────────────────────────────────────────────────────────

    /// <summary>The speed ledger's runs in range, one series per place (the <see cref="MaxSpeedPlaces"/> busiest), oldest first.</summary>
    public static List<UniteHistorySpeedSeriesDto> SpeedSeries(GlobalSpeedDto? speed, DateTimeOffset? since)
    {
        if (speed is null)
            return [];
        return [.. speed.Runs
            .Where(r => r.StepsPerS > 0)
            .Select(r => (Run: r, At: RunStarted(r.Started, r.RunId)))
            .Where(x => x.At is { } at && (since is null || at >= since))
            .GroupBy(x => string.IsNullOrWhiteSpace(x.Run.Place) ? "Unknown" : $"{x.Run.Place} · {x.Run.Backend}", StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Take(MaxSpeedPlaces)
            .Select(g => new UniteHistorySpeedSeriesDto
            {
                Place = g.Key,
                Points = [.. g.OrderBy(x => x.At).Select(x => new UniteHistorySpeedPointDto
                {
                    At = x.At!.Value.UtcDateTime,
                    StepsPerS = Math.Round(x.Run.StepsPerS, 1),
                    RunId = x.Run.RunId,
                })],
            })];
    }

    /// <summary>When a ledger run started: its <c>started</c> field, else the <c>yyMMdd-HHmmss</c> stamp in its run id (UTC).</summary>
    public static DateTimeOffset? RunStarted(string? started, string runId)
    {
        if (!string.IsNullOrWhiteSpace(started)
            && DateTimeOffset.TryParse(started, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            return parsed;
        var m = RunStamp().Match(runId);
        return m.Success && DateTime.TryParseExact(m.Groups[1].Value + m.Groups[2].Value, "yyMMddHHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var stamp)
            ? new DateTimeOffset(stamp, TimeSpan.Zero)
            : null;
    }

    [GeneratedRegex(@"(?<!\d)(\d{6})-(\d{6})(?!\d)")]
    private static partial Regex RunStamp();
}
