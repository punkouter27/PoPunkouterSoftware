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

    /// <summary>Human-friendly training environment label for a session (Laptop, Google Colab, or Google Cloud).</summary>
    public static string Describe(string? target, string? runId = null, string? note = null)
    {
        if (string.IsNullOrWhiteSpace(target))
            return "";
        if (string.Equals(target, Laptop, StringComparison.OrdinalIgnoreCase))
            return "Laptop";
        var isColab = (!string.IsNullOrWhiteSpace(runId) && runId.Contains("_colab_", StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(note) && note.Contains("Colab", StringComparison.OrdinalIgnoreCase));
        return isColab ? "Google Colab" : "Google Cloud";
    }

    /// <summary>Human-friendly label for a factory device id (<c>colab_gpu</c>, <c>gpu</c>, <c>cpu</c>, <c>laptop</c>).</summary>
    public static string DeviceLabel(string? device)
    {
        if (string.IsNullOrWhiteSpace(device))
            return "";
        var trimmed = device.Trim();
        return trimmed.ToLowerInvariant() switch
        {
            "colab_gpu" or "colab" => "Google Colab",
            "gpu" or "gcp_gpu" => "Google Cloud GPU",
            "cpu" or "gcp_cpu" or "cloud" => "Google Cloud",
            "laptop" or "laptop_gpu" or "laptop_cpu" => "Laptop",
            _ => trimmed,
        };
    }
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
    /// The laptop GPU schedule (MuJoCo Warp, unite_train.py --backend warp: 4096 worlds × 24 steps = 98,304 steps per
    /// iteration). 102 iterations (10M steps, the release-tier minimum) is too short to learn the R1 stand: the owner's
    /// 102-iteration stand from scratch (2026-12-03) held 6/10 environments and fell 31 times a minute. 500 iterations
    /// (49.2M steps) is one chunk of the r1_stand pipeline (scripts/global/unite_pipelines.json), the length of the R1
    /// brains that reach 9/10: about 25 min at the recorded R1 GPU speed (31-38k steps/s, unite/speed/runs.jsonl),
    /// up to ~90 min at the 10.6 s/iteration measured on 2026-12-03.
    /// </summary>
    public const int GpuIterations = 500;
    public const int GpuLocomotionIterations = 1200;
    public const int GpuQuickIterations = 25;
    public const int GpuNumEnvs = 4096;
    public const int GpuStepsPerEnv = 24;
    public const double DefaultGpuStepsPerSecond = 32_000.0;
    public const double DefaultCpuStepsPerSecond = 2_000.0;

    public const string GpuSummary = "500 iterations × 4096 worlds × 24 steps = 49.2M steps on the laptop GPU (release tier)";
    public const string GpuQuickSummary = "25 iterations × 4096 worlds × 24 steps = 2.5M steps on the laptop GPU (quick test, dev tier: under a minute of training)";

    private static readonly HashSet<string> LocomotionSkills = new(StringComparer.OrdinalIgnoreCase)
    {
        "crawl", "crawl_patrol", "walk", "walk_slow", "trot", "run", "scuttle", "footwork",
    };

    private static readonly HashSet<string> PostureExactSkills = new(StringComparer.OrdinalIgnoreCase)
    {
        "leg_swing", "arm_wave", "head_look", "waist_twist", "arm_reach",
        "cheer", "elbow_curl", "wrist_turn", "ankle_flex",
    };

    /// <summary>True for locomotion skills that need more GPU iterations than posture/stand skills to pass progress checks.</summary>
    public static bool IsLocomotionSkill(string? skill) =>
        !string.IsNullOrWhiteSpace(skill) && LocomotionSkills.Contains(skill.Trim());

    /// <summary>True for gantry or supine posture skills where pushes, slopes, and roughness are disabled.</summary>
    public static bool IsPostureSkill(string? skill)
    {
        if (string.IsNullOrWhiteSpace(skill))
            return false;
        var id = skill.Trim();
        if (id.StartsWith("supine_", StringComparison.OrdinalIgnoreCase)
            || id.StartsWith("air_", StringComparison.OrdinalIgnoreCase)
            || id.StartsWith("gantry_", StringComparison.OrdinalIgnoreCase)
            || PostureExactSkills.Contains(id))
            return true;
        var label = BehaviourSkills.Find(id)?.Label;
        return !string.IsNullOrEmpty(label)
               && (label.Contains("on the stand", StringComparison.OrdinalIgnoreCase)
                   || label.Contains("lying on the back", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Resolves the best recorded local training throughput (steps/s) for <paramref name="creature"/> on the selected backend.
    /// Prefers the median of recorded laptop/PC runs for the same creature, then the fastest matching place median.
    /// </summary>
    public static (double? Rate, string? SourceLabel) ResolveLocalRate(GlobalSpeedDto? speed, string? creature, bool gpu)
    {
        if (speed is null)
            return (null, null);
        var backend = gpu ? "warp" : "cpu";
        var model = string.IsNullOrWhiteSpace(creature) ? "" : creature.Trim();
        var kinds = speed.Places.GroupBy(p => p.Name).ToDictionary(g => g.Key, g => g.First().Kind);
        var own = speed.Runs
            .Where(r => r.Creature == model && r.Backend == backend && r.StepsPerS > 0 && kinds.GetValueOrDefault(r.Place) is "laptop" or "pc")
            .Select(r => r.StepsPerS)
            .Order()
            .ToList();
        if (own.Count > 0)
            return (own[own.Count / 2], $"recorded {model} speed");

        var place = speed.Places
            .Where(p => p.Backend == backend && p.MedianStepsPerS > 0 && (gpu || p.Kind is "laptop" or "pc"))
            .MaxBy(p => p.MedianStepsPerS);
        return place is not null
            ? (place.MedianStepsPerS, $"{place.Name} median")
            : (null, null);
    }

    /// <summary>The iterations a new run trains (a Continue keeps its checkpoint's own schedule instead).</summary>
    public static int PlannedIterations(bool gpu, bool quick, string? skill = null) =>
        gpu
            ? (quick ? GpuQuickIterations : IsLocomotionSkill(skill) ? GpuLocomotionIterations : GpuIterations)
            : (quick ? QuickIterations : Iterations);

    /// <summary>The iterations a new run trains, scaled up when <paramref name="minTrainingHours"/> sets a floor.</summary>
    public static int PlannedIterations(bool gpu, bool quick, string? skill, double? minTrainingHours, double? stepsPerSecond = null)
    {
        var baseIters = PlannedIterations(gpu, quick, skill);
        if (quick || minTrainingHours is not > 0 || !double.IsFinite(minTrainingHours.Value))
            return baseIters;
        var rate = stepsPerSecond is > 0 && double.IsFinite(stepsPerSecond.Value)
            ? stepsPerSecond.Value
            : (gpu ? DefaultGpuStepsPerSecond : DefaultCpuStepsPerSecond);
        var targetHours = Math.Clamp(minTrainingHours.Value, 0.25, 12.0);
        var minIters = (int)Math.Ceiling(targetHours * 3600.0 * rate / StepsPerIteration(gpu));
        return Math.Clamp(Math.Max(baseIters, minIters), baseIters, gpu ? 20_000 : 60_000);
    }

    /// <summary>Estimated wall-clock training hours for a new run based on throughput and optional minimum hours.</summary>
    public static double EstimateRunHours(bool gpu, bool quick, string? skill, double? stepsPerSecond = null, double? minTrainingHours = null)
    {
        var rate = stepsPerSecond is > 0 && double.IsFinite(stepsPerSecond.Value)
            ? stepsPerSecond.Value
            : (gpu ? DefaultGpuStepsPerSecond : DefaultCpuStepsPerSecond);
        var iters = PlannedIterations(gpu, quick, skill, minTrainingHours, rate);
        return iters * StepsPerIteration(gpu) / rate / 3600.0;
    }

    /// <summary>Env steps of one iteration on that backend.</summary>
    public static long StepsPerIteration(bool gpu) => gpu ? (long)GpuNumEnvs * GpuStepsPerEnv : (long)NumEnvs * StepsPerEnv;

    /// <summary>Skills the GPU trainer supports: built-ins except hold_centre, built-in reward_torch plug-ins, plus any plug-in that defines <c>reward_torch(state)</c>.</summary>
    public static bool GpuSupports(string? skill, IEnumerable<UniteSkillDto>? extra = null)
    {
        if (skill == "hold_centre")
            return false;
        if (skill is "getup" or "run" or "slap_strike")
            return true;
        if (!BehaviourSkills.IsPlugin(skill, extra))
            return true;
        return BehaviourSkills.Find(skill, extra)?.SupportsGpu == true;
    }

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

    /// <summary>
    /// Start from random weights. Off by default: a new run fine-tunes the best brain it can start from (see
    /// <see cref="UniteBehaviourDetailDto.StartFrom"/>) on the full envelope, because a short run from scratch does not learn.
    /// </summary>
    public bool Scratch { get; set; }

    /// <summary>
    /// Laptop only: run through <c>scripts/global/unite_pipeline.py</c> in chunks until portable (10/10 corners),
    /// with GPU thermal cooldown (<c>--cool-temp 80</c>), best-chunk snapshotting, plateau stop and toast alerts.
    /// </summary>
    public bool Pipeline { get; set; }

    /// <summary>Optional trainer algorithm override: <c>ppo</c> (default) or <c>supermimic</c> (differentiable world model).</summary>
    public string? Algo { get; set; }

    /// <summary>Optional LoRA PEFT adapter rank (0 = disabled; e.g. 8 merges back into plain MLP before ONNX export).</summary>
    public int? PeftRank { get; set; }

    /// <summary>Optional AMP style discriminator override (<c>--amp-motions auto</c>).</summary>
    public bool? UseAmpStyle { get; set; }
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

    /// <summary>The iterations the run was started for (its <c>--iters</c>), when recorded.</summary>
    public int? PlannedIterations { get; set; }

    /// <summary>The brain it was fine-tuned from (a run id or <c>v2</c>), when it did not start from scratch.</summary>
    public string? StartedFrom { get; set; }
}

/// <summary>
/// The brain a new run of a behaviour starts from on one target (Step 3): the behaviour's Complete version being improved,
/// else its own best brain, else the best brain of another behaviour of the same model (the R1 stand starts from the
/// walk brain). unite_train.py --resume-from takes any checkpoint of the same creature (same observation and action
/// contract), whatever its skill, and the run then trains on the full envelope (--curriculum full).
/// </summary>
public sealed class BehaviourSeedDto
{
    public string Target { get; set; } = TrainingTargets.Cloud;

    /// <summary><c>version</c> (the Complete version Improve trains from), <c>own</c> (this behaviour's best brain),
    /// <c>model</c> (another behaviour's brain of the same model) or <c>archetype</c> (cross-model transfer from another
    /// model sharing the same UNITE archetype socket, e.g. humanoid 131→28).</summary>
    public string Kind { get; set; } = "own";

    public string RunId { get; set; } = "";
    public string BehaviourTitle { get; set; } = "";
    public string Skill { get; set; } = "";
    public string? Creature { get; set; }
    public int? Version { get; set; }

    /// <summary>Environments held of the 10 (its eval), when known.</summary>
    public int? CornersHeld { get; set; }
    public int? Corners { get; set; }

    /// <summary>The checkpoint the trainer loads (<c>latest.pt</c>): a path from the trainer folder or a <c>gs://</c> URI.</summary>
    public string Checkpoint { get; set; } = "";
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

    /// <summary>True when running locally on Windows ARM64 (no native ARM64 PyTorch/MuJoCo wheels or NVIDIA GPU).</summary>
    public bool IsArm64 { get; set; }

    /// <summary>Plain-English platform caveat for local training (e.g. ARM64 x64-emulation notice), or null.</summary>
    public string? LaptopTrainingNote { get; set; }

    /// <summary>How cloud training would run from this host: gcp-api, gcloud-login or unconfigured.</summary>
    public string CloudMode { get; set; } = "unconfigured";

    /// <summary>Why a Google Cloud run would be refused right now (the model has uncommitted files: cloud VMs clone the
    /// git repo), else null. Step 3 then starts on "This laptop" and says why.</summary>
    public string? CloudProblem { get; set; }

    /// <summary>Why Start or Continue is off right now, or null when it is allowed.</summary>
    public string? StartProblem { get; set; }

    /// <summary>The session Continue would resume, or null when there is none.</summary>
    public string? ContinueRunId { get; set; }

    /// <summary>The stopped laptop session Export now would turn into a brain, or null when there is none.</summary>
    public string? ExportRunId { get; set; }

    /// <summary>What a new run starts from, per target that has a brain to start from; a target missing here starts from scratch.</summary>
    public List<BehaviourSeedDto> StartFrom { get; set; } = [];

    /// <summary>The AI-generated skill behind this behaviour, when it uses one.</summary>
    public GeneratedSkillSummaryDto? GeneratedSkill { get; set; }

    /// <summary>True when Azure AI is configured on this host to generate or tune reward plug-ins.</summary>
    public bool CanGenerateSkill { get; set; }
}

/// <summary>Export now: turn the stopped laptop run's checkpoint into a brain without more training.</summary>
public sealed class BehaviourExportRequest
{
    /// <summary>Show the command without starting anything.</summary>
    public bool Dry { get; set; }
}
