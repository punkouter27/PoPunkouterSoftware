using System.Collections.Concurrent;
using Azure;
using Azure.Core;
using Azure.Data.Tables;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// The owner's behaviour records in their own table (<c>UniteBehaviours</c>, same storage account as the report;
/// docs/architecture.md, R1 behaviour workshop). Partition = behaviour id; this slice uses only the <c>meta</c> row of each partition.
/// </summary>
/// <remarks>
/// Owner state lives in Table Storage, not in the committed <c>App_Data/global</c> JSON, because both the site
/// (in Azure) and the laptop (localhost) must be able to write it, and the crawl output is regenerated.
/// Storage trouble degrades to <c>null</c> ("not available"), never a 500: the page then shows the crawl seed read-only.
/// </remarks>
public sealed partial class UniteBehaviourStore : IDisposable
{
    public const string DefaultTableName = "UniteBehaviours";
    public const string DefaultCloudEndpoint = "https://stpopunkoutersoftware2.table.core.windows.net";
    public const string MetaRow = "meta";
    public const string SessionPrefix = "session-";
    public const string CandidatePrefix = "cand-";
    public const string VersionPrefix = "v-";
    public const string SkillsPartition = "_skills";
    public const string SkillPrefix = "skill-";
    public const string ModelJobsPartition = "_model_jobs";
    public const string ModelJobPrefix = "job-";

    private readonly ILogger<UniteBehaviourStore> _logger;
    private readonly TableClientProvider _tables;
    private readonly bool _sandbox;
    private readonly ConcurrentDictionary<string, TableEntity> _sandboxRows = new(StringComparer.Ordinal);
    private int _sandboxVersion;

    public UniteBehaviourStore(ILogger<UniteBehaviourStore> logger, IConfiguration config, TokenCredential? credential = null)
    {
        _logger = logger;
        _sandbox = UniteSandbox.IsEnabled;
        _tables = new TableClientProvider(
            config,
            logger,
            "UNITE behaviours",
            credential,
            config["UniteBehaviours:TableName"] ?? DefaultTableName,
            endpointOverride: ResolveCloudEndpoint(config));
    }

    private static string SandboxKey(string partition, string row) => $"{partition}\0{row}";

    private ETag NextSandboxETag() => new($"\"sbx-{Interlocked.Increment(ref _sandboxVersion)}\"");

    private static TableEntity CloneEntity(TableEntity source, ETag etag)
    {
        var copy = new TableEntity(source.PartitionKey, source.RowKey) { ETag = etag };
        foreach (var kv in source)
        {
            if (kv.Key is not ("PartitionKey" or "RowKey" or "odata.etag"))
                copy[kv.Key] = kv.Value;
        }
        return copy;
    }

    /// <summary>
    /// Resolves the shared cloud Table Storage endpoint for UNITE training so every laptop and Azure share one table.
    /// Never falls back to Azurite / UseDevelopmentStorage=true.
    /// </summary>
    public static string ResolveCloudEndpoint(IConfiguration config)
    {
        var explicitEndpoint = config["UniteBehaviours:Endpoint"];
        if (!string.IsNullOrWhiteSpace(explicitEndpoint))
            return explicitEndpoint;

        var globalEndpoint = config["AzureTableStorage:Endpoint"];
        if (!string.IsNullOrWhiteSpace(globalEndpoint) && !TableClientProvider.IsLocalEmulator(globalEndpoint))
            return globalEndpoint;

        return DefaultCloudEndpoint;
    }

    public void Dispose() => _tables.Dispose();

    /// <summary>Every behaviour record, or null when the table cannot be reached.</summary>
    public async Task<List<UniteBehaviourRecord>?> ListAsync(CancellationToken ct = default)
    {
        if (_sandbox)
        {
            return [.. _sandboxRows.Values
                .Where(e => e.RowKey == MetaRow)
                .Select(FromEntity)
                .OfType<UniteBehaviourRecord>()];
        }

        var table = await _tables.GetAsync(ct);
        if (table is null)
            return null;

        try
        {
            var records = new List<UniteBehaviourRecord>();
            await foreach (var entity in table.QueryAsync<TableEntity>(filter: $"RowKey eq '{MetaRow}'", cancellationToken: ct))
            {
                if (FromEntity(entity) is { } record)
                    records.Add(record);
                else
                    _logger.LogWarning("Skipping unreadable behaviour row {PartitionKey}", entity.PartitionKey);
            }

            return records;
        }
        catch (RequestFailedException ex) when (TableClientProvider.IsTableMissing(ex))
        {
            await _tables.RecoverMissingTableAsync(ct);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the UNITE behaviours table");
            return null;
        }
    }

    /// <summary>
    /// Adds the records that are not there yet (Add, never Upsert, so a seed can never overwrite the owner's
    /// own status). Returns false when storage is unavailable.
    /// </summary>
    public async Task<bool> AddMissingAsync(IEnumerable<UniteBehaviourRecord> records, CancellationToken ct = default)
    {
        if (_sandbox)
        {
            foreach (var record in records)
                _sandboxRows.TryAdd(SandboxKey(record.Id, MetaRow), CloneEntity(ToEntity(record), NextSandboxETag()));
            return true;
        }

        var table = await _tables.GetAsync(ct);
        if (table is null)
            return false;

        try
        {
            foreach (var record in records)
            {
                try
                {
                    await table.AddEntityAsync(ToEntity(record), ct);
                }
                catch (RequestFailedException ex) when (ex.Status == 409)
                {
                    // Already there (another request seeded it first): the stored row wins.
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not seed the UNITE behaviours table");
            return false;
        }
    }

    /// <summary>One behaviour with the ETag a later <see cref="ReplaceAsync"/> must match; Missing when there is none.</summary>
    public async Task<(UniteBehaviourWrite Outcome, UniteBehaviourRecord? Record, ETag ETag)> GetAsync(string id, CancellationToken ct = default)
    {
        if (_sandbox)
        {
            return _sandboxRows.TryGetValue(SandboxKey(id, MetaRow), out var row) && FromEntity(row) is { } rec
                ? (UniteBehaviourWrite.Ok, rec, row.ETag)
                : (UniteBehaviourWrite.Missing, null, default);
        }

        var table = await _tables.GetAsync(ct);
        if (table is null)
            return (UniteBehaviourWrite.Unavailable, null, default);

        try
        {
            var row = await table.GetEntityIfExistsAsync<TableEntity>(id, MetaRow, cancellationToken: ct);
            return row.HasValue && FromEntity(row.Value!) is { } record
                ? (UniteBehaviourWrite.Ok, record, row.Value!.ETag)
                : (UniteBehaviourWrite.Missing, null, default);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read behaviour {Id}", id);
            return (UniteBehaviourWrite.Unavailable, null, default);
        }
    }

    /// <summary>Adds a new behaviour; Conflict when the id is taken. Never overwrites.</summary>
    public Task<UniteBehaviourWrite> AddAsync(UniteBehaviourRecord record, CancellationToken ct = default)
    {
        if (_sandbox)
        {
            var added = _sandboxRows.TryAdd(SandboxKey(record.Id, MetaRow), CloneEntity(ToEntity(record), NextSandboxETag()));
            return Task.FromResult(added ? UniteBehaviourWrite.Ok : UniteBehaviourWrite.Conflict);
        }

        return WriteAsync(table => table.AddEntityAsync(ToEntity(record), ct), record.Id, ct);
    }

    /// <summary>Replaces a behaviour only if it is unchanged since <paramref name="etag"/> was read; Conflict otherwise.</summary>
    public Task<UniteBehaviourWrite> ReplaceAsync(UniteBehaviourRecord record, ETag etag, CancellationToken ct = default)
    {
        if (_sandbox)
        {
            var key = SandboxKey(record.Id, MetaRow);
            if (!_sandboxRows.TryGetValue(key, out var existing))
                return Task.FromResult(UniteBehaviourWrite.Missing);
            if (etag != ETag.All && existing.ETag != etag)
                return Task.FromResult(UniteBehaviourWrite.Conflict);
            _sandboxRows[key] = CloneEntity(ToEntity(record), NextSandboxETag());
            return Task.FromResult(UniteBehaviourWrite.Ok);
        }

        return WriteAsync(table => table.UpdateEntityAsync(ToEntity(record), etag, TableUpdateMode.Replace, ct), record.Id, ct);
    }

    /// <summary>Deletes a behaviour's own row only if it is unchanged since <paramref name="etag"/> was read (Remove of a
    /// behaviour that was never trained, so it has no other rows).</summary>
    public Task<UniteBehaviourWrite> DeleteAsync(string id, ETag etag, CancellationToken ct = default)
    {
        if (_sandbox)
        {
            var key = SandboxKey(id, MetaRow);
            if (!_sandboxRows.TryGetValue(key, out var existing))
                return Task.FromResult(UniteBehaviourWrite.Missing);
            if (etag != ETag.All && existing.ETag != etag)
                return Task.FromResult(UniteBehaviourWrite.Conflict);
            _sandboxRows.TryRemove(key, out _);
            return Task.FromResult(UniteBehaviourWrite.Ok);
        }

        return WriteAsync(table => table.DeleteEntityAsync(id, MetaRow, etag, ct), id, ct);
    }

    /// <summary>
    /// Deletes a behaviour and everything it owns: its <c>meta</c> row and every session, candidate and version row of its
    /// partition (Delete behaviour, owner 2026-12-08). Missing when there was nothing; published brains are not in this table.
    /// </summary>
    public async Task<UniteBehaviourWrite> DeleteBehaviourAsync(string id, CancellationToken ct = default)
    {
        if (_sandbox)
        {
            var keys = _sandboxRows.Where(kv => kv.Value.PartitionKey == id).Select(kv => kv.Key).ToList();
            foreach (var k in keys)
                _sandboxRows.TryRemove(k, out _);
            if (keys.Count > 0)
                await MarkSeededAsync(ct);
            return keys.Count == 0 ? UniteBehaviourWrite.Missing : UniteBehaviourWrite.Ok;
        }

        var table = await _tables.GetAsync(ct);
        if (table is null)
            return UniteBehaviourWrite.Unavailable;

        try
        {
            var filter = TableClient.CreateQueryFilter($"PartitionKey eq {id}");
            var rows = await DeleteRowsAsync(table, filter, ct);
            if (rows > 0)
                await MarkSeededAsync(table, ct);
            return rows == 0 ? UniteBehaviourWrite.Missing : UniteBehaviourWrite.Ok;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not delete behaviour {Id}", id);
            return UniteBehaviourWrite.Unavailable;
        }
    }

    /// <summary>
    /// Delete all (owner 2026-12-08): every row of the table (behaviours, their runs, candidates and versions, retired ones
    /// and the AI-generated skills), then the seed marker so the next read does not refill it from the crawl's backlog.
    /// The number of rows deleted, or null when the table cannot be reached.
    /// </summary>
    public async Task<int?> DeleteEverythingAsync(CancellationToken ct = default)
    {
        if (_sandbox)
        {
            var count = _sandboxRows.Count;
            _sandboxRows.Clear();
            await MarkSeededAsync(ct);
            return count;
        }

        var table = await _tables.GetAsync(ct);
        if (table is null)
            return null;

        try
        {
            var rows = await DeleteRowsAsync(table, filter: null, ct);
            await MarkSeededAsync(table, ct);
            return rows;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not empty the UNITE behaviours table");
            return null;
        }
    }

    /// <summary>
    /// True once the table has been seeded or emptied on purpose: an empty table is then the owner's choice, not a first
    /// visit, and is not refilled from the crawl's skills backlog. False when it cannot be read (the caller seeds as before).
    /// </summary>
    public async Task<bool> WasSeededAsync(CancellationToken ct = default)
    {
        if (_sandbox)
            return _sandboxRows.ContainsKey(SandboxKey(StatePartition, SeededRow));

        var table = await _tables.GetAsync(ct);
        if (table is null)
            return false;
        try
        {
            return (await table.GetEntityIfExistsAsync<TableEntity>(StatePartition, SeededRow, cancellationToken: ct)).HasValue;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the UNITE behaviours seed marker");
            return false;
        }
    }

    /// <summary>Records that the first seed happened, so emptying the table later does not bring the backlog back.</summary>
    public async Task MarkSeededAsync(CancellationToken ct = default)
    {
        if (_sandbox)
        {
            _sandboxRows[SandboxKey(StatePartition, SeededRow)] = new TableEntity(StatePartition, SeededRow) { ETag = NextSandboxETag() };
            return;
        }

        if (await _tables.GetAsync(ct) is { } table)
        {
            try
            {
                await MarkSeededAsync(table, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not write the UNITE behaviours seed marker");
            }
        }
    }

    /// <summary>The partition holding table-level state (the seed marker); its rows are never behaviours.</summary>
    public const string StatePartition = "_state";
    public const string SeededRow = "seeded";

    private static Task MarkSeededAsync(TableClient table, CancellationToken ct) =>
        table.UpsertEntityAsync(new TableEntity(StatePartition, SeededRow), TableUpdateMode.Replace, ct);

    /// <summary>Deletes the matching rows in per-partition batches of 100 (a table transaction's limit); returns how many.</summary>
    private static async Task<int> DeleteRowsAsync(TableClient table, string? filter, CancellationToken ct)
    {
        var keys = new List<(string Partition, string Row)>();
        await foreach (var entity in table.QueryAsync<TableEntity>(filter: filter, select: ["PartitionKey", "RowKey"], cancellationToken: ct))
            keys.Add((entity.PartitionKey, entity.RowKey));

        foreach (var partition in keys.GroupBy(k => k.Partition))
        {
            foreach (var chunk in partition.Chunk(100))
            {
                var actions = chunk.Select(k => new TableTransactionAction(TableTransactionActionType.Delete,
                    new TableEntity(k.Partition, k.Row) { ETag = ETag.All })).ToList();
                await table.SubmitTransactionAsync(actions, ct);
            }
        }

        return keys.Count;
    }

    private async Task<UniteBehaviourWrite> WriteAsync(Func<TableClient, Task<Response>> write, string id, CancellationToken ct)
    {
        var table = await _tables.GetAsync(ct);
        if (table is null)
            return UniteBehaviourWrite.Unavailable;

        try
        {
            await write(table);
            return UniteBehaviourWrite.Ok;
        }
        catch (RequestFailedException ex) when (ex.Status is 409 or 412)
        {
            return UniteBehaviourWrite.Conflict;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return UniteBehaviourWrite.Missing;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not write behaviour {Id}", id);
            return UniteBehaviourWrite.Unavailable;
        }
    }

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

    /// <summary>Every AI-generated skill stored in the table, or null when the table cannot be reached.</summary>
    public async Task<List<UniteGeneratedSkillRecord>?> ListSkillsAsync(CancellationToken ct = default)
    {
        if (_sandbox)
        {
            return [.. _sandboxRows.Values
                .Where(e => e.PartitionKey == SkillsPartition && e.RowKey.StartsWith(SkillPrefix, StringComparison.Ordinal))
                .Select(SkillFromEntity)
                .OfType<UniteGeneratedSkillRecord>()
                .OrderBy(s => s.SkillId, StringComparer.Ordinal)];
        }

        var table = await _tables.GetAsync(ct);
        if (table is null)
            return null;

        try
        {
            var filter = TableClient.CreateQueryFilter(
                $"PartitionKey eq {SkillsPartition} and RowKey ge {SkillPrefix} and RowKey lt {"skill."}");
            var skills = new List<UniteGeneratedSkillRecord>();
            await foreach (var entity in table.QueryAsync<TableEntity>(filter: filter, cancellationToken: ct))
            {
                if (SkillFromEntity(entity) is { } skill)
                    skills.Add(skill);
            }

            return [.. skills.OrderBy(s => s.SkillId, StringComparer.Ordinal)];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read AI-generated skills");
            return null;
        }
    }

    /// <summary>Reads one AI-generated skill by id; Missing when none exists.</summary>
    public async Task<(UniteBehaviourWrite Outcome, UniteGeneratedSkillRecord? Skill)> GetSkillAsync(string skillId, CancellationToken ct = default)
    {
        if (!BehaviourIds.IsValid(skillId))
            return (UniteBehaviourWrite.Missing, null);
        if (_sandbox)
        {
            return _sandboxRows.TryGetValue(SandboxKey(SkillsPartition, SkillPrefix + skillId), out var row) && SkillFromEntity(row) is { } skill
                ? (UniteBehaviourWrite.Ok, skill)
                : (UniteBehaviourWrite.Missing, null);
        }

        var table = await _tables.GetAsync(ct);
        if (table is null)
            return (UniteBehaviourWrite.Unavailable, null);

        try
        {
            var row = await table.GetEntityIfExistsAsync<TableEntity>(SkillsPartition, SkillPrefix + skillId, cancellationToken: ct);
            return row.HasValue && SkillFromEntity(row.Value!) is { } skill
                ? (UniteBehaviourWrite.Ok, skill)
                : (UniteBehaviourWrite.Missing, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read AI-generated skill {SkillId}", skillId);
            return (UniteBehaviourWrite.Unavailable, null);
        }
    }

    /// <summary>Saves or updates an AI-generated skill plug-in in <c>_skills</c>.</summary>
    public Task<UniteBehaviourWrite> SaveSkillAsync(UniteGeneratedSkillRecord skill, CancellationToken ct = default)
    {
        if (_sandbox)
        {
            var e = SkillToEntity(skill);
            _sandboxRows[SandboxKey(e.PartitionKey, e.RowKey)] = CloneEntity(e, NextSandboxETag());
            return Task.FromResult(UniteBehaviourWrite.Ok);
        }

        return WriteAsync(table => table.UpsertEntityAsync(SkillToEntity(skill), TableUpdateMode.Replace, ct), skill.SkillId, ct);
    }

    public static TableEntity SkillToEntity(UniteGeneratedSkillRecord s) => new(SkillsPartition, SkillPrefix + s.SkillId)
    {
        ["Prompt"] = s.Prompt,
        ["Json"] = System.Text.Json.JsonSerializer.Serialize(s.ToSummaryDto(), GlobalJsonContext.Default.GeneratedSkillSummaryDto),
    };

    public static UniteGeneratedSkillRecord? SkillFromEntity(TableEntity e)
    {
        try
        {
            if (e.GetString("Json") is not { Length: > 0 } json)
                return null;
            var dto = System.Text.Json.JsonSerializer.Deserialize(json, GlobalJsonContext.Default.GeneratedSkillSummaryDto);
            if (dto is null || !BehaviourIds.IsValid(dto.SkillId) || string.IsNullOrWhiteSpace(dto.Code))
                return null;
            return new UniteGeneratedSkillRecord
            {
                SkillId = dto.SkillId,
                Label = dto.Label,
                Base = dto.Base,
                BodyTypes = dto.BodyTypes,
                Words = dto.Words,
                Command = dto.Command,
                Code = dto.Code,
                CodeSha256 = dto.CodeSha256,
                Prompt = e.GetString("Prompt") ?? "",
                Model = dto.Model,
                SmokeVerified = dto.SmokeVerified,
                SmokeTerms = dto.SmokeTerms,
                UpdatedAt = dto.UpdatedAt,
            };
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Saves or updates a model import/build job so Azure F1 recycles do not lose active builds.</summary>
    public Task<UniteBehaviourWrite> SaveModelImportJobAsync(ModelImportJobDto job, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(job.Id))
            return Task.FromResult(UniteBehaviourWrite.Unavailable);
        if (_sandbox)
        {
            var e = ModelJobToEntity(job);
            _sandboxRows[SandboxKey(e.PartitionKey, e.RowKey)] = CloneEntity(e, NextSandboxETag());
            return Task.FromResult(UniteBehaviourWrite.Ok);
        }

        return WriteAsync(table => table.UpsertEntityAsync(ModelJobToEntity(job), TableUpdateMode.Replace, ct), job.Id, ct);
    }

    /// <summary>Reads one persisted model import/build job by id, or null when missing or unavailable.</summary>
    public async Task<ModelImportJobDto?> GetModelImportJobAsync(string jobId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(jobId) || !jobId.All(char.IsAsciiLetterOrDigit))
            return null;
        if (_sandbox)
        {
            return _sandboxRows.TryGetValue(SandboxKey(ModelJobsPartition, ModelJobPrefix + jobId), out var row)
                ? ModelJobFromEntity(row)
                : null;
        }

        var table = await _tables.GetAsync(ct);
        if (table is null)
            return null;

        try
        {
            var row = await table.GetEntityIfExistsAsync<TableEntity>(ModelJobsPartition, ModelJobPrefix + jobId, cancellationToken: ct);
            return row.HasValue ? ModelJobFromEntity(row.Value!) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read persisted model job {JobId}", jobId);
            return null;
        }
    }

    /// <summary>Reads the newest persisted model import/build jobs (best effort; empty when unavailable).</summary>
    public async Task<List<ModelImportJobDto>> ListModelImportJobsAsync(int take = 10, CancellationToken ct = default)
    {
        if (_sandbox)
        {
            return [.. _sandboxRows.Values
                .Where(e => e.PartitionKey == ModelJobsPartition && e.RowKey.StartsWith(ModelJobPrefix, StringComparison.Ordinal))
                .Select(ModelJobFromEntity)
                .OfType<ModelImportJobDto>()
                .OrderByDescending(j => j.StartedAt)
                .Take(take)];
        }

        var table = await _tables.GetAsync(ct);
        if (table is null)
            return [];

        try
        {
            var filter = TableClient.CreateQueryFilter(
                $"PartitionKey eq {ModelJobsPartition} and RowKey ge {ModelJobPrefix} and RowKey lt {"job."}");
            var jobs = new List<ModelImportJobDto>();
            await foreach (var entity in table.QueryAsync<TableEntity>(filter: filter, cancellationToken: ct))
            {
                if (ModelJobFromEntity(entity) is { } job)
                    jobs.Add(job);
            }
            return [.. jobs.OrderByDescending(j => j.StartedAt).Take(take)];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not list persisted model jobs");
            return [];
        }
    }

    public static TableEntity ModelJobToEntity(ModelImportJobDto job) => new(ModelJobsPartition, ModelJobPrefix + job.Id)
    {
        ["ModelId"] = job.ModelId,
        ["State"] = job.State,
        ["StartedAt"] = job.StartedAt,
        ["Json"] = System.Text.Json.JsonSerializer.Serialize(job, GlobalJsonContext.Default.ModelImportJobDto),
    };

    public static ModelImportJobDto? ModelJobFromEntity(TableEntity e)
    {
        try
        {
            return e.GetString("Json") is { Length: > 0 } json
                ? System.Text.Json.JsonSerializer.Deserialize(json, GlobalJsonContext.Default.ModelImportJobDto)
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary><c>v-00001</c>: zero-padded so versions sort by number.</summary>
    public static TableEntity VersionToEntity(string behaviourId, BehaviourVersionDto v) =>
        new(behaviourId, $"{VersionPrefix}{v.Version:D5}")
        {
            ["PolicySha256"] = v.PolicySha256,
            ["Json"] = System.Text.Json.JsonSerializer.Serialize(v, GlobalJsonContext.Default.BehaviourVersionDto),
        };

    public static string SessionRowKey(DateTimeOffset startedAt) => SessionPrefix + new ReverseChronoRowKey(startedAt);

    public static TableEntity SessionToEntity(UniteBehaviourSession s) => new(s.BehaviourId, SessionRowKey(s.StartedAt))
    {
        ["RunId"] = s.RunId,
        ["Target"] = s.Target,
        ["State"] = s.State,
        ["StartedAt"] = s.StartedAt,
        ["EndedAt"] = s.EndedAt,
        ["ContinuedFrom"] = s.ContinuedFrom,
        ["Checkpoint"] = s.Checkpoint,
        ["HasCheckpoint"] = s.HasCheckpoint,
        ["Note"] = s.Note,
        ["PlannedIterations"] = s.PlannedIterations,
        ["StartedFrom"] = s.StartedFrom,
    };

    public static UniteBehaviourSession? SessionFromEntity(TableEntity e)
    {
        var runId = e.GetString("RunId");
        var target = e.GetString("Target");
        var checkpoint = e.GetString("Checkpoint");
        var started = e.GetDateTimeOffset("StartedAt");
        if (string.IsNullOrEmpty(runId) || !TrainingTargets.IsKnown(target) || string.IsNullOrEmpty(checkpoint) || started is null)
            return null;

        var state = e.GetString("State");
        return new UniteBehaviourSession
        {
            BehaviourId = e.PartitionKey,
            RunId = runId,
            Target = target!,
            State = state is SessionStates.Running or SessionStates.Stopped or SessionStates.Finished ? state : SessionStates.Failed,
            StartedAt = started.Value,
            EndedAt = e.GetDateTimeOffset("EndedAt"),
            ContinuedFrom = e.GetString("ContinuedFrom"),
            Checkpoint = checkpoint,
            HasCheckpoint = e.GetBoolean("HasCheckpoint") ?? false,
            Note = e.GetString("Note"),
            PlannedIterations = e.GetInt32("PlannedIterations") is > 0 and var planned ? planned : null,
            StartedFrom = e.GetString("StartedFrom"),
        };
    }

    public static TableEntity ToEntity(UniteBehaviourRecord r) => new(r.Id, MetaRow)
    {
        ["Title"] = r.Title,
        ["Creature"] = r.Creature,
        ["Skill"] = r.Skill,
        ["Description"] = r.Description,
        ["Importance"] = r.Importance,
        ["Status"] = r.Status,
        ["Requirements"] = r.Requirements,
        ["LatestVersion"] = r.LatestVersion,
        ["BasedOnVersion"] = r.BasedOnVersion,
        ["Retired"] = r.Retired,
        ["UpdatedAt"] = r.UpdatedAt,
    };

    /// <summary>The record in a row, or null when the row lacks a title, creature or skill.</summary>
    public static UniteBehaviourRecord? FromEntity(TableEntity e)
    {
        var title = e.GetString("Title");
        var creature = e.GetString("Creature");
        var skill = e.GetString("Skill");
        if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(creature) || string.IsNullOrEmpty(skill))
            return null;

        return new UniteBehaviourRecord
        {
            Id = e.PartitionKey,
            Title = title,
            Creature = creature,
            Skill = skill,
            Description = e.GetString("Description") ?? "",
            Importance = e.GetInt32("Importance") ?? 0,
            Status = UniteBehaviourCatalog.Normalise(e.GetString("Status")),
            Requirements = e.GetString("Requirements") ?? "",
            LatestVersion = e.GetInt32("LatestVersion"),
            BasedOnVersion = e.GetInt32("BasedOnVersion"),
            Retired = e.GetBoolean("Retired") ?? false,
            UpdatedAt = e.GetDateTimeOffset("UpdatedAt") ?? DateTimeOffset.MinValue,
        };
    }
}
