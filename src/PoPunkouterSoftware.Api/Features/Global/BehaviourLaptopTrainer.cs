using System.Diagnostics;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Trains a behaviour on the owner's laptop when this app runs there (localhost, Development): the UNITE trainer in its
/// own PowerShell window, writing to <c>docs/unite/behaviour_runs/&lt;run&gt;/</c> (git-ignored). Stop writes a
/// <c>STOP</c> file the trainer checks after every iteration, so the window never needs to be found or killed.
/// </summary>
public sealed class BehaviourLaptopTrainer(IWebHostEnvironment env, LocalTrainingService local, TimeProvider clock,
    ILogger<BehaviourLaptopTrainer> logger)
{
    /// <summary>A run that has not written its log this long after starting is presumed dead (uv's first install included).</summary>
    public static readonly TimeSpan StartGrace = TimeSpan.FromMinutes(20);

    /// <summary>A run whose log or checkpoint has not changed this long is presumed dead (the window was closed).</summary>
    public static readonly TimeSpan SilenceLimit = TimeSpan.FromMinutes(10);

    /// <summary>The files a live run keeps touching: the log every iteration, the checkpoint every 25.</summary>
    private static readonly string[] ActivityFiles = ["train_log.csv", "checkpoint.pt"];

    private readonly Lazy<bool> _gpu = new(DetectNvidiaGpu);

    /// <summary>True when this PC has an NVIDIA GPU (nvidia-smi lists one): the trainer's MuJoCo Warp backend can run.</summary>
    public bool HasGpu => IsAvailable && _gpu.Value;

    /// <summary>Whether a fresh laptop run of <paramref name="skill"/> trains on the GPU.</summary>
    public bool UsesGpu(string? skill, IEnumerable<UniteSkillDto>? dynamicSkills = null) =>
        HasGpu && TrainingSchedule.GpuSupports(skill, dynamicSkills);

    private static bool DetectNvidiaGpu()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("nvidia-smi", "-L") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
            if (p is null) return false;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            return p.ExitCode == 0 && output.Contains("GPU", StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>A continued run keeps its backend: a GPU checkpoint continues on the GPU, a CPU one on the CPU.</summary>
    private bool WasGpuRun(string runId) =>
        File.Exists(Path.Combine(RunFolder(runId), "launch.txt"))
        && File.ReadAllText(Path.Combine(RunFolder(runId), "launch.txt")).Contains("--backend warp", StringComparison.Ordinal);

    private string? TrainerDir => local.RepoRoot is { } root ? UnitePaths.ToolsDir(root) : null;

    /// <summary>True only when this app runs on the laptop with the repo's trainer beside it.</summary>
    public bool IsAvailable => env.IsDevelopment() && TrainerDir is { } dir && File.Exists(Path.Combine(dir, "unite_train.py"));

    public string RunFolder(string runId) => Path.Combine(local.RepoRoot!, BehaviourTrainingPlan.LaptopRunFolder(runId));

    /// <summary>True when a laptop run folder holds its final checkpoint (<c>latest.pt</c>), the one a fine-tune starts from.</summary>
    public bool HasLatestCheckpoint(string runId) =>
        IsAvailable && BehaviourRunAdoption.IsRunId(runId) && File.Exists(Path.Combine(RunFolder(runId), "latest.pt"));

    /// <summary>The folder holding every laptop run (<c>docs/unite/behaviour_runs</c>).</summary>
    public string RunsRoot => Path.Combine(local.RepoRoot!, BehaviourTrainingPlan.LaptopRunsDir);

    /// <summary>Starts the trainer window (or, dry, says what it would run). <paramref name="continueFrom"/> is the stopped run.</summary>
    public TrainActionResponse Start(UniteBehaviourRecord behaviour, string runId, UniteBehaviourSession? continueFrom, bool dry,
        string? improveFrom = null, bool quick = false, bool fullCurriculum = false, UniteGeneratedSkillRecord? generatedSkill = null,
        bool pipeline = false)
    {
        if (!IsAvailable)
            return new TrainActionResponse { Ok = false, Mode = "laptop", Output = "Laptop training works only when this app runs on the laptop (http://localhost:8000)." };

        var checkpoint = continueFrom is null ? null : $"../behaviour_runs/{continueFrom.RunId}/checkpoint.pt";
        var skillSpecArg = generatedSkill is null ? null : $"../behaviour_runs/{runId}/skill_spec.json";
        var dynamicSkills = generatedSkill is null ? null : new[] { generatedSkill.ToSkillDto() };
        var useGpu = continueFrom is not null ? WasGpuRun(continueFrom.RunId) : UsesGpu(behaviour.Skill, dynamicSkills);
        var usePipeline = pipeline && continueFrom is null && !quick;
        var command = usePipeline
            ? BehaviourTrainingPlan.LaptopPipelineCommand(behaviour, runId, improveFrom, useGpu, fullCurriculum, skillSpecArg)
            : BehaviourTrainingPlan.LaptopCommand(behaviour, runId, checkpoint, improveFrom, BehaviourTrainingPlan.LaptopPython(), quick,
                gpu: useGpu, fullCurriculum: fullCurriculum, skillSpecPath: skillSpecArg);
        var workingDir = usePipeline ? local.RepoRoot! : TrainerDir!;
        if (dry)
        {
            return new TrainActionResponse
            {
                Ok = true,
                Mode = "laptop",
                RunId = runId,
                Output = $"DRY RUN: nothing started.\nIn {workingDir} a new PowerShell window would run:\n{command}",
            };
        }

        var folder = RunFolder(runId);
        Directory.CreateDirectory(folder);
        if (generatedSkill is not null)
        {
            var pyFile = $"{generatedSkill.SkillId}.py";
            File.WriteAllText(Path.Combine(folder, pyFile), generatedSkill.Code);
            File.WriteAllText(Path.Combine(folder, "skill_spec.json"), generatedSkill.ToTrainerSpecJson(pyFile));
        }
        File.WriteAllText(Path.Combine(folder, "launch.txt"), command + Environment.NewLine);
        try
        {
            using var process = Process.Start(PowerShellWindow(command, workingDir))
                ?? throw new InvalidOperationException("PowerShell did not start.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not start laptop training {RunId}", runId);
            return new TrainActionResponse { Ok = false, Mode = "laptop", Output = $"Could not start PowerShell: {ex.Message}" };
        }

        logger.LogInformation("Laptop training {RunId} started for {Behaviour} (pipeline={Pipeline})", runId, behaviour.Id, usePipeline);
        return new TrainActionResponse
        {
            Ok = true,
            Mode = "laptop",
            RunId = runId,
            Output = (usePipeline
                         ? $"Chunked pipeline started in a new PowerShell window ({runId}): trains in chunks with GPU cooldown until portable (10/10) or plateau.\n"
                         : $"Training started in a new PowerShell window ({runId}).\n")
                     + $"Run folder: {BehaviourTrainingPlan.LaptopRunFolder(runId)}"
                     + (continueFrom is null ? "" : $"\nContinuing {continueFrom.RunId}."),
        };
    }

    /// <summary>An export that has not produced its card this long after starting is presumed dead (uv's first install included).</summary>
    public static readonly TimeSpan ExportLimit = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Export now: turns a stopped run's checkpoint into a brain in the same folder, in its own PowerShell window (or,
    /// dry, says what it would run). The run then finishes like a full one and its brain becomes a candidate.
    /// </summary>
    public TrainActionResponse Export(UniteBehaviourRecord behaviour, UniteBehaviourSession stopped, bool dry)
    {
        if (!IsAvailable)
            return new TrainActionResponse { Ok = false, Mode = "export", Output = "Export now works only when this app runs on the laptop (http://localhost:8000)." };

        var folder = RunFolder(stopped.RunId);
        if (!File.Exists(Path.Combine(folder, "checkpoint.pt")))
            return new TrainActionResponse { Ok = false, Mode = "export", Output = $"{BehaviourTrainingPlan.LaptopRunFolder(stopped.RunId)} has no checkpoint.pt to export." };

        var skillSpecArg = File.Exists(Path.Combine(folder, "skill_spec.json")) ? $"../behaviour_runs/{stopped.RunId}/skill_spec.json" : null;
        var command = BehaviourTrainingPlan.LaptopExportCommand(behaviour, stopped.RunId, BehaviourTrainingPlan.LaptopPython(), skillSpecArg);
        if (dry)
        {
            return new TrainActionResponse
            {
                Ok = true,
                Mode = "export",
                RunId = stopped.RunId,
                Output = $"DRY RUN: nothing started.\nIn {TrainerDir} a new PowerShell window would run:\n{command}",
            };
        }

        File.WriteAllText(Path.Combine(folder, BehaviourTrainingPlan.ExportMarker), command + Environment.NewLine);
        try
        {
            using var process = Process.Start(PowerShellWindow(command, TrainerDir!))
                ?? throw new InvalidOperationException("PowerShell did not start.");
        }
        catch (Exception ex)
        {
            File.Delete(Path.Combine(folder, BehaviourTrainingPlan.ExportMarker));
            logger.LogWarning(ex, "Could not start the export of {RunId}", stopped.RunId);
            return new TrainActionResponse { Ok = false, Mode = "export", Output = $"Could not start PowerShell: {ex.Message}" };
        }

        logger.LogInformation("Laptop export of {RunId} started for {Behaviour}", stopped.RunId, behaviour.Id);
        return new TrainActionResponse
        {
            Ok = true,
            Mode = "export",
            RunId = stopped.RunId,
            Output = $"Exporting {stopped.RunId} in a new PowerShell window: ONNX, then the 10-environment check (a few minutes).\n" +
                     "Refresh to see the brain appear under Results.",
        };
    }

    /// <summary>Launches PowerShell with Base64 <c>-EncodedCommand</c> so shell metacharacters are never re-parsed.</summary>
    private static ProcessStartInfo PowerShellWindow(string command, string workingDirectory)
    {
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(command));
        var psi = new ProcessStartInfo
        {
            FileName = "powershell",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = false,
        };
        psi.ArgumentList.Add("-NoExit");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-EncodedCommand");
        psi.ArgumentList.Add(encoded);
        return psi;
    }

    /// <summary>Writes the STOP file; the trainer stops after its current iteration and saves a checkpoint.</summary>
    public TrainActionResponse RequestStop(string runId)
    {
        if (!IsAvailable)
            return new TrainActionResponse { Ok = false, Mode = "laptop", Output = "This run is on the laptop: stop it from the app running there." };

        var folder = RunFolder(runId);
        if (!Directory.Exists(folder))
            return new TrainActionResponse { Ok = false, Mode = "laptop", Output = $"The run folder {BehaviourTrainingPlan.LaptopRunFolder(runId)} is missing." };

        File.WriteAllText(Path.Combine(folder, "STOP"), $"stop requested {clock.GetUtcNow():O}{Environment.NewLine}");
        return new TrainActionResponse
        {
            Ok = true,
            Mode = "laptop",
            RunId = runId,
            Output = "Asked the trainer to stop. It finishes the current iteration (seconds), saves a checkpoint and says STOPPED in its window.",
        };
    }

    /// <summary>A small text file of a laptop run (sidecar, card, eval); null when absent or this app is not on the laptop.</summary>
    public string? ReadRunFile(string runId, string fileName) =>
        ReadRunBytes(runId, fileName) is { } bytes ? System.Text.Encoding.UTF8.GetString(bytes) : null;

    /// <summary>A file of a laptop run (the .onnx for the live player); null when absent or this app is not on the laptop.</summary>
    public byte[]? ReadRunBytes(string runId, string fileName)
    {
        if (!IsAvailable || !BehaviourRunAdoption.IsRunId(runId))
            return null;
        var path = Path.Combine(RunFolder(runId), fileName);
        if (!File.Exists(path))
            return null;
        // The trainer keeps train_log.csv (and rewrites its other files) open while it runs: share it, and treat a
        // file it holds exclusively for a moment as not readable yet rather than failing the whole page.
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Where a laptop run stands, read from its folder; null when this app is not on the laptop.</summary>
    public CloudRunProbe? Probe(UniteBehaviourSession session)
    {
        if (!IsAvailable)
            return null;

        if (!BehaviourRunAdoption.IsRunId(session.RunId))
            return null;
        var folder = RunFolder(session.RunId);
        var checkpoint = File.Exists(Path.Combine(folder, "checkpoint.pt"));
        var card = Path.Combine(folder, "policy.training.json");
        var now = clock.GetUtcNow();
        if (PipelineProbe(session, folder, card, checkpoint, now) is { } pipeline)
            return pipeline;
        if (File.Exists(card))
            return new CloudRunProbe(SessionStates.Finished, checkpoint, "Finished the whole schedule: brain, card and 10-environment results are in the run folder.",
                WrittenAt(card));
        var marker = Path.Combine(folder, BehaviourTrainingPlan.ExportMarker);
        if (File.Exists(marker))
        {
            // Export now runs on a stopped folder (stopped.json stays), and its eval writes nothing for minutes.
            return now - new DateTimeOffset(File.GetLastWriteTimeUtc(marker), TimeSpan.Zero) > ExportLimit
                ? new CloudRunProbe(SessionStates.Failed, checkpoint,
                    "The export did not finish: the window may have been closed or shows an error. Its checkpoint can still be continued or exported again.")
                : new CloudRunProbe(SessionStates.Running, checkpoint, "Exporting the stopped checkpoint.");
        }

        if (File.Exists(Path.Combine(folder, "stopped.json")))
            return new CloudRunProbe(SessionStates.Stopped, checkpoint, "Stopped with a checkpoint.", WrittenAt(Path.Combine(folder, "stopped.json")));

        // A session that already ended (stopped, failed, cancelled) never comes back to Running from its start grace.
        if (session.State != SessionStates.Running)
            return null;

        var activity = ActivityFiles
            .Select(f => Path.Combine(folder, f))
            .Where(File.Exists)
            .Select(f => new DateTimeOffset(File.GetLastWriteTimeUtc(f), TimeSpan.Zero))
            .DefaultIfEmpty(DateTimeOffset.MinValue)
            .Max();
        var dead = activity == DateTimeOffset.MinValue
            ? now - session.StartedAt > StartGrace
            : now - activity > SilenceLimit;
        return dead
            ? new CloudRunProbe(SessionStates.Failed, checkpoint,
                "No progress for a while: the training window may have been closed." + (checkpoint ? " Its last checkpoint can be continued." : ""))
            : new CloudRunProbe(SessionStates.Running, checkpoint, null);
    }

    /// <summary>
    /// The pipeline's silence limit: between chunks it runs the 10-environment check and may wait up to 20 minutes for
    /// the GPU to cool, writing nothing to the run folder meanwhile.
    /// </summary>
    public static readonly TimeSpan PipelineSilenceLimit = TimeSpan.FromMinutes(30);

    /// <summary>
    /// A run of the chunked laptop pipeline (<c>scripts/global/unite_pipeline.py</c>, status in
    /// <c>scripts/global/.local/unite_pipeline/&lt;run&gt;/status.json</c>). It writes a brain and card after every
    /// chunk, so the card alone does not mean finished: the pipeline's own state does. Null for any other run.
    /// </summary>
    private CloudRunProbe? PipelineProbe(UniteBehaviourSession session, string folder, string card, bool checkpoint, DateTimeOffset now)
    {
        var stateDir = Path.Combine(local.RepoRoot!, PipelineStateDir, session.RunId);
        var statusPath = Path.Combine(stateDir, "status.json");
        if (!File.Exists(statusPath))
            return null;

        var statusText = ReadShared(statusPath);
        var (_, state, _) = BehaviourRunAdoption.ReadPipelineStatus(statusText);
        var progress = BehaviourRunAdoption.PipelineProgress(statusText);
        if (BehaviourRunAdoption.IsPipelineVerdict(state))
        {
            return File.Exists(card)
                ? new CloudRunProbe(SessionStates.Finished, checkpoint, progress ?? $"The pipeline finished ({state}).", WrittenAt(card))
                : new CloudRunProbe(SessionStates.Failed, checkpoint, $"The pipeline ended ({state}) without a brain in the run folder.", WrittenAt(statusPath));
        }

        if (state == "failed")
            return new CloudRunProbe(SessionStates.Failed, checkpoint, (progress ?? "The pipeline failed.") + " Log: scripts/global/.local/unite_pipeline/" + session.RunId + "/train.log.",
                WrittenAt(statusPath));

        var activity = ActivityFiles.Select(f => Path.Combine(folder, f))
            .Append(statusPath)
            .Append(Path.Combine(stateDir, "train.log"))
            .Where(File.Exists)
            .Select(WrittenAt)
            .Max();
        if (now - activity <= PipelineSilenceLimit)
            return new CloudRunProbe(SessionStates.Running, checkpoint,
                progress ?? "Training in rounds (unite_pipeline.py): each round ends with a brain and the 10-environment check.");

        // The pipeline was closed between or during chunks: the last chunk's brain (if any) is the run's result.
        return File.Exists(card)
            ? new CloudRunProbe(SessionStates.Finished, checkpoint, "The pipeline stopped before its verdict; the last chunk's brain is the result.", WrittenAt(card))
            : new CloudRunProbe(SessionStates.Failed, checkpoint, "No progress for a while: the pipeline window may have been closed." +
                (checkpoint ? " Its last checkpoint can be continued." : ""), activity);
    }

    /// <summary>Where unite_pipeline.py keeps each run's status, relative to the repo.</summary>
    public const string PipelineStateDir = "scripts/global/.local/unite_pipeline";

    /// <summary>A pipeline run's status.json text, or null (none, or this app is not on the laptop).</summary>
    public string? ReadPipelineStatus(string runId)
    {
        if (!IsAvailable || !BehaviourRunAdoption.IsRunId(runId))
            return null;
        var path = Path.Combine(local.RepoRoot!, PipelineStateDir, runId, "status.json");
        return File.Exists(path) ? ReadShared(path) : null;
    }

    /// <summary>
    /// Deletes a laptop run: its folder under <c>docs/unite/behaviour_runs</c> and its pipeline status (Delete behaviour /
    /// Delete all, owner 2026-12-08). Null when it is gone, else why it stayed (seen from Azure, or a file still open).
    /// A folder left behind would be adopted again by the next <c>/api/global/training/adopt</c>.
    /// </summary>
    public string? DeleteRun(string runId)
    {
        if (!BehaviourRunAdoption.IsRunId(runId))
            return null;
        if (!IsAvailable)
            return $"The laptop run {runId} is on your PC: delete it from http://localhost:8000 there, or its folder comes back on the next adopt.";

        string? problem = null;
        foreach (var dir in new[] { RunFolder(runId), Path.Combine(local.RepoRoot!, PipelineStateDir, runId) })
        {
            if (!Directory.Exists(dir))
                continue;
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problem = $"Part of the laptop run {runId} could not be deleted ({ex.Message}). Close its trainer window and delete again.";
            }
        }

        return problem;
    }

    /// <summary>
    /// Delete all (owner 2026-12-08): every laptop run folder and pipeline status, adopted or not, so nothing is
    /// adopted back. Returns how many run folders went and the problems; nothing to do when this is not the laptop.
    /// </summary>
    public (int Deleted, List<string> Problems) DeleteAllRuns()
    {
        var problems = new List<string>();
        if (!IsAvailable)
            return (0, problems);

        var deleted = 0;
        foreach (var root in new[] { RunsRoot, Path.Combine(local.RepoRoot!, PipelineStateDir) })
        {
            if (!Directory.Exists(root))
                continue;
            foreach (var dir in Directory.GetDirectories(root))
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                    if (root == RunsRoot)
                        deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    problems.Add($"{Path.GetFileName(dir)} could not be deleted ({ex.Message}).");
                }
            }
        }

        return (deleted, problems);
    }

    private static DateTimeOffset WrittenAt(string path) => new(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);

    /// <summary>Reads a file another process may be rewriting (the pipeline saves status.json after every chunk).</summary>
    private static string? ReadShared(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (IOException)
        {
            return null;
        }
    }
}
