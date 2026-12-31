namespace PoPunkouterSoftware.Shared;

/// <summary>
/// Manifest of the standalone extra copy of finished UNITE models and brains stored for
/// THE PLAYGROUND (<c>App_Data/global/playground/manifest.json</c>). Copies survive later
/// deletions in <c>unite/creatures</c> or the main brain store.
/// </summary>
public sealed class PlaygroundManifestDto
{
    public string? SyncedAtUtc { get; set; }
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

/// <summary>One finished or staged brain copied into THE PLAYGROUND.</summary>
public sealed class PlaygroundBrainDto
{
    public string Name { get; set; } = "";
    public string? Label { get; set; }
    public string CreatureId { get; set; } = "";
    public string Skill { get; set; } = "stand";
    public string Status { get; set; } = "release";
    public bool Portable { get; set; }
    public string PolicySha256 { get; set; } = "";
    public string Published { get; set; } = "";
    public string CopiedAtUtc { get; set; } = "";
    public int CornersPassed { get; set; }
    public int CornersTotal { get; set; }
    /// <summary>Wall-clock training duration in seconds for comparing training speed side-by-side in The Playground.</summary>
    public double? TrainingDurationSeconds { get; set; }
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

/// <summary>
/// Stages a batch of trained behaviours (published or latest trained candidate runs) into THE PLAYGROUND
/// so they can be spawned and compared side-by-side in one click.
/// </summary>
public sealed class PlaygroundStageBehavioursRequest
{
    public string? Creature { get; set; }
    public List<string> BehaviourIds { get; set; } = [];
    public bool IncludeCandidates { get; set; } = true;
}

/// <summary>Result of staging behaviours into THE PLAYGROUND for side-by-side comparison.</summary>
public sealed class PlaygroundStageBehavioursResponse
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    public List<string> BrainNames { get; set; } = [];
    public List<string> MissingBehaviours { get; set; } = [];
    public string PlaygroundUrl { get; set; } = "/playground";
}
