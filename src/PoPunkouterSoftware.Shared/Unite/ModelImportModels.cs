using FluentValidation;

namespace PoPunkouterSoftware.Shared;

// ─── Add a model (Step 1): upload a rigged skinned mesh, UNITE builds the rest (RULES.md C1) ─────────────────

/// <summary>
/// Body of <c>POST /api/global/models/primitive</c>: make a simple creature from code (owner, 2026-12-05). It has no rig
/// and no skinned mesh; its MuJoCo shapes are its only visuals (<c>docs/unite/tools/unite_primitive.py</c>).
/// </summary>
public sealed class ModelPrimitiveRequest
{
    /// <summary>The model id it becomes (<c>docs/unite/creatures/&lt;id&gt;</c>).</summary>
    public string Id { get; set; } = "";

    /// <summary>One of <see cref="ModelPrimitives.Kinds"/>.</summary>
    public string Kind { get; set; } = ModelPrimitives.Worm;

    /// <summary>How many capsules the worm has, head included.</summary>
    public int Segments { get; set; } = ModelPrimitives.DefaultSegments;

    /// <summary>Replace an earlier imported or generated model with the same id.</summary>
    public bool Force { get; set; }
}

/// <summary>The simple creatures the site can make from code, and their limits (the same as unite_primitive.py).</summary>
public static class ModelPrimitives
{
    public const string Worm = "worm";
    public const int MinSegments = 2;
    public const int MaxSegments = 7;
    public const int DefaultSegments = 3;

    public static readonly string[] Kinds = [Worm];

    /// <summary>Each segment behind the head has a pitch and a yaw motor.</summary>
    public static int Motors(int segments) => 2 * (segments - 1);
}

public sealed class ModelPrimitiveRequestValidator : AbstractValidator<ModelPrimitiveRequest>
{
    public ModelPrimitiveRequestValidator()
    {
        RuleFor(x => x.Id)
            .Must(id => BehaviourIds.IsValid(id) && id.Length is >= 2 and <= 41 && !id.Contains('-'))
            .WithMessage("Use a short lowercase id like worm3: letters, digits or _, starting with a letter.");
        RuleFor(x => x.Kind).Must(k => ModelPrimitives.Kinds.Contains(k)).WithMessage("The creature must be a worm.");
        RuleFor(x => x.Segments).InclusiveBetween(ModelPrimitives.MinSegments, ModelPrimitives.MaxSegments)
            .WithMessage($"A worm has {ModelPrimitives.MinSegments} to {ModelPrimitives.MaxSegments} segments.");
    }
}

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

    /// <summary>A creature made from code has nothing to upload, convert or skin.</summary>
    public static readonly string[] Primitive = [Physics, Checks, Catalogue];

    /// <summary>The label for a step of a job; a creature made from code names its steps without a mesh.</summary>
    public static string Label(string step, bool primitive) => primitive
        ? step switch
        {
            Physics => "Build the bodies, joints and motors",
            Checks => "UNITE checks",
            _ => Label(step),
        }
        : Label(step);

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

    /// <summary>True for a creature made from code (no upload, no skin): its steps are <see cref="ModelImportSteps.Primitive"/>.</summary>
    public bool Primitive { get; set; }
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

/// <summary>The form fields that come with the uploaded file (multipart).</summary>
public static class ModelImportFields
{
    public const string File = "file";
    public const string Id = "id";
    public const string HeightM = "heightM";
    public const string MassKg = "massKg";
    public const string Convention = "convention";
    public const string Forward = "forward";
    public const string Force = "force";
    public const string NeutralPose = "neutralPose";

    /// <summary>auto, mixamo, ue5 or generic (unite_import.py --convention).</summary>
    public static readonly string[] Conventions = ["auto", "mixamo", "ue5", "generic"];

    /// <summary>auto or explicit glTF facing axis (unite_import.py --forward).</summary>
    public static readonly string[] Forwards = ["auto", "+x", "-x", "+y", "-y", "+z", "-z"];

    public static readonly string[] Extensions = [".glb", ".fbx"];
}

/// <summary>
/// What the current host can do (<c>GET /api/global/host</c>): differentiates running locally on the owner's PC
/// (full UNITE workshop: FBX import, laptop/GPU training, Mark Complete publishing, Adopt &amp; Export to sibling repos)
/// from running in Azure (cloud mode: browse, edit/AI-generate behaviours, Google Cloud training, watch cloud brains).
/// </summary>
public sealed class GlobalHostCapabilitiesDto
{
    /// <summary>True when running locally in Development with the PoPunkouterSoftware git checkout beside it.</summary>
    public bool IsLocalPc { get; set; }

    /// <summary>Short label for the host badge: <c>Local PC</c> or <c>Azure</c>.</summary>
    public string EnvironmentLabel { get; set; } = "Azure";

    /// <summary>Step 1 · Add a model (FBX/GLB upload through Blender + MuJoCo).</summary>
    public bool CanImportModels { get; set; }
    public string? ImportUnavailableReason { get; set; }

    /// <summary>Step 1 · Delete model (and the models part of Delete ALL): on the PC only, models are repo files.</summary>
    public bool CanDeleteModels { get; set; }
    public string? DeleteModelsUnavailableReason { get; set; }

    /// <summary>Step 3 · Laptop training (local PowerShell trainer / chunked pipeline).</summary>
    public bool CanTrainLaptop { get; set; }
    public bool HasLaptopGpu { get; set; }

    /// <summary>Step 3 · Google Cloud Spot VM training.</summary>
    public bool CanTrainCloud { get; set; }
    public string CloudMode { get; set; } = "unconfigured";

    /// <summary>Step 5 · Mark Complete (publish to stpobrains + write brains.json and run report).</summary>
    public bool CanPublish { get; set; }

    /// <summary>Step 6 · Adopt &amp; Export into local sibling repos.</summary>
    public bool CanExportToRepos { get; set; }

    /// <summary>Step 2 · AI skill reward plug-in generation (Azure AI Foundry).</summary>
    public bool CanGenerateSkills { get; set; }
}
