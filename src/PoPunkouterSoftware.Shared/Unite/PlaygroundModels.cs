namespace PoPunkouterSoftware.Shared;

/// <summary>
/// Manifest of the standalone extra copy of finished UNITE models and brains stored for
/// THE PLAYGROUND (<c>App_Data/global/playground/manifest.json</c>). Copies survive later
/// deletions in <c>docs/unite/creatures</c> or the main brain store.
/// </summary>
public sealed class PlaygroundManifestDto
{
    public string? SyncedAtUtc { get; set; }
    public string StoragePath { get; set; } = "App_Data/global/playground";
    public List<PlaygroundModelDto> Models { get; set; } = [];
    public List<PlaygroundBrainDto> Brains { get; set; } = [];
}

/// <summary>One creature model copied into THE PLAYGROUND.</summary>
public sealed class PlaygroundModelDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "creature";
    public double ControlDt { get; set; } = 0.02;
    public string RuntimeFile { get; set; } = "";
    public string? ThumbnailFile { get; set; }
    public string? SkinFile { get; set; }
    public List<string> Files { get; set; } = [];
    public GlobalUniteTerminationDto? Termination { get; set; }
    public string CopiedAtUtc { get; set; } = "";
}

/// <summary>One finished published brain copied into THE PLAYGROUND.</summary>
public sealed class PlaygroundBrainDto
{
    public string Name { get; set; } = "";
    public string CreatureId { get; set; } = "";
    public string Skill { get; set; } = "stand";
    public string Status { get; set; } = "release";
    public bool Portable { get; set; }
    public string PolicySha256 { get; set; } = "";
    public string Published { get; set; } = "";
    public string CopiedAtUtc { get; set; } = "";
    public int CornersPassed { get; set; }
    public int CornersTotal { get; set; }
}

/// <summary>Result of syncing finished UNITE brains &amp; models into THE PLAYGROUND's standalone copy.</summary>
public sealed class PlaygroundSyncResponseDto
{
    public bool Ok { get; set; }
    public int ModelsCopied { get; set; }
    public int BrainsCopied { get; set; }
    public int Skipped { get; set; }
    public string Message { get; set; } = "";
    public PlaygroundManifestDto Manifest { get; set; } = new();
}
