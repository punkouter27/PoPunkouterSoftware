using System.Globalization;
using System.Runtime.InteropServices;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// How a behaviour trains (docs/architecture.md, R1 behaviour workshop), with no I/O: the UNITE reference trainer on the behaviour's creature, the same schedule on the
/// laptop and in the cloud, and the rules for when Start and Continue are allowed. Built per behaviour, never from the
/// hand-edited job catalog.
/// </summary>
public static class BehaviourTrainingPlan
{
    /// <summary>Release tier needs ≥ 10⁷ env steps (R41): 3910 iterations × 40 envs × 64 steps = 10.0M.</summary>
    public const int Iterations = TrainingSchedule.Iterations;
    public const int NumEnvs = TrainingSchedule.NumEnvs;
    public const int StepsPerEnv = TrainingSchedule.StepsPerEnv;
    public const int Workers = 8;

    /// <summary>Pins shared with <c>unite_r1_stand_release</c> in cloud_jobs.json; mujoco 4.1.0 is the UNITE v3 contract's version.</summary>
    public const string Packages = "mujoco==4.1.0 numpy==2.5.5 onnx==1.23.2 onnxruntime==1.32.0 torch==2.14.1";

    /// <summary>The GPU stack (unite_train.py docstring): MuJoCo Warp plus CUDA torch from the PyTorch cu130 index.</summary>
    public const string GpuPackages = "mujoco==4.1.0 mujoco-warp==4.1.0 warp-lang==1.19.0 numpy==2.5.5 onnx==1.23.2 onnxruntime==1.32.0 torch==2.14.1+cu130";

    public const string GpuIndex = "--extra-index-url https://download.pytorch.org/whl/cu130 --index-strategy unsafe-best-match";

    public const string TrainerDir = "docs/unite/tools";

    /// <summary>Cloud runs write here (synced to the bucket); git-ignored.</summary>
    public const string CloudRunsDir = "docs/unite/cloud_runs";

    /// <summary>Laptop runs write here; git-ignored, since brains never enter this public repo.</summary>
    public const string LaptopRunsDir = "docs/unite/behaviour_runs";

    public const double MinHours = 0.25;
    public const double MaxHours = 12;

    /// <summary><c>&lt;behaviour&gt;_&lt;yyyyMMdd_HHmmss&gt;</c>: sortable, a valid folder and GCS name, and a valid VM label.</summary>
    public static string RunId(string behaviourId, DateTimeOffset now) =>
        $"{behaviourId}_{now.UtcDateTime.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}";

    /// <summary>The trainer's arguments after <c>unite_train.py</c>, the same on both targets.</summary>
    public static string TrainerArgs(UniteBehaviourRecord b, string outDir, string? continueFrom, string? improveFrom = null, bool quick = false,
        bool gpu = false) =>
        (gpu
            ? $"--backend warp --creature {b.Creature} --skill {b.Skill} --app UNITE " +
              $"--iters {(quick ? TrainingSchedule.GpuQuickIterations : TrainingSchedule.GpuIterations)} " +
              $"--num-envs {TrainingSchedule.GpuNumEnvs} --steps {TrainingSchedule.GpuStepsPerEnv} --out {outDir}"
            : $"--creature {b.Creature} --skill {b.Skill} --app UNITE --iters {(quick ? TrainingSchedule.QuickIterations : Iterations)} --num-envs {NumEnvs} --steps {StepsPerEnv} " +
              $"--cpu --workers {Workers} --out {outDir}")
        + (continueFrom is not null ? $" --continue-from {continueFrom}" : improveFrom is not null ? $" --resume-from {improveFrom}" : "");

    /// <summary>Where a version's final checkpoint (<c>latest.pt</c>) is: in the bucket for a cloud run, the run folder on the laptop.</summary>
    public static string VersionCheckpoint(BehaviourVersionDto v, string bucketRoot) => v.Target == TrainingTargets.Cloud
        ? CloudCheckpoint(bucketRoot, v.RunId).Replace("/checkpoint.pt", "/latest.pt", StringComparison.Ordinal)
        : $"../behaviour_runs/{v.RunId}/latest.pt";

    /// <summary>A cloud run's checkpoint under the bucket root (<c>gs://bucket</c>): the VM syncs <see cref="CloudRunsDir"/> under jobs/&lt;run&gt;/.</summary>
    public static string CloudCheckpoint(string bucketRoot, string runId) =>
        $"{bucketRoot.TrimEnd('/')}/jobs/{runId}/{CloudRunsDir}/{runId}/checkpoint.pt";

    /// <summary>A laptop run's folder, relative to the repo root.</summary>
    public static string LaptopRunFolder(string runId) => $"{LaptopRunsDir}/{runId}";

    /// <summary>
    /// The one-off cloud job for this behaviour: clone this repo, set up the pinned packages, (for a Continue) fetch
    /// the stopped run's checkpoint from the bucket, then train. <c>{run_id}</c> is filled in at launch.
    /// </summary>
    public static GlobalCloudJobDto CloudJob(UniteBehaviourRecord b, string? continueCheckpointUri, double hours, string? improveCheckpointUri = null,
        bool quick = false)
    {
        var source = continueCheckpointUri ?? improveCheckpointUri;
        var fetch = source is null
            ? ""
            : $"gcloud storage cp --quiet {Quote(source)} ../cloud_runs/{{run_id}}.from.pt && ";
        var resume = continueCheckpointUri is null ? null : "../cloud_runs/{run_id}.from.pt";
        var improve = continueCheckpointUri is null && improveCheckpointUri is not null ? "../cloud_runs/{run_id}.from.pt" : null;
        return new GlobalCloudJobDto
        {
            Id = $"bhv_{b.Id}",
            Label = $"Behaviour {b.Title} (UNITE {b.Creature}, {b.Skill})",
            Repo = "PoPunkouterSoftware",
            Source = "PoPunkouterSoftware",
            Device = "cpu",
            Cwd = TrainerDir,
            Setup = $"uv venv --python 3.12 .venv && uv pip install --python .venv/bin/python {Packages} --torch-backend=cpu",
            Command = $"mkdir -p ../cloud_runs && {fetch}.venv/bin/python -u unite_train.py {TrainerArgs(b, "../cloud_runs/{run_id}", resume, improve, quick)}",
            Hours = quick ? MinHours : ClampHours(hours),
            TimeoutGraceMinutes = 10,
            SelfLimiting = true,
            Artifacts = [CloudRunsDir],
        };
    }

    /// <summary>uv's Python for laptop runs.</summary>
    public const string DefaultPython = "3.12";

    /// <summary>
    /// torch has no win_arm64 wheels, so a Windows ARM laptop runs the x64 build of Python 3.12 under Windows' x64
    /// emulation, where the pinned win_amd64 wheels install.
    /// </summary>
    public const string WindowsArm64Python = "cpython-3.12-windows-x86_64-none";

    /// <summary>The Python request for this machine's laptop runs.</summary>
    public static string LaptopPython() =>
        OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.Arm64 ? WindowsArm64Python : DefaultPython;

    /// <summary>The PowerShell line the laptop window runs from <see cref="TrainerDir"/> (uv brings the pinned packages).</summary>
    public static string LaptopCommand(UniteBehaviourRecord b, string runId, string? continueCheckpointPath, string? improveCheckpointPath = null,
        string python = DefaultPython, bool quick = false, bool gpu = false)
    {
        var with = string.Join(' ', (gpu ? GpuPackages : Packages).Split(' ').Select(p => $"--with {p}")) + (gpu ? $" {GpuIndex}" : "");
        var resume = continueCheckpointPath is null ? null : Quote(continueCheckpointPath);
        var improve = improveCheckpointPath is null ? null : Quote(improveCheckpointPath);
        return $"uv run --no-project --python {python} {with} python -u unite_train.py " +
               TrainerArgs(b, Quote($"../behaviour_runs/{runId}"), resume, improve, quick, gpu);
    }

    /// <summary>Written to a laptop run folder when Export now starts; its presence marks the folder as exporting.</summary>
    public const string ExportMarker = "export.txt";

    /// <summary>
    /// The PowerShell line that turns a stopped laptop run's checkpoint into a brain in the same folder: the trainer's
    /// <c>--export-from</c> (ONNX, 10-environment results, card and sidecar), with no more training.
    /// </summary>
    public static string LaptopExportCommand(UniteBehaviourRecord b, string runId, string python = DefaultPython)
    {
        var with = string.Join(' ', Packages.Split(' ').Select(p => $"--with {p}"));
        var folder = $"../behaviour_runs/{runId}";
        return $"uv run --no-project --python {python} {with} python -u unite_train.py " +
               $"--creature {b.Creature} --skill {b.Skill} --app UNITE --cpu " +
               $"--export-from {Quote($"{folder}/checkpoint.pt")} --out {Quote(folder)}";
    }

    /// <summary>
    /// The session Export now turns into a brain: the one Continue would resume on the laptop, while nothing trains.
    /// Cloud runs are not exported early; continue them to the end of the schedule instead.
    /// </summary>
    public static UniteBehaviourSession? ExportSource(IReadOnlyCollection<UniteBehaviourSession> sessions) =>
        sessions.Any(s => s.State == SessionStates.Running) ? null : ContinueSource(sessions, TrainingTargets.Laptop);

    public static double ClampHours(double hours) =>
        double.IsFinite(hours) ? Math.Clamp(hours, MinHours, MaxHours) : 3;

    /// <summary>
    /// The session Continue resumes: the newest one of <paramref name="target"/> that got anywhere, when it stopped or
    /// failed with a checkpoint. A session that failed without a checkpoint (the VM never started, setup failed) is
    /// skipped, so it cannot hide the stopped run before it. A checkpoint lives where it was trained, so a laptop run
    /// continues on the laptop and a cloud run in the cloud.
    /// </summary>
    public static UniteBehaviourSession? ContinueSource(IEnumerable<UniteBehaviourSession> sessions, string target) =>
        sessions
            .Where(s => s.Target == target && !(s.State == SessionStates.Failed && !s.HasCheckpoint))
            .MaxBy(s => s.StartedAt) is { HasCheckpoint: true, State: SessionStates.Stopped or SessionStates.Failed } newest
            ? newest
            : null;

    /// <summary>Why this behaviour cannot start (or continue) training now, or null when it can.</summary>
    public static string? StartProblem(UniteBehaviourRecord b, IReadOnlyCollection<UniteBehaviourSession> sessions,
        BehaviourTrainRequest request)
    {
        if (b.Retired)
            return $"{b.Title} is retired.";
        if (b.Status == BehaviourStatuses.Complete)
            return $"{b.Title} is Complete (v{b.LatestVersion}). Improve it to train a new version.";
        if (!TrainingTargets.IsKnown(request.Target))
            return $"Unknown training target '{request.Target}'.";
        if (sessions.FirstOrDefault(s => s.State == SessionStates.Running) is { } running)
            return $"{b.Title} is already training ({running.RunId}, {TrainingTargets.Label(running.Target)}). Stop it first.";
        if (request.Continue && ContinueSource(sessions, request.Target) is null)
            return $"There is no stopped {TrainingTargets.Label(request.Target)} session with a checkpoint to continue.";
        return null;
    }

    private static string Quote(string path) => $"'{path.Replace("'", "''", StringComparison.Ordinal)}'";
}
