using System.Text.Json;
using Azure.Data.Tables;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

public sealed partial class UniteBehaviourStore
{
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

    public static TableEntity ToEntity(UniteBehaviourRecord r)
    {
        var entity = new TableEntity(r.Id, MetaRow)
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
            ["Queued"] = r.Queued,
            ["HardenExtraTime"] = r.HardenExtraTime,
            ["UseSuperMimic"] = r.UseSuperMimic,
            ["UseLoRaPeft"] = r.UseLoRaPeft,
            ["UseAmpStyle"] = r.UseAmpStyle,
            ["UpdatedAt"] = r.UpdatedAt,
        };
        if (r.MinTrainingHours is > 0 and var minHours)
            entity["MinTrainingHours"] = minHours;
        if (!string.IsNullOrWhiteSpace(r.ParentSkill))
            entity["ParentSkill"] = r.ParentSkill;
        return entity;
    }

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
            MinTrainingHours = e.GetDouble("MinTrainingHours") is > 0 and var mh ? mh : null,
            ParentSkill = BehaviourInheritance.NormaliseParent(e.GetString("ParentSkill")),
            HardenExtraTime = e.GetBoolean("HardenExtraTime") ?? false,
            UseSuperMimic = e.GetBoolean("UseSuperMimic") ?? false,
            UseLoRaPeft = e.GetBoolean("UseLoRaPeft") ?? false,
            UseAmpStyle = e.GetBoolean("UseAmpStyle") ?? false,
            LatestVersion = e.GetInt32("LatestVersion"),
            BasedOnVersion = e.GetInt32("BasedOnVersion"),
            Retired = e.GetBoolean("Retired") ?? false,
            Queued = e.GetBoolean("Queued") ?? true,
            UpdatedAt = e.GetDateTimeOffset("UpdatedAt") ?? DateTimeOffset.MinValue,
        };
    }
}
