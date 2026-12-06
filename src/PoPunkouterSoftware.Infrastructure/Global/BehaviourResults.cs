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

        if (BehaviourProgress.ReadLog(log) is { } read)
        {
            var episode = BehaviourProgress.LastEpisodeRow(log) ?? read.Last;
            row.FinalReturn = Value(episode, "mean_return");
            row.FallsPerMinute = Value(read.Last, "fall_rate");
            row.EpisodeSeconds = Value(episode, "mean_ep_len_s");
        }

        row.Curve = BehaviourProgress.Curve(log);
    }

    /// <summary>
    /// Adds the accuracy number from the run's <c>eval.json</c> (<c>{environment: {track_rms_rad, lin_vel_err_mps, ...}}</c>):
    /// the worst environment's tracking error for a posture skill, else the worst speed error. Every run of a behaviour
    /// "passes" once it is good enough, so this is the one number that tells two passing runs apart.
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

        var corners = (root?["corners"] as System.Text.Json.Nodes.JsonObject ?? root)?
            .Select(kv => kv.Value).OfType<System.Text.Json.Nodes.JsonObject>().ToList() ?? [];
        double? Worst(string key)
        {
            var values = corners
                .Select(c => c[key] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? d : (double?)null)
                .Where(d => d is not null).Select(d => d!.Value).ToList();
            return values.Count > 0 ? values.Max() : null;
        }

        if (Worst("track_rms_rad") is { } rad)
            row.TrackErrorDegrees = Math.Round(rad * 180.0 / Math.PI, 1);
        else if (Worst("lin_vel_err_mps") is { } mps)
            row.SpeedErrorMps = Math.Round(mps, 2);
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
