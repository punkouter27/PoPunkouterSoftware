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
    public const string MeshOverlaysPartition = "_mesh_overlays";
    public const string MeshOverlayPrefix = "mesh-";
    public const string FactoryPartition = "_factory";

    private readonly ILogger<UniteBehaviourStore> _logger;
    private readonly TableClientProvider _tables;
    private readonly bool _sandbox;
    private readonly ConcurrentDictionary<string, TableEntity> _sandboxRows = new(StringComparer.Ordinal);
    private int _sandboxVersion;

    public UniteBehaviourStore(ILogger<UniteBehaviourStore> logger, IConfiguration config, TokenCredential? credential = null)
        : this(logger, config, credential, UniteSandbox.IsEnabled)
    {
    }

    private UniteBehaviourStore(ILogger<UniteBehaviourStore> logger, IConfiguration config, TokenCredential? credential, bool sandbox)
    {
        _logger = logger;
        _sandbox = sandbox;
        _tables = new TableClientProvider(
            config,
            logger,
            "UNITE behaviours",
            credential,
            config["UniteBehaviours:TableName"] ?? DefaultTableName,
            endpointOverride: ResolveCloudEndpoint(config));
    }

    /// <summary>Creates an isolated in-memory store for tests without mutating process environment variables.</summary>
    public static UniteBehaviourStore CreateInMemoryForTests(ILogger<UniteBehaviourStore> logger, IConfiguration config) =>
        new(logger, config, credential: null, sandbox: true);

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
    /// Delete all behaviors and AI-generated skills while keeping <see cref="ModelJobsPartition"/> and <see cref="StatePartition"/>
    /// intact, then ensures the seed marker is set so the next read does not refill the crawl's backlog.
    /// </summary>
    public async Task<int?> DeleteAllBehavioursAndSkillsAsync(CancellationToken ct = default)
    {
        if (_sandbox)
        {
            var keys = _sandboxRows
                .Where(kv => kv.Value.PartitionKey is not (ModelJobsPartition or StatePartition))
                .Select(kv => kv.Key)
                .ToList();
            foreach (var k in keys)
                _sandboxRows.TryRemove(k, out _);
            await MarkSeededAsync(ct);
            return keys.Count;
        }

        var table = await _tables.GetAsync(ct);
        if (table is null)
            return null;

        try
        {
            var keys = new List<(string Partition, string Row)>();
            await foreach (var entity in table.QueryAsync<TableEntity>(select: ["PartitionKey", "RowKey"], cancellationToken: ct))
            {
                if (entity.PartitionKey is not (ModelJobsPartition or StatePartition))
                    keys.Add((entity.PartitionKey, entity.RowKey));
            }
            await DeleteKeysInParallelAsync(table, keys, ct);
            await MarkSeededAsync(table, ct);
            return keys.Count;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not delete all UNITE behaviours and skills");
            return null;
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

        await DeleteKeysInParallelAsync(table, keys, ct);
        return keys.Count;
    }

    private static async Task DeleteKeysInParallelAsync(TableClient table, List<(string Partition, string Row)> keys, CancellationToken ct)
    {
        if (keys.Count == 0)
            return;
        using var gate = new SemaphoreSlim(16, 16);
        var tasks = keys.GroupBy(k => k.Partition).Select(async partition =>
        {
            await gate.WaitAsync(ct);
            try
            {
                foreach (var chunk in partition.Chunk(100))
                {
                    var actions = chunk.Select(k => new TableTransactionAction(TableTransactionActionType.Delete,
                        new TableEntity(k.Partition, k.Row) { ETag = ETag.All })).ToList();
                    await table.SubmitTransactionAsync(actions, ct);
                }
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks);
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

}
