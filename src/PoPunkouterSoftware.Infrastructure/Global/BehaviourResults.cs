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
        IReadOnlyList<BehaviourVersionDto> versions, IEnumerable<string> storeNames)
    {
        var inStore = storeNames.ToHashSet(StringComparer.Ordinal);
        var rows = new List<(BehaviourResultDto, UniteBehaviourSession?)>();

        foreach (var v in versions)
        {
            var row = Base(behaviour, v.Result);
            row.Version = v.Version;
            row.BrainName = v.BrainName;
            row.InStore = inStore.Contains(v.BrainName);
            row.Requirements = v.Requirements;
            row.ReportPath = v.ReportPath;
            if (row.FinishedAt == default)
                row.FinishedAt = v.ApprovedAt;
            rows.Add((row, sessions.FirstOrDefault(s => s.RunId == v.RunId)));
        }

        foreach (var c in candidates.Where(c => versions.All(v => v.PolicySha256 != c.PolicySha256)))
        {
            var row = Base(behaviour, c);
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
            row.FinalReturn = Value(read.Last, "mean_return");
            row.FallsPerMinute = Value(read.Last, "fall_rate");
            row.EpisodeSeconds = Value(read.Last, "mean_ep_len_s");
        }

        row.Curve = BehaviourProgress.Curve(log);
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
