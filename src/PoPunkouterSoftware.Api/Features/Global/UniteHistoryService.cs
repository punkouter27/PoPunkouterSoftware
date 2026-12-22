using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// The History page's server side (<c>/global/history</c>, owner 2026-12-10): reads the behaviour table and the history log
/// into one list, and writes the log: the actions that leave no row, and a copy of every row a delete is about to remove.
/// </summary>
public sealed class UniteHistoryService(UniteBehaviourStore store, UniteEventLog log, GlobalDataStore data,
    IConfiguration config, TimeProvider clock, ILogger<UniteHistoryService> logger)
{
    /// <summary>The ranges the page offers (0 = all time).</summary>
    public static readonly int[] Ranges = [7, 30, 90, 0];
    public const int DefaultDays = 30;

    /// <summary>
    /// The Spot VM price behind the cost estimate: <c>UniteHistory:CloudUsdPerHour</c> when set, else the price the speed ledger
    /// carries (<c>cloud_jobs.json</c>); null when neither has one, and the page then shows hours only.
    /// </summary>
    public double? CloudUsdPerHour(GlobalSpeedDto? speed) =>
        double.TryParse(config["UniteHistory:CloudUsdPerHour"], System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var rate) && rate >= 0
            ? rate
            : speed?.CloudUsdPerHour;

    public async Task<UniteHistoryDto> GetAsync(int days, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        days = Ranges.Contains(days) ? days : DefaultDays;
        DateTimeOffset? since = days > 0 ? now.AddDays(-days) : null;

        // Time to Complete looks back past the range for a behaviour's first run, so the log is read whole. It is small.
        var snapshotTask = store.ReadSnapshotAsync(ct);
        var loggedTask = log.ListAsync(since: null, ct);
        var snapshot = await snapshotTask;
        var logged = await loggedTask;

        GlobalSpeedDto? speed = null;
        try
        {
            speed = data.LoadSpeed();
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "History: the speed ledger could not be read");
        }

        var live = snapshot is null ? [] : UniteHistoryBuilder.FromSnapshot(snapshot, now);
        var all = UniteHistoryBuilder.Merge(live, logged ?? []);
        var dto = UniteHistoryBuilder.Build(all, days, now, CloudUsdPerHour(speed), speed);
        dto.Note = (snapshot, logged) switch
        {
            (null, null) => "The behaviour table and the history log cannot be reached right now. Try again in a minute.",
            (null, _) => "The behaviour table cannot be reached right now: only actions in the history log are shown.",
            (_, null) => "The history log cannot be reached right now: deleted behaviours and exports are missing.",
            _ => null,
        };
        return dto;
    }

    /// <summary>Copies a behaviour's runs and versions into the log just before its rows are deleted.</summary>
    public async Task ArchiveBehaviourAsync(UniteBehaviourRecord record, CancellationToken ct,
        List<UniteBehaviourSession>? preloadedSessions = null)
    {
        var now = clock.GetUtcNow();
        var sessionsTask = preloadedSessions is not null
            ? Task.FromResult<List<UniteBehaviourSession>?>(preloadedSessions)
            : store.ListSessionsAsync(record.Id, ct);
        var versionsTask = store.ListVersionsAsync(record.Id, ct);
        var candidatesTask = store.ListCandidatesAsync(record.Id, ct);
        await Task.WhenAll(sessionsTask, versionsTask, candidatesTask);

        var snapshot = new UniteTableSnapshot
        {
            Records = [record],
            Sessions = sessionsTask.Result ?? [],
            Versions = [.. (versionsTask.Result ?? []).Select(v => (record.Id, v))],
            Candidates = [.. (candidatesTask.Result ?? []).Select(c => (record.Id, c))],
        };
        await log.RecordManyAsync(UniteHistoryBuilder.FromSnapshot(snapshot, now), ct);
    }

    /// <summary>Copies a preloaded snapshot (e.g. before Delete all behaviors) into the history log in one batched write.</summary>
    public async Task ArchiveSnapshotAsync(UniteTableSnapshot snapshot, CancellationToken ct)
    {
        var entries = UniteHistoryBuilder.FromSnapshot(snapshot, clock.GetUtcNow());
        if (entries.Count > 0)
            await log.RecordManyAsync(entries, ct);
    }

    /// <summary>Copies the AI skills and model builds into the log before Delete ALL empties the table.</summary>
    public async Task ArchiveSharedRowsAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var snapshot = new UniteTableSnapshot
        {
            Skills = await store.ListSkillsAsync(ct) ?? [],
            ModelJobs = await store.ListModelImportJobsAsync(int.MaxValue, ct),
        };
        await log.RecordManyAsync(UniteHistoryBuilder.FromSnapshot(snapshot, now), ct);
    }

    /// <summary>Logs an action that leaves no row of its own (an export, a delete, Delete ALL).</summary>
    public Task RecordAsync(string kind, string subject, string action, CancellationToken ct, string outcome = HistoryOutcomes.Ok,
        UniteBehaviourRecord? behaviour = null, string? creature = null, string? target = null, IEnumerable<string>? details = null)
    {
        var at = clock.GetUtcNow();
        return log.RecordAsync(new UniteHistoryEntryDto
        {
            Key = UniteEventLog.ActionKey(kind, subject, at),
            At = at,
            Kind = kind,
            Action = action,
            BehaviourId = behaviour?.Id,
            BehaviourTitle = behaviour?.Title,
            Creature = behaviour?.Creature ?? creature,
            Skill = behaviour?.Skill,
            Target = target,
            Outcome = outcome,
            Details = details?.Where(d => !string.IsNullOrWhiteSpace(d)).ToList() ?? [],
        }, ct);
    }
}
