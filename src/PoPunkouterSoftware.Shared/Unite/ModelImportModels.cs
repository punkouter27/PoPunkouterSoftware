namespace PoPunkouterSoftware.Shared;

// ─── Add a model (Step 1): DTOs for rigged mesh upload and programmatic primitive models ───

/// <summary>Body of <c>POST /api/global/models/primitive</c>.</summary>
public sealed class ModelPrimitiveRequest
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = ModelPrimitives.Worm;
    public int Segments { get; set; } = ModelPrimitives.DefaultSegments;
    public int Legs { get; set; } = ModelPrimitives.DefaultLegs;
    public bool Armrests { get; set; }
    public int Doors { get; set; } = ModelPrimitives.DefaultDoors;
    public bool Passive { get; set; }
    public bool Force { get; set; }
}

/// <summary>Body of <c>POST /api/global/models/generate</c>.</summary>
public sealed class ModelGenerateRequest
{
    public string Prompt { get; set; } = "";
    public string? Id { get; set; }
    public string Category { get; set; } = "auto";
    public string Kind { get; set; } = "auto";
    public bool? Actuated { get; set; }
    public string? Feedback { get; set; }
    public string? PreviousMjcf { get; set; }

    /// <summary>Optional base64 data URL (PNG/JPEG/WebP) of a reference sketch/photo for Azure Vision image-to-MJCF.</summary>
    public string? ImageDataUrl { get; set; }
}

/// <summary>Body of <c>POST /api/global/models/preview-mjcf</c>.</summary>
public sealed class ModelPreviewMjcfRequest
{
    public string Mjcf { get; set; } = "";
    public string Kind { get; set; } = "free";
    public string Category { get; set; } = "auto";
}

/// <summary>Body of <c>POST /api/global/models/preview-preset</c>.</summary>
public sealed class ModelPreviewPresetRequest
{
    public string Kind { get; set; } = ModelPrimitives.Worm;
    public int Segments { get; set; } = ModelPrimitives.DefaultSegments;
    public int Legs { get; set; } = ModelPrimitives.DefaultLegs;
    public bool Armrests { get; set; }
    public int Doors { get; set; } = ModelPrimitives.DefaultDoors;
    public bool Passive { get; set; }
}

/// <summary>Body of <c>POST /api/global/models/custom</c>.</summary>
public sealed class ModelCustomCreateRequest
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "free";
    public string Category { get; set; } = "auto";
    public string? Description { get; set; }
    public string Mjcf { get; set; } = "";
    public string? AiModel { get; set; }
    public bool GenerateMesh { get; set; }
    public bool Force { get; set; }
}

/// <summary>One compiled MuJoCo primitive geom in world home pose for the live Three.js preview.</summary>
public sealed class ModelPreviewGeomDto
{
    public string Name { get; set; } = "";
    public string Body { get; set; } = "";
    public string Type { get; set; } = "box";
    public double[] Pos { get; set; } = [0, 0, 0];
    public double[] Mat { get; set; } = [1, 0, 0, 0, 1, 0, 0, 0, 1];
    public double[] Size { get; set; } = [0.1, 0.1, 0.1];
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
    public bool Available { get; set; }
    public bool AiAvailable { get; set; }
    public string? AiReason { get; set; }
    public string? Reason { get; set; }
    public int MaxMegabytes { get; set; }
    public bool UploadAvailable { get; set; }
    public string? UploadReason { get; set; }
    public bool BlenderAvailable { get; set; }
    public bool Cloud { get; set; }
    public List<ModelImportJobDto> Jobs { get; set; } = [];
}

/// <summary>One upload or programmatic build and its trip through the pipeline.</summary>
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
    public int? PreviousLevel { get; set; }
    public int? DetailLevel { get; set; }
    public int? Verts { get; set; }
    public int? Tris { get; set; }
    public List<string> Warnings { get; set; } = [];
    public string? Error { get; set; }
}

/// <summary>One local preflight check reported by <c>GET /api/global/host</c> so setup issues show before starting work.</summary>
public sealed class GlobalPreflightItemDto
{
    public string Name { get; set; } = "";
    public bool Ok { get; set; }
    public string Detail { get; set; } = "";
    public string? FixCommand { get; set; }
    public string? ActionEndpoint { get; set; }
    public string? ActionLabel { get; set; }
}

/// <summary>What the current host can do (<c>GET /api/global/host</c>).</summary>
public sealed class GlobalHostCapabilitiesDto
{
    public bool IsLocalPc { get; set; }
    public string EnvironmentLabel { get; set; } = "Azure";
    public bool CanImportModels { get; set; }
    public string? ImportUnavailableReason { get; set; }
    public bool CanDeleteModels { get; set; }
    public string? DeleteModelsUnavailableReason { get; set; }
    public bool CanDeleteCloudModels { get; set; }
    public List<string> CloudModels { get; set; } = [];
    public List<string> DeployedModels { get; set; } = [];
    public bool CanTrainLaptop { get; set; }
    public bool HasLaptopGpu { get; set; }
    public bool IsArm64 { get; set; }
    public string? LaptopTrainingNote { get; set; }
    public bool CanTrainCloud { get; set; }
    public string CloudMode { get; set; } = "unconfigured";
    public bool CanPublish { get; set; }
    public bool CanExportToRepos { get; set; }
    public bool CanGenerateSkills { get; set; }
    public List<GlobalPreflightItemDto> Preflight { get; set; } = [];
}

/// <summary>
/// Shared Azure Table Storage record (<c>_mesh_overlays</c>) tracking the highest Blender-refined visual mesh
/// (<c>skin.glb</c> + <c>source.blend</c>) stored in <c>stpobrains/creatures/&lt;modelId&gt;/</c> so both Azure and
/// localhost see the same <see cref="DetailLevel"/> across built-in and cloud models without changing physics contracts.
/// </summary>
public sealed class UniteMeshOverlayRecord
{
    public string ModelId { get; set; } = "";
    public int DetailLevel { get; set; }
    public int? Verts { get; set; }
    public int? Tris { get; set; }
    public bool HasBlend { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

/// <summary>Response of <c>POST /api/global/models/{id}/sync-mesh</c> (pulling a cloud-refined mesh into the local repo).</summary>
public sealed class MeshSyncResultDto
{
    public string ModelId { get; set; } = "";
    public int DetailLevel { get; set; }
    public int FilesSynced { get; set; }
    public string Message { get; set; } = "";
}
