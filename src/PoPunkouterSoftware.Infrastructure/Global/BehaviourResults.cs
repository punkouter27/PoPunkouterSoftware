using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// The Results page's rows (Step 4), with no I/O: every Complete version of a behaviour, then every finished run's
/// candidate that is not one of them. A version's brain can be exported only when its name is in the brain store index.
/// </summary>
public static class BehaviourResults
{
    public static List<(BehaviourResultDto Row, UniteBehaviourSession? Session)> Rows(UniteBehaviourRecord behaviour,
        IReadOnlyList<UniteBehaviourSession> sessions, IReadOnlyList<BehaviourCandidateDto> candidates,
        IReadOnlyList<BehaviourVersionDto> versions, IEnumerable<string> storeNames, IEnumerable<string>? storeShas = null)
    {
        var inStore = storeNames.ToHashSet(StringComparer.Ordinal);
        var inStoreShas = (storeShas ?? []).Where(s => !string.IsNullOrEmpty(s)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = new List<(BehaviourResultDto, UniteBehaviourSession?)>();

        foreach (var v in versions)
        {
            var row = Base(behaviour, v.Result);
            row.Version = v.Version;
            row.BrainName = v.BrainName;
            row.InStore = inStore.Contains(v.BrainName) || inStoreShas.Contains(v.PolicySha256);
            row.Requirements = v.Requirements;
            row.ReportPath = v.ReportPath;
            if (row.FinishedAt == default)
                row.FinishedAt = v.ApprovedAt;
            rows.Add((row, sessions.FirstOrDefault(s => s.RunId == v.RunId)));
        }

        foreach (var c in candidates.Where(c => versions.All(v => v.PolicySha256 != c.PolicySha256)))
        {
            var row = Base(behaviour, c);
            row.InStore = inStoreShas.Contains(c.PolicySha256);
            row.Requirements = behaviour.Requirements;
            row.CanMarkComplete = c.MeetsContract && behaviour.Status == BehaviourStatuses.InProgress;
            rows.Add((row, sessions.FirstOrDefault(s => s.RunId == c.RunId)));
        }

        return rows;
    }

    /// <summary>Adds the training summary: its session's wall-clock time and the log's last numbers and curve.</summary>
    public static void AddTraining(BehaviourResultDto row, UniteBehaviourSession? session, string? log)
    {
        if (session is { EndedAt: { } ended })
        {
            row.StartedAt = session.StartedAt;
            row.DurationMinutes = Math.Round((ended - session.StartedAt).TotalMinutes, 1);
        }

        var metrics = row.Metrics ?? new TrainingMetricDetailsDto();
        if (BehaviourProgress.ReadLog(log) is { } read)
        {
            var episode = BehaviourProgress.LastEpisodeRow(log) ?? read.Last;
            row.FinalReturn = Value(episode, "mean_return");
            row.FallsPerMinute = Value(read.Last, "fall_rate");
            row.EpisodeSeconds = Value(episode, "mean_ep_len_s");

            var envSteps = read.Last.TryGetValue("env_steps", out var es) && es > 0 ? (long)es : row.Result.EnvSteps;
            var iter = read.Last.TryGetValue("iter", out var it) ? (int?)it : null;
            var planned = session?.PlannedIterations ?? iter ?? TrainingSchedule.Iterations;
            var extracted = BehaviourProgress.ExtractLogMetrics(episode, read.Last, iter, planned, envSteps, isFinished: true);
            metrics.SmoothnessPct = extracted.SmoothnessPct;
            metrics.ActionRatePenalty = extracted.ActionRatePenalty;
            metrics.ActionStd = extracted.ActionStd;
            metrics.ConfidencePct = extracted.ConfidencePct;
            metrics.CurriculumPercent = extracted.CurriculumPercent;
            metrics.CurriculumStage = extracted.CurriculumStage;
            metrics.PracticeHours = extracted.PracticeHours;
            metrics.WallMinutes = extracted.WallMinutes;
            metrics.TopGain = extracted.TopGain;
            metrics.TopDrag = extracted.TopDrag;
        }
        else
        {
            if (row.Result.EnvSteps > 0)
                metrics.PracticeHours ??= Math.Round(row.Result.EnvSteps * TrainingMetricsRollup.ControlDtSeconds / 3600.0, 1);
            metrics.CurriculumPercent ??= 100.0;
            metrics.CurriculumStage ??= "Full real-Earth";
        }

        if (metrics.WallMinutes is null && row.DurationMinutes is > 0)
            metrics.WallMinutes = row.DurationMinutes;

        row.Metrics = metrics;
        row.Curve = BehaviourProgress.Curve(log);
    }

    /// <summary>
    /// Adds the accuracy number and extended physical safety metrics (motor strain, joint end-stop slams, worst test
    /// condition) from the run's <c>eval.json</c> (<c>{environment: {track_rms_rad, lin_vel_err_mps, peak_torque_frac,
    /// joint_limit_hits_per_min, falls_per_min, pass, ...}}</c>).
    /// </summary>
    public static void AddAccuracy(BehaviourResultDto row, string? evalJson)
    {
        if (string.IsNullOrWhiteSpace(evalJson))
            return;

        System.Text.Json.Nodes.JsonObject? root;
        try
        {
            root = System.Text.Json.Nodes.JsonNode.Parse(evalJson) as System.Text.Json.Nodes.JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return;
        }

        var cornerEntries = (root?["corners"] as System.Text.Json.Nodes.JsonObject ?? root)?
            .Where(kv => kv.Value is System.Text.Json.Nodes.JsonObject)
            .Select(kv => (Key: kv.Key, Obj: (System.Text.Json.Nodes.JsonObject)kv.Value!))
            .ToList() ?? [];
        var corners = cornerEntries.Select(e => e.Obj).ToList();

        static double? Num(System.Text.Json.Nodes.JsonObject obj, string key) =>
            obj[key] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? d : null;

        static bool? Flag(System.Text.Json.Nodes.JsonObject obj, string key) =>
            obj[key] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

        double? Worst(string key)
        {
            var values = corners.Select(c => Num(c, key)).Where(d => d is not null).Select(d => d!.Value).ToList();
            return values.Count > 0 ? values.Max() : null;
        }

        if (Worst("track_rms_rad") is { } rad)
            row.TrackErrorDegrees = Math.Round(rad * 180.0 / Math.PI, 1);
        else if (Worst("lin_vel_err_mps") is { } mps)
            row.SpeedErrorMps = Math.Round(mps, 2);

        var metrics = row.Metrics ?? new TrainingMetricDetailsDto();
        if (Worst("peak_torque_frac") is { } torqueFrac)
            metrics.PeakTorquePct = Math.Round(torqueFrac * 100.0, 1);
        if (Worst("joint_limit_hits_per_min") is { } slams)
            metrics.JointSlamsPerMin = Math.Round(slams, 1);

        if (cornerEntries.Count > 0)
        {
            var worstCorner = cornerEntries
                .OrderBy(e => Flag(e.Obj, "pass") == false ? 0 : 1)
                .ThenByDescending(e => Num(e.Obj, "falls_per_min") ?? 0.0)
                .ThenByDescending(e => Num(e.Obj, "lin_vel_err_mps") ?? 0.0)
                .ThenByDescending(e => Num(e.Obj, "peak_torque_frac") ?? 0.0)
                .First();

            metrics.WorstCornerKey = worstCorner.Key;
            metrics.WorstCornerLabel = TrainingMetricsRollup.CornerLabel(worstCorner.Key);
            metrics.WorstCornerFallsPerMin = Num(worstCorner.Obj, "falls_per_min") is { } fpm ? Math.Round(fpm, 1) : null;
            metrics.WorstCornerVelErrMps = Num(worstCorner.Obj, "lin_vel_err_mps") is { } ve ? Math.Round(ve, 2) : null;
            metrics.WorstCornerPassed = Flag(worstCorner.Obj, "pass");
        }

        row.Metrics = metrics;
    }

    private static double? Value(Dictionary<string, double> row, string key) => row.TryGetValue(key, out var v) ? v : null;

    private static BehaviourResultDto Base(UniteBehaviourRecord b, BehaviourCandidateDto result) => new()
    {
        BehaviourId = b.Id,
        BehaviourTitle = b.Title,
        Creature = b.Creature,
        Skill = b.Skill,
        BehaviourStatus = b.Status,
        Result = result,
        FinishedAt = result.ProducedAt,
    };
}
