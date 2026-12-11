namespace PoPunkouterSoftware.Shared;

// Past model-build jobs. The site no longer creates models (UNITE is the Unitree R1 only), but jobs already stored
// in the _model_jobs table still show in the history, so their shape stays as stored.

/// <summary>One past model build and its trip through the pipeline, as stored.</summary>
public sealed class ModelImportJobDto
{
    public string Id { get; set; } = "";
    public string ModelId { get; set; } = "";
    public string FileName { get; set; } = "";
    public long Bytes { get; set; }
    public bool Primitive { get; set; }
    public string? RemoteJobId { get; set; }
    public string State { get; set; } = ModelImportStates.Running;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public List<ModelImportStepDto> Steps { get; set; } = [];
    public List<string> Log { get; set; } = [];
    public ModelImportResultDto? Result { get; set; }
    public string? Error { get; set; }
}

public sealed class ModelImportStepDto
{
    public string Name { get; set; } = "";
    public string State { get; set; } = ModelImportStates.Pending;
}

/// <summary>The builder's summary as stored with a past job.</summary>
public sealed class ModelImportResultDto
{
    public bool Ok { get; set; }
    public string Id { get; set; } = "";
    public string? Convention { get; set; }
    public string? Kind { get; set; }
    public int Bodies { get; set; }
    public int Joints { get; set; }
    public int RolesMapped { get; set; }
    public int RolesTotal { get; set; }
    public double? MassKg { get; set; }
    public double? HeightM { get; set; }
    public string? OutDir { get; set; }
    public List<string> Warnings { get; set; } = [];
    public string? Error { get; set; }
}

public static class ModelImportStates
{
    public const string Pending = "pending";
    public const string Running = "running";
    public const string Done = "done";
    public const string Failed = "failed";

    public static readonly string[] All = [Pending, Running, Done, Failed];
}
