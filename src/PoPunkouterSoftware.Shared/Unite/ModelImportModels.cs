using FluentValidation;

namespace PoPunkouterSoftware.Shared;

// ─── Add a model (Step 1): upload a rigged skinned mesh or build a non-skinned primitive model (RULES.md C1) ─

/// <summary>
/// Body of <c>POST /api/global/models/primitive</c>: make a non-skinned creature or object from a built-in preset
/// (<c>docs/unite/tools/unite_primitive.py</c>). It has no rig and no skinned mesh; its MuJoCo shapes are its visuals.
/// </summary>
public sealed class ModelPrimitiveRequest
{
    /// <summary>The model id it becomes (<c>docs/unite/creatures/&lt;id&gt;</c>).</summary>
    public string Id { get; set; } = "";

    /// <summary>One of <see cref="ModelPrimitives.Kinds"/>.</summary>
    public string Kind { get; set; } = ModelPrimitives.Worm;

    /// <summary>Worm: how many capsules the worm has, head included (2–7).</summary>
    public int Segments { get; set; } = ModelPrimitives.DefaultSegments;

    /// <summary>Spider: number of legs (4, 6, or 8).</summary>
    public int Legs { get; set; } = ModelPrimitives.DefaultLegs;

    /// <summary>Chair: include armrests.</summary>
    public bool Armrests { get; set; }

    /// <summary>Cabinet: number of hinged doors (1 or 2).</summary>
    public int Doors { get; set; } = ModelPrimitives.DefaultDoors;

    /// <summary>Cabinet: passive (unactuated) doors and drawer when true; motorized when false.</summary>
    public bool Passive { get; set; }

    /// <summary>Replace an earlier imported or generated model with the same id.</summary>
    public bool Force { get; set; }
}

/// <summary>Built-in non-skinned primitive presets and their limits (mirrors <c>unite_primitive.py</c>).</summary>
public static class ModelPrimitives
{
    public const string Worm = "worm";
    public const string Spider = "spider";
    public const string Chair = "chair";
    public const string Cabinet = "cabinet";

    public const int MinSegments = 2;
    public const int MaxSegments = 7;
    public const int DefaultSegments = 3;

    public const int DefaultLegs = 8;
    public static readonly int[] SpiderLegCounts = [4, 6, 8];

    public const int DefaultDoors = 2;
    public static readonly int[] CabinetDoorCounts = [1, 2];

    public const int MaxMjcfBytes = 65536;

    public static readonly string[] Kinds = [Worm, Spider, Chair, Cabinet];
    public static readonly string[] ContractKinds = ["auto", "free", "worm", "arachnid", "quadruped", "wheeled", "humanoid"];
    public static readonly string[] SaveContractKinds = ["free", "worm", "arachnid", "quadruped", "wheeled", "humanoid"];
    public static readonly string[] Categories = ["auto", "creature", "object"];

    /// <summary>Each worm segment behind the head has a pitch and a yaw motor.</summary>
    public static int Motors(int segments) => 2 * (segments - 1);

    /// <summary>Each spider leg has coxa, femur and tibia motors.</summary>
    public static int SpiderMotors(int legs) => 3 * legs;

    /// <summary>Checks the UNITE model id rule (lowercase letters, digits or _, starting with a letter, 2–32 chars; matches the 3D live player and cloud store).</summary>
    public static bool IsValidModelId(string? id) =>
        BehaviourIds.IsValid(id) && id!.Length is >= 2 and <= 32 && !id.Contains('-');
}

public sealed class ModelPrimitiveRequestValidator : AbstractValidator<ModelPrimitiveRequest>
{
    public ModelPrimitiveRequestValidator()
    {
        RuleFor(x => x.Id)
            .Must(ModelPrimitives.IsValidModelId)
            .WithMessage("Use a short lowercase id like worm3 or wood_chair: letters, digits or _, starting with a letter.");
        RuleFor(x => x.Kind)
            .Must(k => ModelPrimitives.Kinds.Contains(k))
            .WithMessage("Choose a valid preset: worm, spider, chair, or cabinet.");
        When(x => x.Kind == ModelPrimitives.Worm, () =>
            RuleFor(x => x.Segments)
                .InclusiveBetween(ModelPrimitives.MinSegments, ModelPrimitives.MaxSegments)
                .WithMessage($"A worm has {ModelPrimitives.MinSegments} to {ModelPrimitives.MaxSegments} segments."));
        When(x => x.Kind == ModelPrimitives.Spider, () =>
            RuleFor(x => x.Legs)
                .Must(l => ModelPrimitives.SpiderLegCounts.Contains(l))
                .WithMessage("A spider has 4, 6, or 8 legs."));
        When(x => x.Kind == ModelPrimitives.Cabinet, () =>
            RuleFor(x => x.Doors)
                .Must(d => ModelPrimitives.CabinetDoorCounts.Contains(d))
                .WithMessage("A cabinet has 1 or 2 doors."));
    }
}

/// <summary>
/// Body of <c>POST /api/global/models/generate</c>: describe any non-skinned creature or object in plain English
/// and get back a MuJoCo-verified MJCF + 3D preview payload (via Azure AI Foundry + <c>unite_primitive.py</c>).
/// </summary>
public sealed class ModelGenerateRequest
{
    /// <summary>Plain-English description of the creature or object to build.</summary>
    public string Prompt { get; set; } = "";

    /// <summary>Optional suggested lowercase id; generated automatically when empty.</summary>
    public string? Id { get; set; }

    /// <summary>Category hint: <c>auto</c>, <c>creature</c>, or <c>object</c>.</summary>
    public string Category { get; set; } = "auto";

    /// <summary>UNITE archetype hint: <c>auto</c>, <c>free</c>, <c>worm</c>, <c>arachnid</c>, <c>quadruped</c>, <c>wheeled</c>.</summary>
    public string Kind { get; set; } = "auto";

    /// <summary>Null = let AI decide; true = motorized joints; false = rigid or passive joints only.</summary>
    public bool? Actuated { get; set; }

    /// <summary>Optional refinement instructions applied to <see cref="PreviousMjcf"/>.</summary>
    public string? Feedback { get; set; }

    /// <summary>Optional previous MJCF XML being refined.</summary>
    public string? PreviousMjcf { get; set; }
}

public sealed class ModelGenerateRequestValidator : AbstractValidator<ModelGenerateRequest>
{
    public ModelGenerateRequestValidator()
    {
        RuleFor(x => x.Prompt)
            .Must(p => !string.IsNullOrWhiteSpace(p) && p.Trim().Length is >= 3 and <= 1500)
            .WithMessage("Describe the creature or object in 3 to 1500 characters.");
        RuleFor(x => x.Category)
            .Must(c => ModelPrimitives.Categories.Contains(c))
            .WithMessage("Category must be auto, creature, or object.");
        RuleFor(x => x.Kind)
            .Must(k => ModelPrimitives.ContractKinds.Contains(k))
            .WithMessage("Archetype must be auto, free, worm, arachnid, quadruped, wheeled, or humanoid.");
        When(x => !string.IsNullOrWhiteSpace(x.Id), () =>
            RuleFor(x => x.Id)
                .Must(ModelPrimitives.IsValidModelId)
                .WithMessage("Model id must be lowercase letters, digits or _, starting with a letter (2–32 chars)."));
        When(x => !string.IsNullOrWhiteSpace(x.Feedback), () =>
            RuleFor(x => x.Feedback)
                .MaximumLength(1000)
                .WithMessage("Refinement feedback must be 1000 characters or fewer."));
        When(x => !string.IsNullOrEmpty(x.PreviousMjcf), () =>
            RuleFor(x => x.PreviousMjcf)
                .MaximumLength(ModelPrimitives.MaxMjcfBytes)
                .WithMessage($"Previous MJCF must be under {ModelPrimitives.MaxMjcfBytes} characters."));
    }
}

/// <summary>Body of <c>POST /api/global/models/preview-mjcf</c>: compile &amp; preview custom/edited MJCF without saving.</summary>
public sealed class ModelPreviewMjcfRequest
{
    public string Mjcf { get; set; } = "";
    public string Kind { get; set; } = "free";
    public string Category { get; set; } = "auto";
}

public sealed class ModelPreviewMjcfRequestValidator : AbstractValidator<ModelPreviewMjcfRequest>
{
    public ModelPreviewMjcfRequestValidator()
    {
        RuleFor(x => x.Mjcf)
            .Must(xml => !string.IsNullOrWhiteSpace(xml) && xml.Length <= ModelPrimitives.MaxMjcfBytes)
            .WithMessage($"Provide valid MJCF XML (up to {ModelPrimitives.MaxMjcfBytes} characters).");
        RuleFor(x => x.Kind)
            .Must(k => ModelPrimitives.SaveContractKinds.Contains(k))
            .WithMessage("Kind must be free, worm, arachnid, quadruped, wheeled, or humanoid.");
        RuleFor(x => x.Category)
            .Must(c => ModelPrimitives.Categories.Contains(c))
            .WithMessage("Category must be auto, creature, or object.");
    }
}

/// <summary>Body of <c>POST /api/global/models/preview-preset</c>: compile a built-in preset for live 3D preview.</summary>
public sealed class ModelPreviewPresetRequest
{
    public string Kind { get; set; } = ModelPrimitives.Worm;
    public int Segments { get; set; } = ModelPrimitives.DefaultSegments;
    public int Legs { get; set; } = ModelPrimitives.DefaultLegs;
    public bool Armrests { get; set; }
    public int Doors { get; set; } = ModelPrimitives.DefaultDoors;
    public bool Passive { get; set; }
}

public sealed class ModelPreviewPresetRequestValidator : AbstractValidator<ModelPreviewPresetRequest>
{
    public ModelPreviewPresetRequestValidator()
    {
        RuleFor(x => x.Kind)
            .Must(k => ModelPrimitives.Kinds.Contains(k))
            .WithMessage("Choose a valid preset: worm, spider, chair, or cabinet.");
        When(x => x.Kind == ModelPrimitives.Worm, () =>
            RuleFor(x => x.Segments)
                .InclusiveBetween(ModelPrimitives.MinSegments, ModelPrimitives.MaxSegments)
                .WithMessage($"A worm has {ModelPrimitives.MinSegments} to {ModelPrimitives.MaxSegments} segments."));
        When(x => x.Kind == ModelPrimitives.Spider, () =>
            RuleFor(x => x.Legs)
                .Must(l => ModelPrimitives.SpiderLegCounts.Contains(l))
                .WithMessage("A spider has 4, 6, or 8 legs."));
        When(x => x.Kind == ModelPrimitives.Cabinet, () =>
            RuleFor(x => x.Doors)
                .Must(d => ModelPrimitives.CabinetDoorCounts.Contains(d))
                .WithMessage("A cabinet has 1 or 2 doors."));
    }
}

/// <summary>Body of <c>POST /api/global/models/custom</c>: save a previewed programmatic MJCF into <c>docs/unite/creatures/&lt;id&gt;</c>.</summary>
public sealed class ModelCustomCreateRequest
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "free";
    public string Category { get; set; } = "auto";
    public string? Description { get; set; }
    public string Mjcf { get; set; } = "";
    public string? AiModel { get; set; }
    public bool Force { get; set; }
}

public sealed class ModelCustomCreateRequestValidator : AbstractValidator<ModelCustomCreateRequest>
{
    public ModelCustomCreateRequestValidator()
    {
        RuleFor(x => x.Id)
            .Must(ModelPrimitives.IsValidModelId)
            .WithMessage("Use a short lowercase id like spider8 or oak_chair: letters, digits or _, starting with a letter.");
        RuleFor(x => x.Kind)
            .Must(k => ModelPrimitives.SaveContractKinds.Contains(k))
            .WithMessage("Kind must be free, worm, arachnid, quadruped, wheeled, or humanoid.");
        RuleFor(x => x.Category)
            .Must(c => ModelPrimitives.Categories.Contains(c))
            .WithMessage("Category must be auto, creature, or object.");
        RuleFor(x => x.Mjcf)
            .Must(xml => !string.IsNullOrWhiteSpace(xml) && xml.Length <= ModelPrimitives.MaxMjcfBytes)
            .WithMessage($"Provide valid MJCF XML (up to {ModelPrimitives.MaxMjcfBytes} characters).");
        When(x => !string.IsNullOrWhiteSpace(x.Description), () =>
            RuleFor(x => x.Description)
                .MaximumLength(1500)
                .WithMessage("Description must be 1500 characters or fewer."));
    }
}

/// <summary>One compiled MuJoCo primitive geom in world home pose for the live Three.js preview.</summary>
public sealed class ModelPreviewGeomDto
{
    public string Name { get; set; } = "";
    public string Body { get; set; } = "";

    /// <summary>sphere, capsule, ellipsoid, cylinder, or box.</summary>
    public string Type { get; set; } = "box";

    /// <summary>World position [x, y, z] in metres (MuJoCo Z-up).</summary>
    public double[] Pos { get; set; } = [0, 0, 0];

    /// <summary>Row-major 3×3 rotation matrix from MuJoCo <c>d.geom_xmat</c>.</summary>
    public double[] Mat { get; set; } = [1, 0, 0, 0, 1, 0, 0, 0, 1];

    /// <summary>MuJoCo geom_size [a, b, c].</summary>
    public double[] Size { get; set; } = [0.1, 0.1, 0.1];

    /// <summary>RGBA colour in [0, 1].</summary>
    public double[] Rgba { get; set; } = [0.7, 0.7, 0.7, 1];
}

/// <summary>World-space axis-aligned bounding box of a previewed model (metres, Z-up).</summary>
public sealed class ModelPreviewBoundsDto
{
    public double[] Min { get; set; } = [-0.25, -0.25, 0];
    public double[] Max { get; set; } = [0.25, 0.25, 0.5];
}

/// <summary>MuJoCo-verified preview response for AI-generated, preset, or edited programmatic models.</summary>
public sealed class ModelGeneratePreviewDto
{
    public bool Ok { get; set; }
    public string SuggestedId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Kind { get; set; } = "free";
    public string Category { get; set; } = "object";
    public string Description { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Mjcf { get; set; } = "";
    public string? Model { get; set; }
    public string RootBody { get; set; } = "";
    public int Bodies { get; set; }
    public int Joints { get; set; }
    public int Actuators { get; set; }
    public double MassKg { get; set; }
    public double LengthM { get; set; }
    public double WidthM { get; set; }
    public double HeightM { get; set; }
    public ModelPreviewBoundsDto Bounds { get; set; } = new();
    public List<ModelPreviewGeomDto> Geoms { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public string? Error { get; set; }
}

/// <summary><c>GET /api/global/models/import</c>: whether this host can import models, and the recent imports.</summary>
public sealed class ModelImportStatusDto
{
    /// <summary>True when models can be added here: on the PC with the repo tools, or on Azure through the UNITE tools service.</summary>
    public bool Available { get; set; }

    /// <summary>True when Azure AI Foundry is enabled for plain-English model generation.</summary>
    public bool AiAvailable { get; set; }

    /// <summary>Why it is not available (live site, importer missing), in plain words.</summary>
    public string? Reason { get; set; }

    /// <summary>Largest file accepted, in megabytes.</summary>
    public int MaxMegabytes { get; set; }

    /// <summary>True when a rigged mesh can be uploaded on this host (the PC with Blender); models made from code may still work.</summary>
    public bool UploadAvailable { get; set; }

    /// <summary>Why a mesh upload is not available here, in plain words.</summary>
    public string? UploadReason { get; set; }

    /// <summary>True on the Azure site: new models are built by the UNITE tools service and kept in the blob store.</summary>
    public bool Cloud { get; set; }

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

    /// <summary>A creature or object made from code has nothing to upload, convert or skin.</summary>
    public static readonly string[] Primitive = [Physics, Checks, Catalogue];

    /// <summary>The label for a step of a job; a model made from code names its steps without a mesh.</summary>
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

    public static readonly string[] All = [Pending, Running, Done, Failed];
}

/// <summary>One upload or programmatic build and its trip through the pipeline.</summary>
public sealed class ModelImportJobDto
{
    public string Id { get; set; } = "";

    /// <summary>The model id it becomes (<c>docs/unite/creatures/&lt;id&gt;</c>).</summary>
    public string ModelId { get; set; } = "";
    public string FileName { get; set; } = "";
    public long Bytes { get; set; }

    /// <summary>True for a model made from code (no upload, no skin): its steps are <see cref="ModelImportSteps.Primitive"/>.</summary>
    public bool Primitive { get; set; }

    /// <summary>The UNITE tools service's own job id when built in Azure, persisted so App Service F1 recycles can keep polling it.</summary>
    public string? RemoteJobId { get; set; }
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

/// <summary>The importer's summary (<c>unite_import.py --json</c> / <c>unite_primitive.py --json</c>).</summary>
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

    /// <summary>Step 1 · Add a model (FBX/GLB upload or programmatic primitive model on this PC).</summary>
    public bool CanImportModels { get; set; }
    public string? ImportUnavailableReason { get; set; }

    /// <summary>Step 1 · Delete model (and the models/brains part of Delete ALL): on the PC only, models are repo files.</summary>
    public bool CanDeleteModels { get; set; }
    public string? DeleteModelsUnavailableReason { get; set; }

    /// <summary>True when models made on the Azure site (the blob store) can be deleted here.</summary>
    public bool CanDeleteCloudModels { get; set; }

    /// <summary>Ids of the models kept in the blob store rather than the repo.</summary>
    public List<string> CloudModels { get; set; } = [];

    /// <summary>Model ids currently deployed in sibling UNITE apps (protected from deletion).</summary>
    public List<string> DeployedModels { get; set; } = [];

    /// <summary>Step 3 · Laptop training (local PowerShell trainer / chunked pipeline).</summary>
    public bool CanTrainLaptop { get; set; }
    public bool HasLaptopGpu { get; set; }

    /// <summary>True when running locally on Windows ARM64 (no native ARM64 PyTorch/MuJoCo wheels or NVIDIA GPU; CPU runs emulated).</summary>
    public bool IsArm64 { get; set; }

    /// <summary>Plain-English local platform caveat shown to the user (e.g. ARM64 x64-emulation notice), or null.</summary>
    public string? LaptopTrainingNote { get; set; }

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
