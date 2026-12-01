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

    private string? TrainerDir => local.RepoRoot is { } root ? Path.Combine(root, "docs", "unite", "tools") : null;

    /// <summary>True only when this app runs on the laptop with the repo's trainer beside it.</summary>
    public bool IsAvailable => env.IsDevelopment() && TrainerDir is { } dir && File.Exists(Path.Combine(dir, "unite_train.py"));

    public string RunFolder(string runId) => Path.Combine(local.RepoRoot!, BehaviourTrainingPlan.LaptopRunFolder(runId));

    /// <summary>Starts the trainer window (or, dry, says what it would run). <paramref name="continueFrom"/> is the stopped run.</summary>
    public TrainActionResponse Start(UniteBehaviourRecord behaviour, string runId, UniteBehaviourSession? continueFrom, bool dry,
        string? improveFrom = null)
    {
        if (!IsAvailable)
            return new TrainActionResponse { Ok = false, Mode = "laptop", Output = "Laptop training works only when this app runs on the laptop (http://localhost:8000)." };

        var checkpoint = continueFrom is null ? null : $"../behaviour_runs/{continueFrom.RunId}/checkpoint.pt";
        var command = BehaviourTrainingPlan.LaptopCommand(behaviour, runId, checkpoint, improveFrom);
        if (dry)
        {
            return new TrainActionResponse
            {
                Ok = true,
                Mode = "laptop",
                RunId = runId,
                Output = $"DRY RUN: nothing started.\nIn {TrainerDir} a new PowerShell window would run:\n{command}",
            };
        }

        var folder = RunFolder(runId);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "launch.txt"), command + Environment.NewLine);
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell",
                Arguments = $"-NoExit -ExecutionPolicy Bypass -Command \"{command}\"",
                WorkingDirectory = TrainerDir!,
                UseShellExecute = true,
            }) ?? throw new InvalidOperationException("PowerShell did not start.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not start laptop training {RunId}", runId);
            return new TrainActionResponse { Ok = false, Mode = "laptop", Output = $"Could not start PowerShell: {ex.Message}" };
        }

        logger.LogInformation("Laptop training {RunId} started for {Behaviour}", runId, behaviour.Id);
        return new TrainActionResponse
        {
            Ok = true,
            Mode = "laptop",
            RunId = runId,
            Output = $"Training started in a new PowerShell window ({runId}).\nRun folder: {BehaviourTrainingPlan.LaptopRunFolder(runId)}" +
                     (continueFrom is null ? "" : $"\nContinuing {continueFrom.RunId}."),
        };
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
        if (!IsAvailable)
            return null;
        var path = Path.Combine(RunFolder(runId), fileName);
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    /// <summary>Where a laptop run stands, read from its folder; null when this app is not on the laptop.</summary>
    public CloudRunProbe? Probe(UniteBehaviourSession session)
    {
        if (!IsAvailable)
            return null;

        var folder = RunFolder(session.RunId);
        var checkpoint = File.Exists(Path.Combine(folder, "checkpoint.pt"));
        if (File.Exists(Path.Combine(folder, "policy.training.json")))
            return new CloudRunProbe(SessionStates.Finished, checkpoint, "Finished the whole schedule: brain, card and 10-environment results are in the run folder.");
        if (File.Exists(Path.Combine(folder, "stopped.json")))
            return new CloudRunProbe(SessionStates.Stopped, checkpoint, "Stopped with a checkpoint.");

        var now = clock.GetUtcNow();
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
}
