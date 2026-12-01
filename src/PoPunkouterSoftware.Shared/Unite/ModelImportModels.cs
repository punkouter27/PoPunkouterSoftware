namespace PoPunkouterSoftware.Shared;

// ─── Add a model (Step 1): upload a rigged skinned mesh, UNITE builds the rest (RULES.md C1) ─────────────────

/// <summary><c>GET /api/global/models/import</c>: whether this host can import models, and the recent imports.</summary>
public sealed class ModelImportStatusDto
{
    /// <summary>True only when this app runs on the PC with docs/unite/tools/unite_import.py beside it.</summary>
    public bool Available { get; set; }

    /// <summary>Why it is not available (live site, importer missing), in plain words.</summary>
    public string? Reason { get; set; }

    /// <summary>Largest file accepted, in megabytes.</summary>
    public int MaxMegabytes { get; set; }

    /// <summary>Newest first.</summary>
    public List<ModelImportJobDto> Jobs { get; set; } = [];
}

/// <summary>The UNITE pipeline an uploaded mesh goes through, in order.</summary>
public static class ModelImportSteps
{
    public const string Upload = "upload";
    public const string Convert = "convert";
    public const string Physics = "physics";
    public const string Skin = "skin";
    public const string Checks = "checks";
    public const string Catalogue = "catalogue";

    public static readonly string[] All = [Upload, Convert, Physics, Skin, Checks, Catalogue];

    public static string Label(string step) => step switch
    {
        Upload => "Upload the mesh",
        Convert => "Read the rig (FBX → glTF)",
        Physics => "Work out bodies, joints, masses and roles",
        Skin => "Bind the mesh as the model's skin",
        Checks => "UNITE checks (model and skin)",
        Catalogue => "Add it to the model list",
        _ => step,
    };
}

public static class ModelImportStates
{
    public const string Pending = "pending";
    public const string Running = "running";
    public const string Done = "done";
    public const string Failed = "failed";
}

/// <summary>One upload and its trip through the pipeline.</summary>
public sealed class ModelImportJobDto
{
    public string Id { get; set; } = "";

    /// <summary>The model id it becomes (<c>docs/unite/creatures/&lt;id&gt;</c>).</summary>
    public string ModelId { get; set; } = "";
    public string FileName { get; set; } = "";
    public long Bytes { get; set; }
    public string State { get; set; } = ModelImportStates.Running;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }

    /// <summary>Each step of <see cref="ModelImportSteps.All"/> with its state.</summary>
    public List<ModelImportStepDto> Steps { get; set; } = [];

    /// <summary>The last lines the importer printed.</summary>
    public List<string> Log { get; set; } = [];

    public ModelImportResultDto? Result { get; set; }
    public string? Error { get; set; }
}

public sealed class ModelImportStepDto
{
    public string Name { get; set; } = "";
    public string State { get; set; } = ModelImportStates.Pending;
}

/// <summary>The importer's summary (<c>unite_import.py --json</c>).</summary>
public sealed class ModelImportResultDto
{
    public bool Ok { get; set; }
    public string Id { get; set; } = "";
    public string? Convention { get; set; }
    public int Bodies { get; set; }
    public int Joints { get; set; }
    public int RolesMapped { get; set; }
    public int RolesTotal { get; set; }
    public double? MassKg { get; set; }
    public string? OutDir { get; set; }
    public List<string> Warnings { get; set; } = [];
    public string? Error { get; set; }
}

/// <summary>The form fields that come with the uploaded file (multipart).</summary>
public static class ModelImportFields
{
    public const string File = "file";
    public const string Id = "id";
    public const string HeightM = "heightM";
    public const string MassKg = "massKg";
    public const string Convention = "convention";

    /// <summary>auto, mixamo, ue5 or generic (unite_import.py --convention).</summary>
    public static readonly string[] Conventions = ["auto", "mixamo", "ue5", "generic"];

    public static readonly string[] Extensions = [".glb", ".fbx"];
}
