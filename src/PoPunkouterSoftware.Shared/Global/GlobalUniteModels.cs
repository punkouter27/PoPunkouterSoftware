using System.Text.Json;
using System.Text.Json.Serialization;

namespace PoPunkouterSoftware.Shared;

// ─── UNITE ──────────────────────────────────────────────────────────────────

public sealed class GlobalUniteDto
{
    public DateTimeOffset? Generated { get; set; }

    /// <summary>The UNITE contract version (RULES.md R46); empty in a snapshot crawled before R46.</summary>
    public GlobalUniteContractDto Contract { get; set; } = new();
    public GlobalUniteRulesDto Rules { get; set; } = new();
    public GlobalUniteRulesDto Changelog { get; set; } = new();
    public List<GlobalUniteDocumentDto> Documents { get; set; } = [];
    public List<GlobalCreatureDto> Creatures { get; set; } = [];

    /// <summary>The brain store index (<c>docs/unite/brains.json</c>): every published brain and whether it is portable.</summary>
    public List<GlobalUniteBrainDto> Brains { get; set; } = [];
}

/// <summary>One published brain from <c>docs/unite/brains.json</c>.</summary>
public sealed class GlobalUniteBrainDto
{
    public string Name { get; set; } = "";
    public string? App { get; set; }
    public string? Creature { get; set; }
    public string? Skill { get; set; }

    /// <summary><c>release</c>, <c>dev</c> or <c>legacy</c> as the store has it.</summary>
    public string? Status { get; set; }

    /// <summary>Passed all 10 test conditions: every app may load it unchanged.</summary>
    public bool Portable { get; set; }

    /// <summary>UNITE v4 scope and ready; null in a v3 entry.</summary>
    public string? Scope { get; set; }
    public bool? Ready { get; set; }
    public string? Published { get; set; }

    /// <summary>The <c>.onnx</c> file name in the store.</summary>
    public string? File { get; set; }

    /// <summary>The UNITE contract major (R46) the brain was built for; null in a snapshot crawled before it was recorded.</summary>
    public int? ContractMajor { get; set; }
}

/// <summary>
/// The UNITE contract version, MAJOR.MINOR (RULES.md R46). The major is the integer <c>contract_version</c> in every
/// contract.json: brains and apps work together only within one major. The minor marks compatible changes.
/// </summary>
public sealed class GlobalUniteContractDto
{
    public int Major { get; set; }
    public int Minor { get; set; }

    /// <summary><c>v1.0</c>; null in a snapshot crawled before R46.</summary>
    public string? Label { get; set; }
}

public sealed class GlobalUniteRulesDto
{
    public string? Path { get; set; }
    public string? Sha256 { get; set; }
    public string Markdown { get; set; } = "";
}

public sealed class GlobalUniteDocumentDto
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public long Bytes { get; set; }
}

public sealed class GlobalCreatureDto
{
    public string Id { get; set; } = "";

    /// <summary>The UNITE contract major this model is built for (<c>contract_version</c> in its contract.json, R46).</summary>
    public int? ContractVersion { get; set; }
    public string Kind { get; set; } = "";
    public int Joints { get; set; }
    public int RolesTotal { get; set; }
    public int RolesMapped { get; set; }
    public List<string> HeldOutside { get; set; } = [];
    public int? Obs { get; set; }
    public int? Action { get; set; }
    public double? Timestep { get; set; }
    public double? ControlDt { get; set; }
    public bool Hardware { get; set; }
    public string? Source { get; set; }
    public DateTimeOffset? GeneratedAt { get; set; }
    public string? Notes { get; set; }
    public string? InterfaceSha { get; set; }
    public int Meshes { get; set; }

    /// <summary>Rig + skinned mesh files (.fbx / .glb / .gltf) in the creature package, outside the rigid <c>meshes/</c>.</summary>
    public List<string> Skinned { get; set; } = [];
    public Dictionary<string, long> Files { get; set; } = [];

    /// <summary>Made on the Azure site and kept in the blob store (stpobrains/creatures/&lt;id&gt;/), not in the repo.</summary>
    public bool Cloud { get; set; }
}


// ─── UNITE gallery (scripts/global/unite_gallery.py → App_Data/global/unite_gallery/gallery.json) ─────────

/// <summary>What the /global/unite/gallery and /global/unite/live pages show: every creature, its GIFs and brains.</summary>
public sealed class GlobalUniteGalleryDto
{
    public int GalleryVersion { get; set; }
    public DateTimeOffset? Generated { get; set; }
    public List<GlobalUniteGalleryCreatureDto> Creatures { get; set; } = [];

    /// <summary>The 10 eval corners of <c>training-envelope.json</c> (<c>eval.corners</c>), name to spec.</summary>
    public Dictionary<string, Dictionary<string, System.Text.Json.JsonElement>> Corners { get; set; } = [];

    /// <summary>Sensor-noise levels the sensor_noise corner uses (<c>obs_noise_min_std</c> plus <c>gyro_bias</c>).</summary>
    public Dictionary<string, double> NoiseStd { get; set; } = [];
}

public sealed class GlobalUniteGalleryCreatureDto
{
    public string Id { get; set; } = "";
    public string? Kind { get; set; }
    public string? Morphology16 { get; set; }
    public string? Interface16 { get; set; }
    public string? MujocoVersion { get; set; }

    /// <summary>The UNITE contract major (R46) of the body's contract; brains of another major do not play on it.</summary>
    public int? ContractMajor { get; set; }

    /// <summary>Turntable GIF of the body, relative to the gallery folder.</summary>
    public string? Gif { get; set; }

    /// <summary>Turntable GIF of the rig + skinned mesh <c>skin.glb</c>, starting at the front (Step 1 model card),
    /// relative to the gallery folder; null when the model has no mesh.</summary>
    public string? MeshGif { get; set; }

    /// <summary>The generated browser runtime (<c>emit_contract.py --emit-js</c>), relative to the gallery folder.</summary>
    public string? Runtime { get; set; }
    public double ControlDt { get; set; }
    public GlobalUniteTerminationDto Termination { get; set; } = new();

    /// <summary>The creature's files the live player loads: scene.xml, creature.xml, contract.json, meshes/*.</summary>
    public List<string> Files { get; set; } = [];

    /// <summary>
    /// The rigged skinned mesh (UNITE R47), relative to the creature folder: <c>skin.glb</c>, or null when the
    /// creature has none. The live player draws it driven by the MuJoCo body transforms.
    /// </summary>
    public string? Skin { get; set; }
    public List<GlobalUniteGalleryBrainDto> Brains { get; set; } = [];

    /// <summary>Made on the Azure site and kept in the blob store; its files are served from there.</summary>
    public bool Cloud { get; set; }
}

/// <summary>R36 termination thresholds from <c>training-envelope.json</c>.</summary>
public sealed class GlobalUniteTerminationDto
{
    public double FallHeightFrac { get; set; } = 0.55;
    public double FallUprightMin { get; set; } = 0.3;
}

public sealed class GlobalUniteGalleryBrainDto
{
    public string Name { get; set; } = "";
    public string? App { get; set; }
    public string? Skill { get; set; }
    public string? Status { get; set; }
    public bool Portable { get; set; }
    public string? Published { get; set; }
    public string PolicySha256 { get; set; } = "";

    /// <summary>6 s of the brain on nominal Earth, relative to the gallery folder; null when it could not be rendered.</summary>
    public string? Gif { get; set; }

    /// <summary>The trainer-side trajectory the live player checks itself against.</summary>
    public string? Ref { get; set; }

    /// <summary>When the brain fell in that 6 s rollout (R36), or null when it stayed up.</summary>
    public double? FellAtSeconds { get; set; }
    public string? Problem { get; set; }

    /// <summary>The brain's folder in the private store, <c>stpobrains/brains/&lt;creature&gt;/&lt;sha&gt;/</c>.</summary>
    public string? Blob { get; set; }
    public string? OnnxFile { get; set; }
    public string? SidecarFile { get; set; }

    /// <summary>
    /// Where the live player fetches the .onnx and sidecar when the brain is not in the shared store yet (a
    /// behaviour's candidate, served from its run by <c>/api/global/behaviours/{id}/candidates/{sha}/{kind}</c>).
    /// Null for store brains, which are fetched by hash.
    /// </summary>
    public string? OnnxUrl { get; set; }
    public string? SidecarUrl { get; set; }

    /// <summary>The certified 10-corner eval (R40), corner name to result; null when it could not be run.</summary>
    public Dictionary<string, GlobalUniteCornerResultDto>? Corners { get; set; }

    /// <summary><c>card</c> (the brain's own training card) or <c>unite_eval</c> (run by the gallery, the brain has no card).</summary>
    public string? CornersSource { get; set; }

    /// <summary>The UNITE contract major (R46) the brain was built for; null in a snapshot crawled before it was recorded.</summary>
    public int? ContractMajor { get; set; }
}

/// <summary>One corner of the 10-corner eval, as <c>unite_eval.py</c> scores it.</summary>
public sealed class GlobalUniteCornerResultDto
{
    public bool Pass { get; set; }
    public double? FallsPerMin { get; set; }
    public double? LinVelErr { get; set; }
    public double? PeakTorqueFrac { get; set; }
    public double? LimitHitsPerMin { get; set; }
}
