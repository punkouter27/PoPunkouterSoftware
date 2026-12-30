using System.Globalization;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// A run's progress from its <c>train_log.csv</c> (unite_train.py writes one row per iteration: iter, env_steps,
/// wall_s, mean_return, mean_ep_len_s, fall_rate, ...), with no I/O. A continued run's log starts at the iteration
/// after its checkpoint, so the pace (and the time left) is this session's own.
/// </summary>
public static class BehaviourProgress
{
    /// <param name="launch">The run's launch command (launch.txt), when known. The percent is of the run's own schedule:
    /// the session's recorded <see cref="UniteBehaviourSession.PlannedIterations"/> (Step 3, the CLI register, adopt), else
    /// this command's <c>--iters</c>, else the default <see cref="TrainingSchedule.Iterations"/>. A finished run is 100%.</param>
    public static BehaviourRunProgressDto Build(UniteBehaviourRecord behaviour, UniteBehaviourSession session, string? log,
        string? launch = null)
    {
        var row = new BehaviourRunProgressDto
        {
            BehaviourId = behaviour.Id,
            BehaviourTitle = behaviour.Title,
            Creature = behaviour.Creature,
            Skill = behaviour.Skill,
            RunId = session.RunId,
            Target = session.Target,
            State = session.State,
            StartedAt = session.StartedAt,
            EndedAt = session.EndedAt,
            Iterations = session.PlannedIterations ?? PlannedIterations(launch) ?? TrainingSchedule.Iterations,
            Note = session.Note,
        };

        if (ReadLog(log) is not { } read)
        {
            if (session.State == SessionStates.Finished)
                row.Percent = 100;
            return row;
        }

        var (first, last) = read;
        row.Iteration = (int)last["iter"];
        row.EnvSteps = (long)last["env_steps"];
        row.Iterations = Math.Max(row.Iterations, row.Iteration.Value);
        // a finished run ran its whole schedule (a pipeline's last chunk, a fine-tune that ended early): never under 100%
        row.Percent = session.State == SessionStates.Finished
            ? 100
            : Math.Round(Math.Clamp(100.0 * row.Iteration.Value / row.Iterations, 0, 100), 1);
        var episode = LastEpisodeRow(log) ?? last;
        row.MeanReturn = episode.GetValueOrDefault("mean_return");
        row.EpisodeSeconds = episode.GetValueOrDefault("mean_ep_len_s");
        row.FallsPerMinute = last.GetValueOrDefault("fall_rate");

        var done = row.Iteration.Value - (int)first["iter"] + 1;
        if (session.State == SessionStates.Running && done > 0 && last.TryGetValue("wall_s", out var wall) && wall > 0)
            row.EtaMinutes = Math.Round(Math.Max(0, row.Iterations - row.Iteration.Value) * wall / done / 60.0, 1);

        row.Metrics = ExtractLogMetrics(
            episode,
            last,
            row.Iteration,
            row.Iterations,
            row.EnvSteps,
            launch,
            session.State == SessionStates.Finished);

        return row;
    }

    /// <summary>
    /// Extracts extended plain-English metrics (smoothness, confidence, curriculum difficulty, simulated practice hours,
    /// wall-clock time, and top reward gain / drag) from parsed <c>train_log.csv</c> rows.
    /// </summary>
    public static TrainingMetricDetailsDto ExtractLogMetrics(
        Dictionary<string, double> episode,
        Dictionary<string, double> last,
        int? iteration,
        int plannedIterations,
        long? envSteps,
        string? launch = null,
        bool isFinished = false)
    {
        var details = new TrainingMetricDetailsDto();

        if (TryGet(episode, last, "r_task_torque_sat", out var torqueSat))
            details.TorqueSatPenalty = Math.Round(torqueSat, 4);

        if (TryGet(episode, last, "r_action_rate", out var actionRate))
        {
            details.ActionRatePenalty = Math.Round(actionRate, 4);
            details.SmoothnessPct = Math.Round(Math.Clamp((1.0 - Math.Abs(actionRate) / 0.5) * 100.0, 0.0, 100.0), 0);
        }

        if (TryGet(last, episode, "action_std", out var actionStd))
        {
            details.ActionStd = Math.Round(actionStd, 3);
            details.ConfidencePct = Math.Round(Math.Clamp((1.0 - Math.Clamp(actionStd, 0.0, 1.0)) * 100.0, 0.0, 100.0), 0);
        }

        var (curPct, curStage) = ResolveCurriculum(iteration, plannedIterations, launch, isFinished);
        details.CurriculumPercent = curPct;
        details.CurriculumStage = curStage;

        if (envSteps is > 0)
            details.PracticeHours = Math.Round(envSteps.Value * TrainingMetricsRollup.ControlDtSeconds / 3600.0, 1);
        if (last.TryGetValue("wall_s", out var wallS) && double.IsFinite(wallS) && wallS > 0)
            details.WallMinutes = Math.Round(wallS / 60.0, 1);

        var (topGain, topDrag) = TopRewardDrivers(episode.Count > 0 ? episode : last);
        details.TopGain = topGain;
        details.TopDrag = topDrag;

        return details;
    }

    /// <summary>Matches <c>unite_train.py</c>'s <c>CURRICULUM_STAGES</c> (0–25% nominal, 25–45% mild, 45–60% full).</summary>
    public static (double Percent, string Stage) ResolveCurriculum(int? iteration, int plannedIterations, string? launch, bool isFinished)
    {
        if (isFinished
            || (!string.IsNullOrEmpty(launch)
                && (launch.Contains("--curriculum full", StringComparison.OrdinalIgnoreCase)
                    || launch.Contains("--start-stage full_earth", StringComparison.OrdinalIgnoreCase))))
        {
            return (100.0, "Full real-Earth");
        }

        if (iteration is null || plannedIterations <= 0)
            return (0.0, "Nominal");

        var frac = Math.Clamp((double)iteration.Value / plannedIterations, 0.0, 1.0);
        if (frac <= 0.25)
            return (0.0, "Nominal");
        if (frac <= 0.45)
            return (Math.Round(((frac - 0.25) / 0.20) * 50.0, 0), "Ramping (mild)");
        if (frac <= 0.60)
            return (Math.Round(50.0 + ((frac - 0.45) / 0.15) * 50.0, 0), "Ramping (real-Earth)");
        return (100.0, "Full real-Earth");
    }

    private static (TrainingRewardTermDto? TopGain, TrainingRewardTermDto? TopDrag) TopRewardDrivers(Dictionary<string, double> row)
    {
        TrainingRewardTermDto? bestGain = null;
        TrainingRewardTermDto? bestDrag = null;
        foreach (var (key, value) in row)
        {
            if (!key.StartsWith("r_", StringComparison.Ordinal) || !double.IsFinite(value) || Math.Abs(value) < 1e-5)
                continue;
            if (value > 0 && (bestGain is null || value > bestGain.Value))
                bestGain = new TrainingRewardTermDto { Key = key, Label = TrainingMetricsRollup.RewardTermLabel(key), Value = Math.Round(value, 3) };
            else if (value < 0 && (bestDrag is null || value < bestDrag.Value))
                bestDrag = new TrainingRewardTermDto { Key = key, Label = TrainingMetricsRollup.RewardTermLabel(key), Value = Math.Round(value, 3) };
        }
        return (bestGain, bestDrag);
    }

    private static bool TryGet(Dictionary<string, double> primary, Dictionary<string, double> fallback, string key, out double value)
    {
        if (primary.TryGetValue(key, out value) && double.IsFinite(value))
            return true;
        if (fallback.TryGetValue(key, out value) && double.IsFinite(value))
            return true;
        value = 0;
        return false;
    }

    /// <summary>The <c>--iters N</c> of a launch command, or null when it has none.</summary>
    public static int? PlannedIterations(string? launch)
    {
        if (string.IsNullOrEmpty(launch))
            return null;
        var m = System.Text.RegularExpressions.Regex.Match(launch, @"--iters\s+(\d+)");
        return m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
    }

    /// <summary>The first and last data rows of the log, or null when it has none yet.</summary>
    public static (Dictionary<string, double> First, Dictionary<string, double> Last)? ReadLog(string? log)
    {
        if (string.IsNullOrWhiteSpace(log))
            return null;

        var lines = log.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 2)
            return null;

        var header = lines[0].Split(',');
        var first = Parse(header, lines[1]);
        // The trainer flushes every row, but a copy taken mid-write can end in a partial line: use the last whole one.
        var last = lines.Skip(1).Reverse().Select(l => Parse(header, l)).FirstOrDefault(r => r is not null);
        return first is null || last is null ? null : (first, last);
    }

    /// <summary>
    /// The newest row in which an episode really ended, or null when the log has none. Older trainers wrote a filler row
    /// when no episode ended inside an iteration: the rollout's own length as <c>mean_ep_len_s</c> (1.28 s, 0.48 s) and a
    /// return scaled to it, so a robot that stays up the full 15 s read "stays up 1.3 s" whenever the log happened to end
    /// on one. The filler is the same number every time and shorter than any full episode, so it is the most frequent
    /// episode length and also the smallest; those rows are skipped.
    /// </summary>
    public static Dictionary<string, double>? LastEpisodeRow(string? log)
    {
        var rows = Rows(log);
        if (rows.Count == 0)
            return null;
        var filler = FillerEpisodeLength(rows);
        for (var i = rows.Count - 1; i >= 0; i--)
        {
            if (filler is null || !rows[i].TryGetValue(EpisodeLength, out var len) || len != filler)
                return rows[i];
        }

        return rows[^1];
    }

    private const string EpisodeLength = "mean_ep_len_s";

    private static List<Dictionary<string, double>> Rows(string? log)
    {
        if (string.IsNullOrWhiteSpace(log))
            return [];
        var lines = log.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 2)
            return [];
        var header = lines[0].Split(',');
        return [.. lines.Skip(1).Select(l => Parse(header, l)).Where(r => r is not null).Select(r => r!)];
    }

    /// <summary>The filler episode length of an older log (see <see cref="LastEpisodeRow"/>), or null when it has none.</summary>
    private static double? FillerEpisodeLength(List<Dictionary<string, double>> rows)
    {
        var lengths = rows.Where(r => r.ContainsKey(EpisodeLength)).Select(r => r[EpisodeLength]).ToList();
        if (lengths.Count < 3)
            return null;
        var mode = lengths.GroupBy(v => v).OrderByDescending(g => g.Count()).First();
        return mode.Count() >= 2 && mode.Count() < lengths.Count && mode.Key <= lengths.Min() ? mode.Key : null;
    }

    /// <summary>The Results page's small curve has at most this many points.</summary>
    public const int CurvePoints = 48;

    /// <summary>
    /// Mean return over training, down-sampled to at most <paramref name="points"/> evenly spaced rows (the last row always
    /// kept), rounded to 2 decimals; empty when the log has no <c>mean_return</c> column yet.
    /// </summary>
    public static List<double> Curve(string? log, int points = CurvePoints)
    {
        if (string.IsNullOrWhiteSpace(log) || points < 2)
            return [];

        // A filler row (no episode ended, see LastEpisodeRow) repeats the last real return instead of dipping to its own.
        var rows = Rows(log).Where(r => r.ContainsKey("mean_return")).ToList();
        var filler = FillerEpisodeLength(rows);
        var values = new List<double>(rows.Count);
        double? real = null;
        foreach (var r in rows)
        {
            var isFiller = filler is not null && r.TryGetValue(EpisodeLength, out var len) && len == filler;
            if (!isFiller)
                real = r["mean_return"];
            var v = isFiller && real is { } kept ? kept : r["mean_return"];
            if (double.IsFinite(v))
                values.Add(v);
        }

        if (values.Count <= points)
            return [.. values.Select(v => Math.Round(v, 2))];

        var step = (values.Count - 1) / (double)(points - 1);
        return [.. Enumerable.Range(0, points).Select(i => Math.Round(values[(int)Math.Round(i * step)], 2))];
    }

    private static Dictionary<string, double>? Parse(string[] header, string line)
    {
        var cells = line.Split(',');
        if (cells.Length != header.Length)
            return null;

        var row = new Dictionary<string, double>(StringComparer.Ordinal);
        for (var i = 0; i < header.Length; i++)
        {
            if (double.TryParse(cells[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                row[header[i]] = v;
        }

        return row.ContainsKey("iter") && row.ContainsKey("env_steps") ? row : null;
    }
}
