using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Azure.Core;
using Azure.Data.Tables;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// The UNITE history log (<c>UniteEvents</c> table, same account as <c>UniteBehaviours</c>; owner 2026-12-10). It holds what
/// the behaviour table cannot: actions that leave no row (exports, deletes, Delete ALL) and a copy of every row a delete is
/// about to remove, so <c>/global/history</c> keeps a run after its behaviour is gone.
/// </summary>
/// <remarks>
/// A table of its own on purpose: Delete ALL empties <c>UniteBehaviours</c> row by row, and the history must survive it.
/// One partition, row key <c>&lt;reverse ticks&gt;-&lt;key hash&gt;</c>: newest first, a range read for "since", and the same action
/// written twice lands on the same row. Writing is best effort: a history that cannot be written never fails the action itself.
/// </remarks>
public sealed class UniteEventLog : IDisposable
{
    public const string DefaultTableName = "UniteEvents";
    public const string Partition = "h";

    /// <summary>Most rows one read returns (years of the owner's activity).</summary>
    public const int MaxRows = 5000;

    private readonly ILogger<UniteEventLog> _logger;
    private readonly TableClientProvider _tables;
    private readonly bool _sandbox;
    private readonly ConcurrentDictionary<string, UniteHistoryEntryDto> _sandboxRows = new(StringComparer.Ordinal);

    public UniteEventLog(ILogger<UniteEventLog> logger, IConfiguration config, TokenCredential? credential = null)
        : this(logger, config, credential, UniteSandbox.IsEnabled)
    {
    }

    private UniteEventLog(ILogger<UniteEventLog> logger, IConfiguration config, TokenCredential? credential, bool sandbox)
    {
        _logger = logger;
        _sandbox = sandbox;
        _tables = new TableClientProvider(
            config,
            logger,
            "UNITE history",
            credential,
            config["UniteEvents:TableName"] ?? DefaultTableName,
            endpointOverride: UniteBehaviourStore.ResolveCloudEndpoint(config));
    }

    /// <summary>Creates an isolated in-memory event log for tests without mutating process environment variables.</summary>
    public static UniteEventLog CreateInMemoryForTests(ILogger<UniteEventLog> logger, IConfiguration config) =>
        new(logger, config, credential: null, sandbox: true);

    /// <summary>Raised after entries were written (the History page reloads over SignalR).</summary>
    public event Action? Recorded;

    public void Dispose() => _tables.Dispose();

    /// <summary>Writes one entry (replacing the row of the same key and time). Never throws.</summary>
    public Task RecordAsync(UniteHistoryEntryDto entry, CancellationToken ct = default) => RecordManyAsync([entry], ct);

    /// <summary>Writes entries in one go (archiving a behaviour before its delete). Never throws.</summary>
    public async Task RecordManyAsync(IReadOnlyCollection<UniteHistoryEntryDto> entries, CancellationToken ct = default)
    {
        if (entries.Count == 0)
            return;

        if (_sandbox)
        {
            foreach (var entry in entries)
                _sandboxRows[RowKey(entry)] = entry;
            Recorded?.Invoke();
            return;
        }

        try
        {
            var table = await _tables.GetAsync(ct);
            if (table is null)
            {
                _logger.LogWarning("UNITE history unavailable: {Count} action(s) not recorded", entries.Count);
                return;
            }

            // A transaction holds at most 100 operations, all in one partition (they are).
            foreach (var chunk in entries.Select(ToEntity).DistinctBy(e => e.RowKey).Chunk(100))
                await table.SubmitTransactionAsync(chunk.Select(e => new TableTransactionAction(TableTransactionActionType.UpsertReplace, e)), ct);
            Recorded?.Invoke();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not record {Count} UNITE history action(s)", entries.Count);
        }
    }

    /// <summary>The logged entries at or after <paramref name="since"/> (all when null), newest first; null when unreachable.</summary>
    public async Task<List<UniteHistoryEntryDto>?> ListAsync(DateTimeOffset? since, CancellationToken ct = default)
    {
        if (_sandbox)
        {
            return [.. _sandboxRows.Values
                .Where(e => since is null || e.At >= since)
                .OrderByDescending(e => e.At)
                .Take(MaxRows)];
        }

        var table = await _tables.GetAsync(ct);
        if (table is null)
            return null;

        try
        {
            // Newer rows have smaller keys; '.' follows '-', so "< reverse(since)." keeps every row at or after since.
            var filter = since is { } from
                ? TableClient.CreateQueryFilter($"PartitionKey eq {Partition} and RowKey lt {new ReverseChronoRowKey(from) + "."}")
                : TableClient.CreateQueryFilter($"PartitionKey eq {Partition}");
            var list = new List<UniteHistoryEntryDto>();
            await foreach (var entity in table.QueryAsync<TableEntity>(filter: filter, cancellationToken: ct))
            {
                if (FromEntity(entity) is { } entry)
                    list.Add(entry);
                if (list.Count >= MaxRows)
                    break;
            }

            return list;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the UNITE history log");
            return null;
        }
    }

    /// <summary>The logged entries matching <paramref name="kind"/>, newest first; null when unreachable.</summary>
    public async Task<List<UniteHistoryEntryDto>?> ListByKindAsync(string kind, CancellationToken ct = default)
    {
        if (_sandbox)
        {
            return [.. _sandboxRows.Values
                .Where(e => string.Equals(e.Kind, kind, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(e => e.At)
                .Take(MaxRows)];
        }

        var table = await _tables.GetAsync(ct);
        if (table is null)
            return null;

        try
        {
            var filter = TableClient.CreateQueryFilter($"PartitionKey eq {Partition} and Kind eq {kind}");
            var list = new List<UniteHistoryEntryDto>();
            await foreach (var entity in table.QueryAsync<TableEntity>(filter: filter, cancellationToken: ct))
            {
                if (FromEntity(entity) is { } entry)
                    list.Add(entry);
                if (list.Count >= MaxRows)
                    break;
            }

            return [.. list.OrderByDescending(e => e.At)];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read UNITE history entries of kind {Kind}", kind);
            return null;
        }
    }

    /// <summary><c>&lt;reverse ticks of At&gt;-&lt;first 16 hex of SHA-256(Key)&gt;</c>: no characters Table Storage forbids.</summary>
    public static string RowKey(UniteHistoryEntryDto e)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(e.Key));
        return $"{new ReverseChronoRowKey(e.At)}-{Convert.ToHexStringLower(hash, 0, 8)}";
    }

    public static TableEntity ToEntity(UniteHistoryEntryDto e) => new(Partition, RowKey(e))
    {
        ["Key"] = e.Key,
        ["At"] = e.At,
        ["EndedAt"] = e.EndedAt,
        ["Kind"] = e.Kind,
        ["Action"] = e.Action,
        ["BehaviourId"] = e.BehaviourId,
        ["BehaviourTitle"] = e.BehaviourTitle,
        ["Creature"] = e.Creature,
        ["Skill"] = e.Skill,
        ["Target"] = e.Target,
        ["Outcome"] = e.Outcome,
        ["RunId"] = e.RunId,
        ["EnvSteps"] = e.EnvSteps,
        ["Hours"] = e.Hours,
        ["Details"] = e.Details.Count == 0 ? null : string.Join('\n', e.Details),
    };

    public static UniteHistoryEntryDto? FromEntity(TableEntity e)
    {
        if (e.GetString("Key") is not { Length: > 0 } key || e.GetDateTimeOffset("At") is not { } at)
            return null;
        return new UniteHistoryEntryDto
        {
            Key = key,
            At = at,
            EndedAt = e.GetDateTimeOffset("EndedAt"),
            Kind = e.GetString("Kind") ?? HistoryKinds.Training,
            Action = e.GetString("Action") ?? "",
            BehaviourId = e.GetString("BehaviourId"),
            BehaviourTitle = e.GetString("BehaviourTitle"),
            Creature = e.GetString("Creature"),
            Skill = e.GetString("Skill"),
            Target = e.GetString("Target"),
            Outcome = e.GetString("Outcome") ?? HistoryOutcomes.Ok,
            RunId = e.GetString("RunId"),
            EnvSteps = e.GetInt64("EnvSteps"),
            Hours = e.GetDouble("Hours"),
            Details = e.GetString("Details") is { Length: > 0 } d ? [.. d.Split('\n')] : [],
        };
    }

    /// <summary>The key of a logged action with no row of its own (one per moment it happened).</summary>
    public static string ActionKey(string kind, string subject, DateTimeOffset at) =>
        $"{kind}:{subject}:{at.UtcTicks.ToString(CultureInfo.InvariantCulture)}";
}
