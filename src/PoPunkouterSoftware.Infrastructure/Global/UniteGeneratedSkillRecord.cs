using System.Text.Json;
using System.Text.Json.Nodes;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// An AI-generated UNITE reward plug-in stored in <c>UniteBehaviours</c> under partition <c>_skills</c>,
/// row <c>skill-&lt;id&gt;</c>. Shared between Azure and localhost so a skill generated on Step 2 can train
/// immediately on either Laptop or Google Cloud without a rebuild or git push.
/// </summary>
public sealed record UniteGeneratedSkillRecord
{
    public string SkillId { get; init; } = "";
    public string Label { get; init; } = "";
    public string Base { get; init; } = BehaviourSkills.Stand;
    public List<string> BodyTypes { get; init; } = [];
    public List<string> Words { get; init; } = [];
    public UniteSkillCommandDto? Command { get; init; }
    public string Code { get; init; } = "";
    public string CodeSha256 { get; init; } = "";
    public string Prompt { get; init; } = "";
    public string Model { get; init; } = "";
    public bool SmokeVerified { get; init; }
    public List<string> SmokeTerms { get; init; } = [];
    public DateTimeOffset UpdatedAt { get; init; }

    public UniteSkillDto ToSkillDto() => new()
    {
        Id = SkillId,
        Label = Label,
        BodyTypes = [.. BodyTypes],
        Words = [.. Words],
        Base = Base,
        Command = Command,
        Reward = $"{SkillId}.py:reward",
        Generated = true,
        SmokeVerified = SmokeVerified,
        CodeSha256 = CodeSha256,
        SupportsGpu = SkillPluginValidator.SupportsGpu(Code),
    };

    public GeneratedSkillSummaryDto ToSummaryDto() => new()
    {
        SkillId = SkillId,
        Label = Label,
        Base = Base,
        BodyTypes = [.. BodyTypes],
        Words = [.. Words],
        Command = Command,
        Code = Code,
        CodeSha256 = CodeSha256,
        Model = Model,
        SmokeVerified = SmokeVerified,
        SmokeTerms = [.. SmokeTerms],
        UpdatedAt = UpdatedAt,
    };

    /// <summary>
    /// JSON spec consumed by <c>unite_train.py --skill-spec</c> / <c>unite_eval.register_skill_spec</c>.
    /// <paramref name="rewardFileName"/> is the sibling Python file written next to this spec JSON.
    /// </summary>
    public string ToTrainerSpecJson(string rewardFileName)
    {
        var obj = new JsonObject
        {
            ["id"] = SkillId,
            ["label"] = Label,
            ["base"] = Base,
            ["body_types"] = new JsonArray(BodyTypes.Select(b => JsonValue.Create(b)).ToArray<JsonNode?>()),
            ["words"] = new JsonArray(Words.Select(w => JsonValue.Create(w)).ToArray<JsonNode?>()),
            ["reward"] = $"{rewardFileName}:reward",
        };
        if (Command is { } c)
        {
            var cmd = new JsonObject();
            if (c.Vx is { Length: 2 })
                cmd["vx"] = new JsonArray(c.Vx[0], c.Vx[1]);
            if (c.Vy is { Length: 2 })
                cmd["vy"] = new JsonArray(c.Vy[0], c.Vy[1]);
            if (c.Wz is { Length: 2 })
                cmd["wz"] = new JsonArray(c.Wz[0], c.Wz[1]);
            if (c.StillProb is { } sp)
                cmd["still_prob"] = sp;
            if (cmd.Count > 0)
                obj["command"] = cmd;
        }
        return obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}
