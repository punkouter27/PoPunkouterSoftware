using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

public sealed partial class UniteBehaviourStore
{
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

    /// <summary>Deletes an AI-generated skill plug-in row from <c>_skills</c> when no longer used by any behaviour.</summary>
    public async Task<UniteBehaviourWrite> DeleteSkillAsync(string skillId, CancellationToken ct = default)
    {
        if (!BehaviourIds.IsValid(skillId))
            return UniteBehaviourWrite.Missing;
        if (_sandbox)
        {
            return _sandboxRows.TryRemove(SandboxKey(SkillsPartition, SkillPrefix + skillId), out _)
                ? UniteBehaviourWrite.Ok
                : UniteBehaviourWrite.Missing;
        }

        var table = await _tables.GetAsync(ct);
        if (table is null)
            return UniteBehaviourWrite.Unavailable;

        try
        {
            await table.DeleteEntityAsync(SkillsPartition, SkillPrefix + skillId, ETag.All, ct);
            return UniteBehaviourWrite.Ok;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return UniteBehaviourWrite.Missing;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not delete AI-generated skill {SkillId}", skillId);
            return UniteBehaviourWrite.Unavailable;
        }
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

    /// <summary>Saves or updates a model's cloud visual mesh overlay metadata in <c>_mesh_overlays</c>.</summary>
    public Task<UniteBehaviourWrite> SaveMeshOverlayAsync(UniteMeshOverlayRecord record, CancellationToken ct = default)
    {
        if (!BehaviourIds.IsValid(record.ModelId) || record.DetailLevel <= 0)
            return Task.FromResult(UniteBehaviourWrite.Unavailable);
        if (_sandbox)
        {
            var e = MeshOverlayToEntity(record);
            _sandboxRows[SandboxKey(e.PartitionKey, e.RowKey)] = CloneEntity(e, NextSandboxETag());
            return Task.FromResult(UniteBehaviourWrite.Ok);
        }

        return WriteAsync(table => table.UpsertEntityAsync(MeshOverlayToEntity(record), TableUpdateMode.Replace, ct), record.ModelId, ct);
    }

    /// <summary>Reads one model's cloud mesh overlay metadata, or null when none exists or table is unavailable.</summary>
    public async Task<UniteMeshOverlayRecord?> GetMeshOverlayAsync(string modelId, CancellationToken ct = default)
    {
        if (!BehaviourIds.IsValid(modelId))
            return null;
        if (_sandbox)
        {
            return _sandboxRows.TryGetValue(SandboxKey(MeshOverlaysPartition, MeshOverlayPrefix + modelId), out var row)
                ? MeshOverlayFromEntity(row)
                : null;
        }

        var table = await _tables.GetAsync(ct);
        if (table is null)
            return null;

        try
        {
            var row = await table.GetEntityIfExistsAsync<TableEntity>(MeshOverlaysPartition, MeshOverlayPrefix + modelId, cancellationToken: ct);
            return row.HasValue ? MeshOverlayFromEntity(row.Value!) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read mesh overlay metadata for {ModelId}", modelId);
            return null;
        }
    }

    /// <summary>Lists every model's cloud mesh overlay metadata keyed by model id (empty when table is unavailable).</summary>
    public async Task<Dictionary<string, UniteMeshOverlayRecord>> ListMeshOverlaysAsync(CancellationToken ct = default)
    {
        if (_sandbox)
        {
            return _sandboxRows.Values
                .Where(e => e.PartitionKey == MeshOverlaysPartition && e.RowKey.StartsWith(MeshOverlayPrefix, StringComparison.Ordinal))
                .Select(MeshOverlayFromEntity)
                .OfType<UniteMeshOverlayRecord>()
                .ToDictionary(r => r.ModelId, StringComparer.Ordinal);
        }

        var table = await _tables.GetAsync(ct);
        if (table is null)
            return new Dictionary<string, UniteMeshOverlayRecord>(StringComparer.Ordinal);

        try
        {
            var filter = TableClient.CreateQueryFilter(
                $"PartitionKey eq {MeshOverlaysPartition} and RowKey ge {MeshOverlayPrefix} and RowKey lt {"mesh."}");
            var map = new Dictionary<string, UniteMeshOverlayRecord>(StringComparer.Ordinal);
            await foreach (var entity in table.QueryAsync<TableEntity>(filter: filter, cancellationToken: ct))
            {
                if (MeshOverlayFromEntity(entity) is { } rec)
                    map[rec.ModelId] = rec;
            }
            return map;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not list mesh overlay metadata");
            return new Dictionary<string, UniteMeshOverlayRecord>(StringComparer.Ordinal);
        }
    }

    public static TableEntity MeshOverlayToEntity(UniteMeshOverlayRecord r) => new(MeshOverlaysPartition, MeshOverlayPrefix + r.ModelId)
    {
        ["ModelId"] = r.ModelId,
        ["DetailLevel"] = r.DetailLevel,
        ["UpdatedAt"] = r.UpdatedAt,
        ["UpdatedBy"] = r.UpdatedBy,
        ["Json"] = System.Text.Json.JsonSerializer.Serialize(r, GlobalJsonContext.Default.UniteMeshOverlayRecord),
    };

    public static UniteMeshOverlayRecord? MeshOverlayFromEntity(TableEntity e)
    {
        try
        {
            return e.GetString("Json") is { Length: > 0 } json
                ? System.Text.Json.JsonSerializer.Deserialize(json, GlobalJsonContext.Default.UniteMeshOverlayRecord)
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Reads a shared Software Factory JSON document from <c>UniteBehaviours</c> (<c>PartitionKey="_factory"</c>).</summary>
    public async Task<(bool Reachable, string? Json)> GetFactoryDocAsync(string rowKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rowKey))
            return (true, null);
        if (_sandbox)
        {
            return _sandboxRows.TryGetValue(SandboxKey(FactoryPartition, rowKey), out var row)
                ? (true, row.GetString("Json"))
                : (true, null);
        }

        var table = await _tables.GetAsync(ct);
        if (table is null)
            return (false, null);

        try
        {
            var row = await table.GetEntityIfExistsAsync<TableEntity>(FactoryPartition, rowKey, cancellationToken: ct);
            return row.HasValue ? (true, row.Value!.GetString("Json")) : (true, null);
        }
        catch (RequestFailedException ex) when (TableClientProvider.IsTableMissing(ex))
        {
            await _tables.RecoverMissingTableAsync(ct);
            return (false, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read factory table doc {RowKey}", rowKey);
            return (false, null);
        }
    }

    /// <summary>Upserts a shared Software Factory JSON document into <c>UniteBehaviours</c> (<c>PartitionKey="_factory"</c>).</summary>
    public Task<UniteBehaviourWrite> SaveFactoryDocAsync(string rowKey, string json, DateTimeOffset updatedAt, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rowKey))
            return Task.FromResult(UniteBehaviourWrite.Unavailable);
        var entity = new TableEntity(FactoryPartition, rowKey)
        {
            ["Json"] = json,
            ["UpdatedAt"] = updatedAt,
        };
        if (_sandbox)
        {
            _sandboxRows[SandboxKey(FactoryPartition, rowKey)] = CloneEntity(entity, NextSandboxETag());
            return Task.FromResult(UniteBehaviourWrite.Ok);
        }

        return WriteAsync(table => table.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct), $"_factory/{rowKey}", ct);
    }

}
