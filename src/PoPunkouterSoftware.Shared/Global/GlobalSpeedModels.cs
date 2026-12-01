namespace PoPunkouterSoftware.Shared;

// ─── Training speed (/global/speed) ────────────────────────────────────────

/// <summary>
/// <c>speed.json</c>: every UNITE training run on every machine (docs/unite/speed/runs.jsonl, written by
/// docs/unite/tools/speed_ledger.py) and a summary per place: one machine + backend, so a laptop's GPU and its CPU
/// are two places. Steps per second is training throughput (rollouts + updates) for one session.
/// </summary>
public sealed class GlobalSpeedDto
{
    public DateTimeOffset? Generated { get; set; }
    public string? Ledger { get; set; }

    /// <summary>The Spot CPU VM's approximate price per hour (cloud_jobs.json), behind <see cref="GlobalSpeedPlaceDto.UsdPer10M"/>.</summary>
    public double? CloudUsdPerHour { get; set; }

    /// <summary>Fastest first (median steps per second).</summary>
    public List<GlobalSpeedPlaceDto> Places { get; set; } = [];

    /// <summary>Fastest first.</summary>
    public List<GlobalSpeedRunDto> Runs { get; set; } = [];
}

/// <summary>One place training has run: a machine (laptop, PC or Google Cloud VM) with one backend (cpu or warp).</summary>
public sealed class GlobalSpeedPlaceDto
{
    public string Name { get; set; } = "";

    /// <summary><c>cpu</c> (MuJoCo, worker processes) or <c>warp</c> (MuJoCo Warp on the GPU).</summary>
    public string Backend { get; set; } = "cpu";

    /// <summary><c>laptop</c>, <c>pc</c>, <c>cloud</c> or <c>unknown</c>.</summary>
    public string? Kind { get; set; }
    public string? Cpu { get; set; }
    public int? LogicalCores { get; set; }
    public double? RamGb { get; set; }
    public string? Gpu { get; set; }
    public string? CloudMachineType { get; set; }
    public string? Zone { get; set; }
    public int Runs { get; set; }
    public long EnvSteps { get; set; }
    public double Hours { get; set; }
    public double MedianStepsPerS { get; set; }
    public double BestStepsPerS { get; set; }

    /// <summary>Hours to train 10 million env steps (release tier) at the median speed.</summary>
    public double? HoursPer10M { get; set; }

    /// <summary>US dollars for 10 million env steps: 0 on your own machines, the VM price in the cloud, null if unknown.</summary>
    public double? UsdPer10M { get; set; }
    public string? LastUsed { get; set; }

    /// <summary>Runs from before speed tracking, worked out from their train_log.csv.</summary>
    public int DerivedRuns { get; set; }
}

/// <summary>One training session in the ledger.</summary>
public sealed class GlobalSpeedRunDto
{
    public string RunId { get; set; } = "";
    public string Place { get; set; } = "";
    public string Backend { get; set; } = "cpu";
    public string? Creature { get; set; }
    public string? Skill { get; set; }
    public int? NumEnvs { get; set; }
    public long EnvSteps { get; set; }
    public double WallS { get; set; }
    public double StepsPerS { get; set; }
    public string? Started { get; set; }
    public bool Derived { get; set; }
    public string? Source { get; set; }
}
