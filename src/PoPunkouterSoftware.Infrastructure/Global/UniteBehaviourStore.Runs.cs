using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

public sealed partial class UniteBehaviourStore
{
    /// <summary>A behaviour's sessions, newest first, or null when the table cannot be reached.</summary>
    public async Task<List<UniteBehaviourSession>?> ListSessionsAsync(string behaviourId, CancellationToken ct = default)
    {
        if (_sandbox)
        {
            return [.. _sandboxRows.Values
                .Where(e => e.PartitionKey == behaviourId && e.RowKey.StartsWith(SessionPrefix, StringComparison.Ordinal))
                .OrderBy(e => e.RowKey, StringComparer.Ordinal)
                .Select(SessionFromEntity)
                .OfType<UniteBehaviourSession>()];
        }

        var table = await _tables.GetAsync(ct);
        if (table is null)
            return null;

        try
        {
            // session-<reverse ticks> sorts newest first; '.' is the character after '-', so this is a prefix range.
            var filter = TableClient.CreateQueryFilter(
                $"PartitionKey eq {behaviourId} and RowKey ge {SessionPrefix} and RowKey lt {"session."}");
            var sessions = new List<UniteBehaviourSession>();
            await foreach (var entity in table.QueryAsync<TableEntity>(filter: filter, cancellationToken: ct))
            {
                if (SessionFromEntity(entity) is { } session)
                    sessions.Add(session);
            }

            return sessions;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the sessions of behaviour {Id}", behaviourId);
            return null;
        }
    }

    /// <summary>Records a session, or replaces it (same start time = same row) when its state changes.</summary>
    public Task<UniteBehaviourWrite> SaveSessionAsync(UniteBehaviourSession session, CancellationToken ct = default)
    {
        if (_sandbox)
        {
            var e = SessionToEntity(session);
            _sandboxRows[SandboxKey(e.PartitionKey, e.RowKey)] = CloneEntity(e, NextSandboxETag());
            return Task.FromResult(UniteBehaviourWrite.Ok);
        }

        return WriteAsync(table => table.UpsertEntityAsync(SessionToEntity(session), TableUpdateMode.Replace, ct), session.BehaviourId, ct);
    }

    /// <summary>
    /// Moves a session to another start time (the row key is the start time): writes the new row, then deletes the old
    /// one, so a failure in between leaves a duplicate the next adopt removes, never a lost session.
    /// </summary>
    public async Task<UniteBehaviourWrite> MoveSessionAsync(UniteBehaviourSession session, DateTimeOffset oldStartedAt, CancellationToken ct = default)
    {
        var saved = await SaveSessionAsync(session, ct);
        if (saved != UniteBehaviourWrite.Ok || SessionRowKey(oldStartedAt) == SessionRowKey(session.StartedAt))
            return saved;
        if (_sandbox)
        {
            _sandboxRows.TryRemove(SandboxKey(session.BehaviourId, SessionRowKey(oldStartedAt)), out _);
            return UniteBehaviourWrite.Ok;
        }
        var deleted = await WriteAsync(table => table.DeleteEntityAsync(session.BehaviourId, SessionRowKey(oldStartedAt), Azure.ETag.All, ct),
            session.BehaviourId, ct);
        return deleted == UniteBehaviourWrite.Missing ? UniteBehaviourWrite.Ok : deleted;
    }

    /// <summary>A behaviour's candidates (finished runs' brains), or null when the table cannot be reached.</summary>
    public async Task<List<BehaviourCandidateDto>?> ListCandidatesAsync(string behaviourId, CancellationToken ct = default)
    {
        if (_sandbox)
        {
            return [.. _sandboxRows.Values
                .Where(e => e.PartitionKey == behaviourId && e.RowKey.StartsWith(CandidatePrefix, StringComparison.Ordinal))
                .Select(CandidateFromEntity)
                .OfType<BehaviourCandidateDto>()
                .OrderByDescending(c => c.ProducedAt)];
        }

        var table = await _tables.GetAsync(ct);
        if (table is null)
            return null;

        try
        {
            var filter = TableClient.CreateQueryFilter(
                $"PartitionKey eq {behaviourId} and RowKey ge {CandidatePrefix} and RowKey lt {"cand."}");
            var candidates = new List<BehaviourCandidateDto>();
            await foreach (var entity in table.QueryAsync<TableEntity>(filter: filter, cancellationToken: ct))
            {
                if (CandidateFromEntity(entity) is { } candidate)
                    candidates.Add(candidate);
            }

            return [.. candidates.OrderByDescending(c => c.ProducedAt)];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the candidates of behaviour {Id}", behaviourId);
            return null;
        }
    }

    /// <summary>Records a candidate (one row per brain hash, so ingesting the same run twice is harmless).</summary>
    public Task<UniteBehaviourWrite> SaveCandidateAsync(string behaviourId, BehaviourCandidateDto candidate, CancellationToken ct = default)
    {
        if (_sandbox)
        {
            var e = CandidateToEntity(behaviourId, candidate);
            _sandboxRows[SandboxKey(e.PartitionKey, e.RowKey)] = CloneEntity(e, NextSandboxETag());
            return Task.FromResult(UniteBehaviourWrite.Ok);
        }

        return WriteAsync(table => table.UpsertEntityAsync(CandidateToEntity(behaviourId, candidate), TableUpdateMode.Replace, ct), behaviourId, ct);
    }

    public static TableEntity CandidateToEntity(string behaviourId, BehaviourCandidateDto c) => new(behaviourId, CandidatePrefix + c.PolicySha256)
    {
        ["RunId"] = c.RunId,
        ["Json"] = System.Text.Json.JsonSerializer.Serialize(c, GlobalJsonContext.Default.BehaviourCandidateDto),
    };

    public static BehaviourCandidateDto? CandidateFromEntity(TableEntity e)
    {
        try
        {
            return e.GetString("Json") is { Length: > 0 } json
                ? System.Text.Json.JsonSerializer.Deserialize(json, GlobalJsonContext.Default.BehaviourCandidateDto)
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>A behaviour's Complete versions, newest first, or null when the table cannot be reached.</summary>
    public async Task<List<BehaviourVersionDto>?> ListVersionsAsync(string behaviourId, CancellationToken ct = default)
    {
        if (_sandbox)
        {
            var list = new List<BehaviourVersionDto>();
            foreach (var entity in _sandboxRows.Values.Where(e => e.PartitionKey == behaviourId && e.RowKey.StartsWith(VersionPrefix, StringComparison.Ordinal)))
            {
                if (entity.GetString("Json") is { Length: > 0 } json
                    && System.Text.Json.JsonSerializer.Deserialize(json, GlobalJsonContext.Default.BehaviourVersionDto) is { } v)
                    list.Add(v);
            }
            return [.. list.OrderByDescending(v => v.Version)];
        }

        var table = await _tables.GetAsync(ct);
        if (table is null)
            return null;

        try
        {
            var filter = TableClient.CreateQueryFilter($"PartitionKey eq {behaviourId} and RowKey ge {VersionPrefix} and RowKey lt {"v."}");
            var versions = new List<BehaviourVersionDto>();
            await foreach (var entity in table.QueryAsync<TableEntity>(filter: filter, cancellationToken: ct))
            {
                if (entity.GetString("Json") is { Length: > 0 } json
                    && System.Text.Json.JsonSerializer.Deserialize(json, GlobalJsonContext.Default.BehaviourVersionDto) is { } v)
                    versions.Add(v);
            }

            return [.. versions.OrderByDescending(v => v.Version)];
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not System.Text.Json.JsonException)
        {
            _logger.LogWarning(ex, "Could not read the versions of behaviour {Id}", behaviourId);
            return null;
        }
    }

    /// <summary>Writes a version once (Add, never Upsert): Conflict when that number exists, so a version is never rewritten.</summary>
    public Task<UniteBehaviourWrite> AddVersionAsync(string behaviourId, BehaviourVersionDto version, CancellationToken ct = default)
    {
        if (_sandbox)
        {
            var e = VersionToEntity(behaviourId, version);
            var added = _sandboxRows.TryAdd(SandboxKey(e.PartitionKey, e.RowKey), CloneEntity(e, NextSandboxETag()));
            return Task.FromResult(added ? UniteBehaviourWrite.Ok : UniteBehaviourWrite.Conflict);
        }

        return WriteAsync(table => table.AddEntityAsync(VersionToEntity(behaviourId, version), ct), behaviourId, ct);
    }

}
