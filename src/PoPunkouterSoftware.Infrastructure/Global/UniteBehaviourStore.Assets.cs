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

}
