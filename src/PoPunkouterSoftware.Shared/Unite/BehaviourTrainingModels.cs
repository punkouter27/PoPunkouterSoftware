namespace PoPunkouterSoftware.Shared;

/// <summary>Where a behaviour trains (owner, 2026-12-02: Google Cloud or this laptop; Colab removed to keep training simple).</summary>
public static class TrainingTargets
{
    /// <summary>A Google Cloud Spot CPU VM, started from Azure or localhost.</summary>
    public const string Cloud = "cloud";

    /// <summary>The owner's laptop, only when the app itself runs on it (localhost, Development).</summary>
    public const string Laptop = "laptop";

    public static bool IsKnown(string? target) => target is Cloud or Laptop;

    public static string Label(string? target) => target switch
    {
        Laptop => "Laptop",
        _ => "Google Cloud",
    };
}

/// <summary>The one training schedule for every behaviour (the release tier needs ≥ 10⁷ env steps, UNITE R41).</summary>
public static class TrainingSchedule
{
    public const int Iterations = 3910;
    public const int NumEnvs = 40;
    public const int StepsPerEnv = 64;

    public const string Summary = "3910 iterations × 40 envs × 64 steps = 10.0M steps (release tier)";

    /// <summary>Quick test (owner, 2026-12-02: "training that takes no longer than 3 minutes"): ~0.5M steps, dev tier.</summary>
    public const int QuickIterations = 200;

    /// <summary>
    /// The same ≥ 10M steps on the laptop GPU (MuJoCo Warp, unite_train.py --backend warp: 4096 worlds × 24 steps =
    /// 98,304 steps per iteration): 102 iterations = 10.03M, about 5 minutes on the RTX 5070 Ti (owner, 2026-12-02).
    /// </summary>
    public const int GpuIterations = 102;
    public const int GpuQuickIterations = 25;
    public const int GpuNumEnvs = 4096;
    public const int GpuStepsPerEnv = 24;

    public const string GpuSummary = "102 iterations × 4096 worlds × 24 steps = 10.0M steps on the laptop GPU (release tier)";
    public const string GpuQuickSummary = "25 iterations × 4096 worlds × 24 steps = 2.5M steps on the laptop GPU (quick test, dev tier: under a minute of training)";

    /// <summary>Skills the GPU trainer cannot run yet (unite_train.py: hold_centre's centre-hold term is CPU only).</summary>
    public static bool GpuSupports(string? skill) => skill != "hold_centre";

    public const string QuickSummary = "200 iterations × 40 envs × 64 steps = 0.5M steps (quick test, dev tier: about 2 min of training)";
}

/// <summary>The lifecycle of one training session: one run of the trainer, from start until it stops or ends.</summary>
public static class SessionStates
{
    public const string Running = "running";

    /// <summary>Stopped by the owner or the time limit, with a checkpoint: Continue picks it up.</summary>
    public const string Stopped = "stopped";

    /// <summary>The whole schedule ran: the brain, card and 10-environment results exist.</summary>
    public const string Finished = "finished";

    /// <summary>Ended without finishing (setup failed, the VM was reclaimed, the window was closed).</summary>
    public const string Failed = "failed";

    public static string Label(string? state) => state switch
    {
        Running => "Running",
        Stopped => "Stopped",
        Finished => "Finished",
        _ => "Failed",
    };
}

/// <summary>Body of <c>POST /api/global/behaviours/{id}/train</c>.</summary>
public sealed class BehaviourTrainRequest
{
    /// <summary>One of <see cref="TrainingTargets"/>.</summary>
    public string Target { get; set; } = TrainingTargets.Cloud;

    /// <summary>Cloud time budget; at the limit the trainer stops with a checkpoint, so Continue can pick it up.</summary>
    public double Hours { get; set; } = 3;

    /// <summary>Resume the newest stopped session of the same target instead of starting a fresh run.</summary>
    public bool Continue { get; set; }

    /// <summary>Show what would run (command, VM, cost) without starting anything or recording a session.</summary>
    public bool Dry { get; set; }

    /// <summary>A short run (<see cref="TrainingSchedule.QuickIterations"/>) to see a first result in minutes.</summary>
    public bool Quick { get; set; }
}

/// <summary>One training session as the drawer shows it.</summary>
public sealed class BehaviourSessionDto
{
    public string RunId { get; set; } = "";
    public string Target { get; set; } = TrainingTargets.Cloud;

    /// <summary>One of <see cref="SessionStates"/>.</summary>
    public string State { get; set; } = SessionStates.Running;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }

    /// <summary>The session this one continued, when it was a Continue.</summary>
    public string? ContinuedFrom { get; set; }

    /// <summary>True when a checkpoint exists, so a stopped or failed session can be continued.</summary>
    public bool HasCheckpoint { get; set; }

    /// <summary>A plain-language line: why it stopped, what failed, how far it got.</summary>
    public string? Note { get; set; }
}

/// <summary>What <c>GET /api/global/behaviours/{id}</c> returns: the behaviour, its sessions and what can train it here.</summary>
public sealed class UniteBehaviourDetailDto
{
    public UniteBehaviourDto Behaviour { get; set; } = new();

    /// <summary>Newest first.</summary>
    public List<BehaviourSessionDto> Sessions { get; set; } = [];

    /// <summary>Each finished run's brain with its contract checks, newest first.</summary>
    public List<BehaviourCandidateDto> Candidates { get; set; } = [];

    /// <summary>The Complete versions, newest first.</summary>
    public List<BehaviourVersionDto> Versions { get; set; } = [];

    /// <summary>
    /// True when this app runs on the PC: Mark Complete publishes to the shared brain store and writes the run report
    /// there (brains.json is committed from the PC).
    /// </summary>
    public bool CanComplete { get; set; }

    /// <summary>True when this app runs on the laptop and can start the trainer there.</summary>
    public bool LaptopAvailable { get; set; }

    /// <summary>True when "This laptop" trains on its NVIDIA GPU for this behaviour (a GPU is present and the skill runs there).</summary>
    public bool LaptopGpu { get; set; }

    /// <summary>How cloud training would run from this host: gcp-api, gcloud-login or unconfigured.</summary>
    public string CloudMode { get; set; } = "unconfigured";

    /// <summary>Why Start or Continue is off right now, or null when it is allowed.</summary>
    public string? StartProblem { get; set; }

    /// <summary>The session Continue would resume, or null when there is none.</summary>
    public string? ContinueRunId { get; set; }

    /// <summary>The stopped laptop session Export now would turn into a brain, or null when there is none.</summary>
    public string? ExportRunId { get; set; }
}

/// <summary>Export now: turn the stopped laptop run's checkpoint into a brain without more training.</summary>
public sealed class BehaviourExportRequest
{
    /// <summary>Show the command without starting anything.</summary>
    public bool Dry { get; set; }
}
