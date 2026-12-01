using System.Text.Json.Serialization;

namespace PoPunkouterSoftware.Shared;

// ─────────────────────────────────────────────────────────────────────────────
// Contracts behind /api/global/*. The data is a snapshot the crawler in
// scripts/global writes to App_Data/global; every type below is camelCase on the
// wire and defaults to an empty shape so a missing or half-written file degrades
// to "nothing to show" instead of a 500.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>One crawl of the whole `_CODEMATT` workspace (<c>fleet.json</c>).</summary>
public sealed class GlobalSnapshotDto
{
    public DateTimeOffset? Generated { get; set; }
    public string? Stamp { get; set; }
    public bool UsedGh { get; set; }

    /// <summary>Keyed by repo folder name in the file; the fleet endpoint returns a list.</summary>
    public Dictionary<string, GlobalRepoDto> Repos { get; set; } = [];
}

/// <summary>The same crawl as an ordered list, which is what the pages consume.</summary>
public sealed class GlobalFleetDto
{
    public DateTimeOffset? Generated { get; set; }
    public string? Stamp { get; set; }
    public bool UsedGh { get; set; }
    public List<GlobalRepoDto> Repos { get; set; } = [];
}

public sealed class GlobalRepoDto
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public bool IsRl { get; set; }
    public string? RlStack { get; set; }
    public string? UnityVersion { get; set; }
    public GlobalGitDto Git { get; set; } = new();
    public GlobalCiDto Ci { get; set; } = new();
    public GlobalDocsDto Docs { get; set; } = new();
    public GlobalMediaDto Media { get; set; } = new();
    public List<GlobalBrainDto> Onnx { get; set; } = [];
    public List<GlobalModelDto> Mjcf { get; set; } = [];
    public GlobalDiskDto Disk { get; set; } = new();
}

public sealed class GlobalGitDto
{
    public bool IsGit { get; set; }
    public string? Branch { get; set; }
    public int DirtyCount { get; set; }
    public List<string> DirtyFiles { get; set; } = [];
    public int Ahead { get; set; }
    public int Behind { get; set; }
    public DateTimeOffset? LastCommitIso { get; set; }
    public string? LastCommitMsg { get; set; }
    public string? LastCommitHash { get; set; }
    public double? DaysSinceCommit { get; set; }

    // SnakeCaseLower leaves a digit fused to the preceding word ("Commits7d"), while the
    // crawler writes "commits_7d"; these two names need to be explicit.
    [JsonPropertyName("commits_7d")]
    public int Commits7d { get; set; }

    [JsonPropertyName("commits_30d")]
    public int Commits30d { get; set; }
    public int CommitsTotal { get; set; }
    public string? Remote { get; set; }
    public string? Slug { get; set; }
    public List<GlobalCommitDto> RecentCommits { get; set; } = [];
}

public sealed class GlobalCommitDto
{
    public DateTimeOffset? Iso { get; set; }
    public string? Hash { get; set; }
    public string? Msg { get; set; }
}

public sealed class GlobalCiDto
{
    public List<string> Workflows { get; set; } = [];
    public GlobalCiRunDto? LatestRun { get; set; }
}

public sealed class GlobalCiRunDto
{
    public string? Conclusion { get; set; }

    // The crawler copies these three straight from `gh run list --json`, which is camelCase;
    // without the explicit names the snake_case file reader left them empty.
    [JsonPropertyName("createdAt")]
    public DateTimeOffset? CreatedAt { get; set; }
    public string? Event { get; set; }

    [JsonPropertyName("headBranch")]
    public string? HeadBranch { get; set; }
    public string? Status { get; set; }
    public string? Url { get; set; }

    [JsonPropertyName("workflowName")]
    public string? WorkflowName { get; set; }
    public List<string> Recent { get; set; } = [];
}

public sealed class GlobalDocsDto
{
    public Dictionary<string, bool> Files { get; set; } = [];
    public List<string> Tests { get; set; } = [];
    public string? LiveUrl { get; set; }
    public bool BenchmarkPs1 { get; set; }
    public bool BenchmarkHistory { get; set; }
}

public sealed class GlobalMediaDto
{
    public int Count { get; set; }
    public int GifCount { get; set; }
    public List<GlobalMediaItemDto> Newest { get; set; } = [];
    public List<GlobalMediaItemDto> Showcase { get; set; } = [];
}

public sealed class GlobalMediaItemDto
{
    public string Rel { get; set; } = "";
    public string? Ext { get; set; }
    public double Kb { get; set; }
    public long Mtime { get; set; }

    // Written by scripts/global/showroom_thumbs.py: the small WebP copies served by
    // /api/global/showroom/{name}, and whether GitHub has the file (null = unknown) and in Git LFS.
    public string? Thumb { get; set; }
    public string? Hero { get; set; }
    public bool? Pushed { get; set; }
    public bool Lfs { get; set; }
}

public sealed class GlobalBrainDto
{
    public string Rel { get; set; } = "";
    public string Name { get; set; } = "";
    public double Kb { get; set; }
    public long Mtime { get; set; }
    public string? Sha1 { get; set; }
    public bool Shipped { get; set; }
    public int? Opset { get; set; }
    public int? Obs { get; set; }
    public int? Act { get; set; }

    /// <summary>ONNX graph inputs and outputs as the crawler wrote them: <c>[name, [dims…]]</c> pairs.</summary>
    public List<System.Text.Json.JsonElement> Inputs { get; set; } = [];
    public List<System.Text.Json.JsonElement> Outputs { get; set; } = [];
}

public sealed class GlobalModelDto
{
    public string Rel { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Model { get; set; }
    public int? Bodies { get; set; }
    public int? Joints { get; set; }
    public int? FreeJoints { get; set; }
    public int? Actuators { get; set; }
    public string? Timestep { get; set; }
    public int? Includes { get; set; }
    public long Mtime { get; set; }
}

public sealed class GlobalDiskDto
{
    public long? TotalBytes { get; set; }
    public Dictionary<string, long> Categories { get; set; } = [];
    public List<GlobalHeavyDirDto> HeavyDirs { get; set; } = [];
    public int ScanErrors { get; set; }
    public bool Complete { get; set; }
    public bool Stale { get; set; }
}

public sealed class GlobalHeavyDirDto
{
    public string Rel { get; set; } = "";
    public string? Category { get; set; }
    public string? Safety { get; set; }
    public long Bytes { get; set; }
    public int Files { get; set; }
}

