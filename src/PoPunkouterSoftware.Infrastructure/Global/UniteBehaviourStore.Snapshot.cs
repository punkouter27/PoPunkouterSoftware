using Azure.Data.Tables;
using Microsoft.Extensions.Logging;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>Everything in the <c>UniteBehaviours</c> table at one moment, typed (the History page's one read).</summary>
public sealed class UniteTableSnapshot
{
    public List<UniteBehaviourRecord> Records { get; init; } = [];
    public List<UniteBehaviourSession> Sessions { get; init; } = [];
    public List<(string BehaviourId, BehaviourVersionDto Version)> Versions { get; init; } = [];
    public List<(string BehaviourId, BehaviourCandidateDto Candidate)> Candidates { get; init; } = [];
    public List<UniteGeneratedSkillRecord> Skills { get; init; } = [];
    public List<ModelImportJobDto> ModelJobs { get; init; } = [];
}

public sealed partial class UniteBehaviourStore
{
    /// <summary>
    /// The whole table in one scan, sorted into its row kinds, or null when the table cannot be reached. One query instead of
    /// three per behaviour: the table is the owner's own (tens of behaviours, hundreds of rows), so a scan is cheap.
    /// </summary>
    public async Task<UniteTableSnapshot?> ReadSnapshotAsync(CancellationToken ct = default)
    {
        if (_sandbox)
            return Sort(_sandboxRows.Values);

        var table = await _tables.GetAsync(ct);
        if (table is null)
            return null;

        try
        {
            var rows = new List<TableEntity>();
            await foreach (var entity in table.QueryAsync<TableEntity>(cancellationToken: ct))
                rows.Add(entity);
            return Sort(rows);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not scan the UNITE behaviours table");
            return null;
        }
    }

    /// <summary>Sorts raw rows by their key shape; unreadable rows are skipped, as the per-kind readers do.</summary>
    public static UniteTableSnapshot Sort(IEnumerable<TableEntity> rows)
    {
        var snapshot = new UniteTableSnapshot();
        foreach (var e in rows)
        {
            if (e.PartitionKey == SkillsPartition)
            {
                if (SkillFromEntity(e) is { } skill)
                    snapshot.Skills.Add(skill);
            }
            else if (e.PartitionKey == ModelJobsPartition)
            {
                if (ModelJobFromEntity(e) is { } job)
                    snapshot.ModelJobs.Add(job);
            }
            else if (e.PartitionKey.StartsWith('_'))
            {
                // _state and any future bookkeeping partition: not an action.
            }
            else if (e.RowKey == MetaRow)
            {
                if (FromEntity(e) is { } record)
                    snapshot.Records.Add(record);
            }
            else if (e.RowKey.StartsWith(SessionPrefix, StringComparison.Ordinal))
            {
                if (SessionFromEntity(e) is { } session)
                    snapshot.Sessions.Add(session);
            }
            else if (e.RowKey.StartsWith(CandidatePrefix, StringComparison.Ordinal))
            {
                if (CandidateFromEntity(e) is { } candidate)
                    snapshot.Candidates.Add((e.PartitionKey, candidate));
            }
            else if (e.RowKey.StartsWith(VersionPrefix, StringComparison.Ordinal))
            {
                if (VersionFromEntity(e) is { } version)
                    snapshot.Versions.Add((e.PartitionKey, version));
            }
        }

        return snapshot;
    }

    public static BehaviourVersionDto? VersionFromEntity(TableEntity e)
    {
        try
        {
            return e.GetString("Json") is { Length: > 0 } json
                ? System.Text.Json.JsonSerializer.Deserialize(json, GlobalJsonContext.Default.BehaviourVersionDto)
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
