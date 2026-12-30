namespace PoPunkouterSoftware.Shared;

/// <summary>
/// Plain-English extended training and evaluation telemetry extracted from <c>train_log.csv</c> and <c>eval.json</c>
/// for both active training runs and completed brains.
/// </summary>
public sealed class TrainingMetricDetailsDto
{
    /// <summary>1. Peak actuator force across test conditions as a percentage of motor limit (pass limit ≤ 90%).</summary>
    public double? PeakTorquePct { get; set; }

    /// <summary>Live per-step motor saturation penalty (<c>r_task_torque_sat</c>) while training before eval runs.</summary>
    public double? TorqueSatPenalty { get; set; }

    /// <summary>2. Worst-case mechanical joint end-stop hits per minute across test conditions.</summary>
    public double? JointSlamsPerMin { get; set; }

    /// <summary>3. Movement smoothness score (0–100%, derived from <c>r_action_rate</c>; higher is smoother).</summary>
    public double? SmoothnessPct { get; set; }

    /// <summary>Raw per-step action-rate penalty (<c>r_action_rate</c>) from the training log.</summary>
    public double? ActionRatePenalty { get; set; }

    /// <summary>4. Policy exploration spread (<c>action_std</c>); lower means more confident / locked in.</summary>
    public double? ActionStd { get; set; }

    /// <summary>Policy confidence score (0–100%, derived from <c>action_std</c>; higher is more confident).</summary>
    public double? ConfidencePct { get; set; }

    /// <summary>5. Real-Earth curriculum difficulty level reached (0–100% of domain randomisation envelope).</summary>
    public double? CurriculumPercent { get; set; }

    /// <summary>Plain-English curriculum stage label (e.g., <c>Nominal</c>, <c>Ramping</c>, <c>Full real-Earth</c>).</summary>
    public string? CurriculumStage { get; set; }

    /// <summary>6. Total simulated robot practice time in hours (<c>env_steps × 0.02 s / 3600</c>).</summary>
    public double? PracticeHours { get; set; }

    /// <summary>Real wall-clock training time in minutes from <c>wall_s</c> or session timestamps.</summary>
    public double? WallMinutes { get; set; }

    /// <summary>7a. Largest positive reward term (<c>r_*</c>) in the latest training episode.</summary>
    public TrainingRewardTermDto? TopGain { get; set; }

    /// <summary>7b. Largest negative penalty term (<c>r_*</c>) in the latest training episode.</summary>
    public TrainingRewardTermDto? TopDrag { get; set; }

    /// <summary>8. Hardest test condition key from <c>eval.json</c> (failed corners ranked first, then falls/strain).</summary>
    public string? WorstCornerKey { get; set; }

    /// <summary>Plain-English label for <see cref="WorstCornerKey"/>.</summary>
    public string? WorstCornerLabel { get; set; }

    /// <summary>Falls/min on the hardest test condition.</summary>
    public double? WorstCornerFallsPerMin { get; set; }

    /// <summary>Speed tracking error (m/s) on the hardest test condition, when measured.</summary>
    public double? WorstCornerVelErrMps { get; set; }

    /// <summary>Whether the hardest test condition still passed its gate.</summary>
    public bool? WorstCornerPassed { get; set; }
}

/// <summary>One named reward or penalty term from <c>train_log.csv</c>.</summary>
public sealed class TrainingRewardTermDto
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public double Value { get; set; }
}

/// <summary>Aggregated metrics across a single rolling time window (24h, 7d, or All time).</summary>
public sealed class TrainingMetricsWindowSummary
{
    public int RunCount { get; set; }
    public double? StayUpSeconds { get; set; }
    public double? FallsPerMinute { get; set; }
    public double? ProgressPercent { get; set; }
    public double? LearningScore { get; set; }
    public double? PeakTorquePct { get; set; }
    public double? JointSlamsPerMin { get; set; }
    public double? SmoothnessPct { get; set; }
    public double? ConfidencePct { get; set; }
    public double? ActionStd { get; set; }
    public double? CurriculumPercent { get; set; }
    public double? TotalPracticeHours { get; set; }
    public double? TotalWallMinutes { get; set; }
    public string? TopGainLabel { get; set; }
    public double? TopGainAvg { get; set; }
    public string? TopDragLabel { get; set; }
    public double? TopDragAvg { get; set; }
    public string? WorstCornerLabel { get; set; }
    public int WorstCornerHits { get; set; }
}

/// <summary>
/// Chronological (oldest → newest) improvement series for a rolling time window (24h, 7d, or All time).
/// Every series is oriented so that going UP always means improvement.
/// </summary>
public sealed class TrainingMetricsSeriesWindow
{
    public int RunCount { get; set; }
    public List<OpsMetricPoint> StayUp { get; set; } = [];
    public List<OpsMetricPoint> Stability { get; set; } = [];
    public List<OpsMetricPoint> Progress { get; set; } = [];
    public List<OpsMetricPoint> LearningScore { get; set; } = [];
    public List<OpsMetricPoint> MotorHeadroom { get; set; } = [];
    public List<OpsMetricPoint> JointSafety { get; set; } = [];
    public List<OpsMetricPoint> Smoothness { get; set; } = [];
    public List<OpsMetricPoint> Confidence { get; set; } = [];
    public List<OpsMetricPoint> Difficulty { get; set; } = [];
    public List<OpsMetricPoint> CumulativePracticeHours { get; set; } = [];
    public List<OpsMetricPoint> RewardBalance { get; set; } = [];
    public List<OpsMetricPoint> HardestTestResilience { get; set; } = [];
}

/// <summary>Past 24h, past 7 days, and all-time rollups and trend graphs for <see cref="TrainingMetricsPanel"/>.</summary>
public sealed class TrainingMetricsRollupSet
{
    public TrainingMetricsWindowSummary Day1 { get; set; } = new();
    public TrainingMetricsWindowSummary Days7 { get; set; } = new();
    public TrainingMetricsWindowSummary AllTime { get; set; } = new();
    public TrainingMetricsSeriesWindow Day1Series { get; set; } = new();
    public TrainingMetricsSeriesWindow Days7Series { get; set; } = new();
    public TrainingMetricsSeriesWindow AllTimeSeries { get; set; } = new();
}

/// <summary>
/// Pure helper for computing rolling 24h, 7-day, and all-time training metric summaries from results and active runs,
/// plus plain-English labels for reward terms and test corners.
/// </summary>
public static class TrainingMetricsRollup
{
    public const double ControlDtSeconds = 0.02;

    private sealed record MetricSample(
        string Key,
        string Creature,
        DateTimeOffset At,
        double? StayUpSeconds,
        double? FallsPerMinute,
        double? ProgressPercent,
        double? LearningScore,
        TrainingMetricDetailsDto? Details);

    public static string CornerLabel(string? key) => key switch
    {
        "nominal" => "Calm",
        "friction_lo" => "Slippery",
        "friction_hi" => "High grip",
        "payload_hi" => "Heavy load",
        "motor_weak" => "Weak motors",
        "latency_max" => "Delayed",
        "push" => "Side push",
        "slope" => "5° slope",
        "rough" => "Rough floor",
        "sensor_noise" => "Sensor noise",
        "shove_hard" => "Hard shove",
        "shove_rapid" => "Rapid shoves",
        "tip_knock" => "Tip knock",
        "slip_shove" => "Slip + shove",
        "rough_slope_shove" => "Rough slope + shove",
        null or "" => "—",
        _ => Humanize(key),
    };

    public static string RewardTermLabel(string key) => key switch
    {
        "r_alive" => "Stay alive",
        "r_upright" => "Upright",
        "r_track_lin_vel_xy" => "Speed tracking",
        "r_track_ang_vel_z" => "Turn tracking",
        "r_ang_vel_xy" => "Body wobble",
        "r_action_l2" => "Motor effort",
        "r_action_rate" => "Motor jitter",
        "r_torque_l2" => "Torque load",
        "r_joint_limit" => "Joint limits",
        "r_fall" => "Falls",
        "r_task_torque_sat" => "Motor saturation",
        "r_task_joint_stop" => "Joint stops",
        "r_task_hold_centre" => "Hold centre",
        "r_task_foot_slip" => "Foot slip",
        "r_task_torque_rate" => "Torque smoothness",
        "r_task_air_time" => "Step air time",
        _ when key.StartsWith("r_task_", StringComparison.Ordinal) => Humanize(key["r_task_".Length..]),
        _ when key.StartsWith("r_", StringComparison.Ordinal) => Humanize(key[2..]),
        _ => Humanize(key),
    };

    public static string SmoothnessBand(double? pct) => pct switch
    {
        >= 85 => "Smooth",
        >= 65 => "Steady",
        not null => "Twitchy",
        _ => "—",
    };

    public static string ConfidenceBand(double? actionStd) => actionStd switch
    {
        <= 0.25 => "Confident",
        <= 0.55 => "Locking in",
        not null => "Exploring",
        _ => "—",
    };

    public static TrainingMetricsRollupSet Build(
        IReadOnlyList<BehaviourResultDto>? results,
        IReadOnlyList<BehaviourRunProgressDto>? runs,
        DateTimeOffset now,
        string? creatureFilter = null)
    {
        var merged = new Dictionary<string, MetricSample>(StringComparer.OrdinalIgnoreCase);

        if (results is not null)
        {
            foreach (var r in results)
            {
                if (!MatchesCreature(r.Creature, creatureFilter))
                    continue;
                var at = r.FinishedAt != default ? r.FinishedAt : (r.StartedAt ?? DateTimeOffset.MinValue);
                if (at == DateTimeOffset.MinValue)
                    continue;
                var key = SampleKey(r.BehaviourId, r.Result.RunId, r.Result.PolicySha256);
                var details = EnsurePracticeFallback(r.Metrics, r.Result.EnvSteps, r.DurationMinutes);
                merged[key] = new MetricSample(
                    key,
                    r.Creature,
                    at,
                    r.EpisodeSeconds,
                    r.FallsPerMinute,
                    100.0,
                    r.FinalReturn,
                    details);
            }
        }

        if (runs is not null)
        {
            foreach (var run in runs)
            {
                if (!MatchesCreature(run.Creature, creatureFilter))
                    continue;
                var at = run.EndedAt ?? run.StartedAt;
                if (at == default)
                    continue;
                var key = SampleKey(run.BehaviourId, run.RunId, null);
                if (merged.ContainsKey(key))
                    continue;
                var wallMin = run.EndedAt is { } ended
                    ? Math.Round(Math.Max(0, (ended - run.StartedAt).TotalMinutes), 1)
                    : (double?)null;
                var details = EnsurePracticeFallback(run.Metrics, run.EnvSteps, wallMin);
                merged[key] = new MetricSample(
                    key,
                    run.Creature,
                    at,
                    run.EpisodeSeconds,
                    run.FallsPerMinute,
                    run.Percent,
                    run.MeanReturn,
                    details);
            }
        }

        var samples = merged.Values.OrderBy(s => s.At).ToList();
        var dayCutoff = now.AddDays(-1);
        var weekCutoff = now.AddDays(-7);

        var dayItems = samples.Where(s => s.At >= dayCutoff).ToList();
        var weekItems = samples.Where(s => s.At >= weekCutoff).ToList();

        return new TrainingMetricsRollupSet
        {
            Day1 = Aggregate(dayItems),
            Days7 = Aggregate(weekItems),
            AllTime = Aggregate(samples),
            Day1Series = BuildSeries(dayItems),
            Days7Series = BuildSeries(weekItems),
            AllTimeSeries = BuildSeries(samples),
        };
    }

    /// <summary>Converts worst-corner outcome into a 0–100 resilience score where higher always means better.</summary>
    public static double? HardestTestScore(TrainingMetricDetailsDto? details)
    {
        if (details is null || string.IsNullOrWhiteSpace(details.WorstCornerLabel))
            return null;
        var falls = details.WorstCornerFallsPerMin ?? 0.0;
        if (details.WorstCornerPassed == true)
            return Math.Round(Math.Clamp(80.0 + 20.0 * (1.0 - Math.Min(1.0, falls)), 80.0, 100.0), 1);
        var velErr = details.WorstCornerVelErrMps ?? 0.0;
        return Math.Round(Math.Clamp((1.0 - Math.Min(1.0, falls / 10.0)) * 70.0 - Math.Min(25.0, velErr * 25.0), 5.0, 75.0), 1);
    }

    private static TrainingMetricsSeriesWindow BuildSeries(List<MetricSample> ordered)
    {
        var w = new TrainingMetricsSeriesWindow { RunCount = ordered.Count };
        double cumHours = 0.0;

        foreach (var s in ordered)
        {
            var label = s.At.ToString("MMM d HH:mm", System.Globalization.CultureInfo.InvariantCulture);

            if (s.StayUpSeconds is { } ep && double.IsFinite(ep))
                w.StayUp.Add(new OpsMetricPoint(label, Math.Round(ep, 2)));

            if (s.FallsPerMinute is { } fpm && double.IsFinite(fpm))
                w.Stability.Add(new OpsMetricPoint(label, Math.Round(Math.Clamp((1.0 - fpm / 12.0) * 100.0, 0.0, 100.0), 1)));

            if (s.ProgressPercent is { } prog && double.IsFinite(prog))
                w.Progress.Add(new OpsMetricPoint(label, Math.Round(Math.Clamp(prog, 0.0, 100.0), 1)));

            if (s.LearningScore is { } ret && double.IsFinite(ret))
                w.LearningScore.Add(new OpsMetricPoint(label, Math.Round(ret, 1)));

            if (s.Details?.PeakTorquePct is { } tq && double.IsFinite(tq))
                w.MotorHeadroom.Add(new OpsMetricPoint(label, Math.Round(Math.Clamp(100.0 - tq, 0.0, 100.0), 1)));

            if (s.Details?.JointSlamsPerMin is { } slams && double.IsFinite(slams))
                w.JointSafety.Add(new OpsMetricPoint(label, Math.Round(Math.Clamp((1.0 - slams / 10.0) * 100.0, 0.0, 100.0), 1)));

            if (s.Details?.SmoothnessPct is { } sm && double.IsFinite(sm))
                w.Smoothness.Add(new OpsMetricPoint(label, Math.Round(Math.Clamp(sm, 0.0, 100.0), 1)));

            if (s.Details?.ConfidencePct is { } conf && double.IsFinite(conf))
                w.Confidence.Add(new OpsMetricPoint(label, Math.Round(Math.Clamp(conf, 0.0, 100.0), 1)));

            if (s.Details?.CurriculumPercent is { } cur && double.IsFinite(cur))
                w.Difficulty.Add(new OpsMetricPoint(label, Math.Round(Math.Clamp(cur, 0.0, 100.0), 1)));

            if (s.Details?.PracticeHours is { } ph && double.IsFinite(ph) && ph >= 0)
            {
                cumHours += ph;
                w.CumulativePracticeHours.Add(new OpsMetricPoint(label, Math.Round(cumHours, 1)));
            }

            if (s.Details is { } d && (d.TopGain is not null || d.TopDrag is not null))
            {
                var balance = (d.TopGain?.Value ?? 0.0) + (d.TopDrag?.Value ?? 0.0);
                if (double.IsFinite(balance))
                    w.RewardBalance.Add(new OpsMetricPoint(label, Math.Round(balance, 3)));
            }

            if (HardestTestScore(s.Details) is { } res)
                w.HardestTestResilience.Add(new OpsMetricPoint(label, res));
        }

        return w;
    }

    private static TrainingMetricsWindowSummary Aggregate(List<MetricSample> items)
    {
        var summary = new TrainingMetricsWindowSummary
        {
            RunCount = items.Count,
            StayUpSeconds = Avg(items.Select(i => i.StayUpSeconds), 1),
            FallsPerMinute = Avg(items.Select(i => i.FallsPerMinute), 1),
            ProgressPercent = Avg(items.Select(i => i.ProgressPercent), 0),
            LearningScore = Avg(items.Select(i => i.LearningScore), 1),
            PeakTorquePct = Avg(items.Select(i => i.Details?.PeakTorquePct), 0),
            JointSlamsPerMin = Avg(items.Select(i => i.Details?.JointSlamsPerMin), 1),
            SmoothnessPct = Avg(items.Select(i => i.Details?.SmoothnessPct), 0),
            ConfidencePct = Avg(items.Select(i => i.Details?.ConfidencePct), 0),
            ActionStd = Avg(items.Select(i => i.Details?.ActionStd), 2),
            CurriculumPercent = Avg(items.Select(i => i.Details?.CurriculumPercent), 0),
            TotalPracticeHours = Sum(items.Select(i => i.Details?.PracticeHours), 1),
            TotalWallMinutes = Sum(items.Select(i => i.Details?.WallMinutes), 0),
        };

        var topGains = items.Select(i => i.Details?.TopGain).Where(t => t is not null).Select(t => t!).ToList();
        if (topGains.Count > 0)
        {
            var grp = topGains.GroupBy(t => t.Label, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .ThenByDescending(g => g.Average(x => x.Value))
                .First();
            summary.TopGainLabel = grp.First().Label;
            summary.TopGainAvg = Math.Round(grp.Average(x => x.Value), 2);
        }

        var topDrags = items.Select(i => i.Details?.TopDrag).Where(t => t is not null).Select(t => t!).ToList();
        if (topDrags.Count > 0)
        {
            var grp = topDrags.GroupBy(t => t.Label, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Average(x => x.Value))
                .First();
            summary.TopDragLabel = grp.First().Label;
            summary.TopDragAvg = Math.Round(grp.Average(x => x.Value), 2);
        }

        var corners = items
            .Where(i => !string.IsNullOrWhiteSpace(i.Details?.WorstCornerLabel))
            .Select(i => i.Details!.WorstCornerLabel!)
            .ToList();
        if (corners.Count > 0)
        {
            var grp = corners.GroupBy(c => c, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .First();
            summary.WorstCornerLabel = grp.First();
            summary.WorstCornerHits = grp.Count();
        }

        return summary;
    }

    private static TrainingMetricDetailsDto? EnsurePracticeFallback(TrainingMetricDetailsDto? existing, long? envSteps, double? wallMinutes)
    {
        if (existing is { PracticeHours: not null })
            return existing;
        if (envSteps is not > 0 && wallMinutes is not > 0)
            return existing;
        var copy = existing is null
            ? new TrainingMetricDetailsDto()
            : new TrainingMetricDetailsDto
            {
                PeakTorquePct = existing.PeakTorquePct,
                JointSlamsPerMin = existing.JointSlamsPerMin,
                SmoothnessPct = existing.SmoothnessPct,
                ActionRatePenalty = existing.ActionRatePenalty,
                ActionStd = existing.ActionStd,
                ConfidencePct = existing.ConfidencePct,
                CurriculumPercent = existing.CurriculumPercent,
                CurriculumStage = existing.CurriculumStage,
                PracticeHours = existing.PracticeHours,
                WallMinutes = existing.WallMinutes,
                TopGain = existing.TopGain,
                TopDrag = existing.TopDrag,
                WorstCornerKey = existing.WorstCornerKey,
                WorstCornerLabel = existing.WorstCornerLabel,
                WorstCornerFallsPerMin = existing.WorstCornerFallsPerMin,
                WorstCornerVelErrMps = existing.WorstCornerVelErrMps,
                WorstCornerPassed = existing.WorstCornerPassed,
            };
        if (copy.PracticeHours is null && envSteps is > 0)
            copy.PracticeHours = Math.Round(envSteps.Value * ControlDtSeconds / 3600.0, 1);
        if (copy.WallMinutes is null && wallMinutes is > 0)
            copy.WallMinutes = Math.Round(wallMinutes.Value, 1);
        return copy;
    }

    private static bool MatchesCreature(string creature, string? filter) =>
        string.IsNullOrWhiteSpace(filter) || string.Equals(creature, filter, StringComparison.OrdinalIgnoreCase);

    private static string SampleKey(string behaviourId, string? runId, string? sha)
    {
        if (!string.IsNullOrWhiteSpace(runId))
            return $"{behaviourId}::{runId}";
        if (!string.IsNullOrWhiteSpace(sha))
            return $"{behaviourId}::{sha}";
        return behaviourId;
    }

    private static double? Avg(IEnumerable<double?> values, int decimals)
    {
        var list = values.Where(v => v.HasValue && double.IsFinite(v.Value)).Select(v => v!.Value).ToList();
        return list.Count > 0 ? Math.Round(list.Average(), decimals) : null;
    }

    private static double? Sum(IEnumerable<double?> values, int decimals)
    {
        var list = values.Where(v => v.HasValue && double.IsFinite(v.Value)).Select(v => v!.Value).ToList();
        return list.Count > 0 ? Math.Round(list.Sum(), decimals) : null;
    }

    private static string Humanize(string raw)
    {
        var cleaned = raw.Trim().Replace('_', ' ');
        return cleaned.Length > 0 ? char.ToUpperInvariant(cleaned[0]) + cleaned[1..] : cleaned;
    }
}
