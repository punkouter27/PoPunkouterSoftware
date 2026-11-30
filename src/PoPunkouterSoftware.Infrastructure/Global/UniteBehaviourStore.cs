using Azure;
using Azure.Core;
using Azure.Data.Tables;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// The owner's behaviour records in their own table (<c>UniteBehaviours</c>, same storage account as the report;
/// SPEC.md §2). Partition = behaviour id; this slice uses only the <c>meta</c> row of each partition.
/// </summary>
/// <remarks>
/// Owner state lives in Table Storage, not in the committed <c>App_Data/global</c> JSON, because both the site
/// (in Azure) and the laptop (localhost) must be able to write it, and the crawl output is regenerated.
/// Storage trouble degrades to <c>null</c> ("not available"), never a 500: the page then shows the crawl seed read-only.
/// </remarks>
public sealed class UniteBehaviourStore : IDisposable
{
    public const string DefaultTableName = "UniteBehaviours";
    public const string MetaRow = "meta";

    private readonly ILogger<UniteBehaviourStore> _logger;
    private readonly TableClientProvider _tables;

    public UniteBehaviourStore(ILogger<UniteBehaviourStore> logger, IConfiguration config, TokenCredential? credential = null)
    {
        _logger = logger;
        _tables = new TableClientProvider(config, logger, "UNITE behaviours", credential,
            config["UniteBehaviours:TableName"] ?? DefaultTableName);
    }

    public void Dispose() => _tables.Dispose();

    /// <summary>Every behaviour record, or null when the table cannot be reached.</summary>
    public async Task<List<UniteBehaviourRecord>?> ListAsync(CancellationToken ct = default)
    {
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
            Retired = e.GetBoolean("Retired") ?? false,
            UpdatedAt = e.GetDateTimeOffset("UpdatedAt") ?? DateTimeOffset.MinValue,
        };
    }
}
