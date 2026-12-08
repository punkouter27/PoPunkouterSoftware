using System.Text.Json.Serialization;

namespace PoPunkouterSoftware.Shared;

/// <summary>
/// DEPLOYED PACKAGES (<c>/global/deployed</c>, owner 2026-12-08): an audit of every brain package and model that sits in
/// the UNITE apps (the Unreal apps and PoRobotTrain) beside this repo. The packages are files in those repos, so the
/// audit is built only on the PC (<see cref="IsLocalPc"/>); the deployed site answers with a note instead.
/// </summary>
public sealed class DeployedPackagesDto
{
    public DateTimeOffset Generated { get; set; }
    public bool IsLocalPc { get; set; }
    public string? Note { get; set; }

    /// <summary>The folder the sibling repos were read from (only on the PC).</summary>
    public string? WorkspaceRoot { get; set; }

    public int AppCount { get; set; }
    public int PackageCount { get; set; }
    public int UniquePolicyCount { get; set; }
    public int ModelPinCount { get; set; }
    public int StrayFileCount { get; set; }
    public int ProblemCount { get; set; }
    public long TotalBytes { get; set; }

    public List<DeployedAppDto> Apps { get; set; } = [];
}

/// <summary>One UNITE app repo and what is deployed in it.</summary>
public sealed class DeployedAppDto
{
    public string Repo { get; set; } = "";
    public bool RepoFound { get; set; }
    public string BrainsFolder { get; set; } = "";
    public bool BrainsFolderFound { get; set; }

    /// <summary>The repo's brain index (e.g. <c>agents/registry.json</c>) or why it has none.</summary>
    public string? Index { get; set; }
    public string? RuntimeLang { get; set; }

    public List<DeployedModelPinDto> Models { get; set; } = [];
    public List<DeployedPackageDto> Packages { get; set; } = [];

    /// <summary>Model files (<c>.onnx</c>, <c>.pt</c>) in the repo outside its <c>unite/brains/</c> folder.</summary>
    public List<DeployedStrayFileDto> StrayFiles { get; set; } = [];
    public bool StrayFilesTruncated { get; set; }

    /// <summary>App-level findings (missing folder, unreadable lock file…).</summary>
    public List<string> Problems { get; set; } = [];
}

/// <summary>A model (creature) pinned in the app's <c>contracts.lock.json</c>, checked against the current contract.</summary>
public sealed class DeployedModelPinDto
{
    public string Id { get; set; } = "";
    public int? ContractVersion { get; set; }
    public string? Mujoco { get; set; }
    public int? NObs { get; set; }
    public int? NAction { get; set; }
    public string? InterfaceSha16 { get; set; }

    /// <summary><c>current</c>, <c>stale</c> (hashes differ from this repo's contract) or <c>unknown</c> (no contract here).</summary>
    public string State { get; set; } = "unknown";
}

/// <summary>One <c>unite/brains/&lt;name&gt;/</c> package in an app.</summary>
public sealed class DeployedPackageDto
{
    public string Name { get; set; } = "";
    public string Creature { get; set; } = "";
    public string Skill { get; set; } = "";
    public string Tier { get; set; } = "";
    public string? UniteVersion { get; set; }
    public string? Mujoco { get; set; }
    public int? NObs { get; set; }
    public int? NAction { get; set; }
    public bool? Portable { get; set; }
    public bool? RobotReady { get; set; }
    public string? Posture { get; set; }

    /// <summary>The <c>policy_sha256</c> the sidecar claims.</summary>
    public string? PolicySha256 { get; set; }

    /// <summary>True when the hash of <c>policy.onnx</c> on disk matches the sidecar.</summary>
    public bool? HashMatches { get; set; }

    /// <summary>Store entry name and tier when the policy hash (or name) is in the shared brain store index.</summary>
    public string? StoreName { get; set; }
    public string? StoreStatus { get; set; }
    public string? StorePublished { get; set; }

    /// <summary>Last iteration, environment steps and mean return from <c>train_log.csv</c>, when present.</summary>
    public int? TrainIterations { get; set; }
    public long? TrainEnvSteps { get; set; }
    public double? FinalMeanReturn { get; set; }

    public long TotalBytes { get; set; }
    public DateTimeOffset? Modified { get; set; }
    public List<DeployedFileDto> Files { get; set; } = [];
    public List<string> NotPortableReasons { get; set; } = [];

    /// <summary>Audit findings; empty means the package is healthy.</summary>
    public List<string> Problems { get; set; } = [];

    /// <summary>Other apps that hold the same policy (same hash).</summary>
    public List<string> AlsoIn { get; set; } = [];
}

/// <summary>A file in a package.</summary>
public sealed class DeployedFileDto
{
    public string Name { get; set; } = "";
    public long Bytes { get; set; }
}

/// <summary>A model file outside the standard brains folder.</summary>
public sealed class DeployedStrayFileDto
{
    /// <summary>Path relative to the repo, forward slashes.</summary>
    public string Path { get; set; } = "";
    public long Bytes { get; set; }
    public DateTimeOffset Modified { get; set; }
}

/// <summary>Source-generated serializer context for <see cref="DeployedPackagesDto"/> (host and WASM client).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DeployedPackagesDto))]
public sealed partial class DeployedPackagesJsonContext : JsonSerializerContext;
