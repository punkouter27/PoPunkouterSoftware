namespace PoPunkouterSoftware.Shared;

/// <summary>What the current host can do (<c>GET /api/global/host</c>).</summary>
public sealed class GlobalHostCapabilitiesDto
{
    public bool IsLocalPc { get; set; }
    public string EnvironmentLabel { get; set; } = "Azure";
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
}
