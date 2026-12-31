using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.SignalR;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Trains a behaviour on the owner's laptop when this app runs there (localhost, Development): runs the UNITE trainer
/// directly with the local <c>robottrain</c> Python (falling back to <c>uv</c>), streaming output into
/// <c>unite/behaviour_runs/&lt;run&gt;/train.log</c> and broadcasting live updates over SignalR (<see cref="RefreshHub"/>).
/// Stop writes a <c>STOP</c> file the trainer checks after every iteration. A run that stops running is copied to the
/// cloud run archive (<see cref="UniteRunArchive"/>), which is where the Azure site reads it.
/// </summary>
public sealed partial class BehaviourLaptopTrainer(IWebHostEnvironment env, LocalTrainingService local, TimeProvider clock,
    IHubContext<RefreshHub> hub, UniteRunArchive archive, ILogger<BehaviourLaptopTrainer> logger)
{
    /// <summary>A run that has not written its log this long after starting is presumed dead (uv's first install included).</summary>
    public static readonly TimeSpan StartGrace = TimeSpan.FromMinutes(20);

    /// <summary>A run whose log or checkpoint has not changed this long is presumed dead (the trainer exited unexpectedly).</summary>
    public static readonly TimeSpan SilenceLimit = TimeSpan.FromMinutes(10);

    /// <summary>The files a live run keeps touching: live trainer output, the CSV log every iteration, and the checkpoint every 25.</summary>
    private static readonly string[] ActivityFiles = ["train.log", "train_log.csv", "checkpoint.pt"];

    private readonly Lazy<bool> _gpu = new(DetectNvidiaGpu);
    private readonly ConcurrentDictionary<string, Process> _activeProcesses = new(StringComparer.Ordinal);

    /// <summary>True when this PC has an NVIDIA GPU (nvidia-smi lists one): the trainer's MuJoCo Warp backend can run.</summary>
    public bool HasGpu => IsAvailable && _gpu.Value;

    /// <summary>True when this app runs locally on a Windows ARM64 CPU (no native ARM64 PyTorch/MuJoCo wheels or NVIDIA GPU).</summary>
    public bool IsArm64 => IsAvailable && OperatingSystem.IsWindows()
        && System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64;

    /// <summary>Plain-English notice for local training constraints on this machine (ARM64), or null.</summary>
    public string? PlatformNote => IsArm64
        ? "This PC is Windows ARM64: native ARM64 PyTorch/MuJoCo wheels and NVIDIA GPU (Warp) training are not available. Local training runs via emulated x64 CPU (slow — fine for quick tests; use Google Cloud for full release runs)."
        : null;

    /// <summary>Whether a fresh laptop run of <paramref name="skill"/> trains on the GPU.</summary>
    public bool UsesGpu(string? skill, IEnumerable<UniteSkillDto>? dynamicSkills = null) =>
        HasGpu && TrainingSchedule.GpuSupports(skill, dynamicSkills);

    private static bool DetectNvidiaGpu()
    {
        try
        {
            var result = ProcessRunner.RunAsync("nvidia-smi", ["-L"], timeout: TimeSpan.FromSeconds(5))
                .GetAwaiter().GetResult();
            return result.Succeeded && result.Stdout.Contains("GPU", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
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

    /// <summary>The folder holding every laptop run (<c>unite/behaviour_runs</c>).</summary>
    public string RunsRoot => Path.Combine(local.RepoRoot!, BehaviourTrainingPlan.LaptopRunsDir);

    /// <summary>The run id of a currently live laptop training process, or null when idle.</summary>
    public string? ActiveRunId()
    {
        foreach (var (id, proc) in _activeProcesses)
        {
            try
            {
                if (!proc.HasExited)
                    return id;
            }
            catch (InvalidOperationException)
            {
                // Process already disposed.
            }
        }
        return null;
    }

    /// <summary>Starts the trainer window (or, dry, says what it would run). <paramref name="continueFrom"/> is the stopped run.</summary>
    public TrainActionResponse Start(UniteBehaviourRecord behaviour, string runId, UniteBehaviourSession? continueFrom, bool dry,
        string? improveFrom = null, bool quick = false, bool fullCurriculum = false, UniteGeneratedSkillRecord? generatedSkill = null,
        bool pipeline = false, double? stepsPerSecond = null, string? algo = null, int? peftRank = null, bool? useAmpStyle = null)
    {
        if (!IsAvailable)
            return new TrainActionResponse { Ok = false, Mode = "laptop", Output = "Laptop training works only when this app runs on the laptop (http://localhost:8000)." };

        if (!dry && ActiveRunId() is { } busyRun)
        {
            return new TrainActionResponse
            {
                Ok = false,
                Mode = "laptop-busy",
                Output = $"Another laptop training run is already active ({busyRun}). Stop it or wait for it to finish before starting another run on this GPU.",
            };
        }

        UniteSandbox.ThrowIfProduction(env.IsProduction());
        var sandbox = UniteSandbox.IsEnabled;
        var localPy = UniteToolRunner.FindLocalRobottrainPython(local.RepoRoot!);
        var checkpoint = continueFrom is null ? null : $"../behaviour_runs/{continueFrom.RunId}/checkpoint.pt";
        var skillSpecArg = generatedSkill is null ? null : $"../behaviour_runs/{runId}/skill_spec.json";
        var dynamicSkills = generatedSkill is null ? null : new[] { generatedSkill.ToSkillDto() };
        var useGpu = continueFrom is not null ? WasGpuRun(continueFrom.RunId) : UsesGpu(behaviour.Skill, dynamicSkills);
        var usePipeline = !sandbox && pipeline && continueFrom is null && !quick;
        var effectiveImprove = improveFrom;
        var command = usePipeline
            ? BehaviourTrainingPlan.LaptopPipelineCommand(behaviour, runId, effectiveImprove, useGpu, fullCurriculum, skillSpecArg, localPy)
            : BehaviourTrainingPlan.LaptopCommand(behaviour, runId, checkpoint, effectiveImprove, BehaviourTrainingPlan.LaptopPython(), quick,
                gpu: useGpu, fullCurriculum: fullCurriculum, skillSpecPath: skillSpecArg, localPython: localPy, sandbox: sandbox, stepsPerSecond: stepsPerSecond,
                algo: algo, peftRank: peftRank, useAmpStyle: useAmpStyle);
        var workingDir = usePipeline ? local.RepoRoot! : TrainerDir!;
        if (dry)
        {
            return new TrainActionResponse
            {
                Ok = true,
                Mode = "laptop",
                RunId = runId,
                Output = $"DRY RUN: nothing started.\nIn {workingDir} the trainer would run:\n{command}",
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
        var logFile = Path.Combine(folder, "train.log");
        try
        {
            StartCapturedProcess(command, workingDir, logFile, runId, behaviour.Id);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not start laptop training {RunId}", runId);
            return new TrainActionResponse { Ok = false, Mode = "laptop", Output = $"Could not start trainer: {ex.Message}" };
        }

        logger.LogInformation("Laptop training {RunId} started for {Behaviour} (pipeline={Pipeline}, sandbox={Sandbox}, localPy={LocalPy})",
            runId, behaviour.Id, usePipeline, sandbox, localPy is not null);
        return new TrainActionResponse
        {
            Ok = true,
            Mode = "laptop",
            RunId = runId,
            Output = (sandbox
                         ? $"Sandbox training started ({runId}): fast smoke run streaming to train.log.\n"
                         : usePipeline
                             ? $"Chunked pipeline started ({runId}): trains in chunks with GPU cooldown until portable (10/10) or plateau.\n"
                             : $"Training started ({runId}), streaming output to train.log.\n")
                     + $"Run folder: {BehaviourTrainingPlan.LaptopRunFolder(runId)}"
                     + (continueFrom is null ? "" : $"\nContinuing {continueFrom.RunId}."),
        };
    }

    /// <summary>An export that has not produced its card this long after starting is presumed dead (uv's first install included).</summary>
    public static readonly TimeSpan ExportLimit = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Export now: turns a stopped run's checkpoint into a brain in the same folder, streaming output to train.log (or,
    /// dry, says what it would run). The run then finishes like a full one and its brain becomes a candidate.
    /// </summary>
    public TrainActionResponse Export(UniteBehaviourRecord behaviour, UniteBehaviourSession stopped, bool dry)
    {
        if (!IsAvailable)
            return new TrainActionResponse { Ok = false, Mode = "export", Output = "Make a brain now works only when this app runs on the laptop (http://localhost:8000)." };

        var folder = RunFolder(stopped.RunId);
        if (!File.Exists(Path.Combine(folder, "checkpoint.pt")))
            return new TrainActionResponse { Ok = false, Mode = "export", Output = $"{BehaviourTrainingPlan.LaptopRunFolder(stopped.RunId)} has no checkpoint.pt to export." };

        var localPy = UniteToolRunner.FindLocalRobottrainPython(local.RepoRoot!);
        var skillSpecArg = File.Exists(Path.Combine(folder, "skill_spec.json")) ? $"../behaviour_runs/{stopped.RunId}/skill_spec.json" : null;
        var command = BehaviourTrainingPlan.LaptopExportCommand(behaviour, stopped.RunId, BehaviourTrainingPlan.LaptopPython(), skillSpecArg, localPy);
        if (dry)
        {
            return new TrainActionResponse
            {
                Ok = true,
                Mode = "export",
                RunId = stopped.RunId,
                Output = $"DRY RUN: nothing started.\nIn {TrainerDir} the exporter would run:\n{command}",
            };
        }

        File.WriteAllText(Path.Combine(folder, BehaviourTrainingPlan.ExportMarker), command + Environment.NewLine);
        var logFile = Path.Combine(folder, "train.log");
        try
        {
            StartCapturedProcess(command, TrainerDir!, logFile, stopped.RunId, behaviour.Id);
        }
        catch (Exception ex)
        {
            File.Delete(Path.Combine(folder, BehaviourTrainingPlan.ExportMarker));
            logger.LogWarning(ex, "Could not start the export of {RunId}", stopped.RunId);
            return new TrainActionResponse { Ok = false, Mode = "export", Output = $"Could not start exporter: {ex.Message}" };
        }

        logger.LogInformation("Laptop export of {RunId} started for {Behaviour}", stopped.RunId, behaviour.Id);
        return new TrainActionResponse
        {
            Ok = true,
            Mode = "export",
            RunId = stopped.RunId,
            Output = $"Exporting {stopped.RunId}: ONNX, then the 10-environment check (streaming to train.log).\n" +
                     "UNITE Home updates as soon as the brain is ready.",
        };
    }

    /// <summary>
    /// Runs <paramref name="command"/> in a background non-windowed PowerShell host, piping stdout + stderr directly
    /// into <paramref name="logFile"/> and pushing SignalR <c>TrainingUpdated</c> notifications on start, progress, and exit.
    /// </summary>
    private void StartCapturedProcess(string command, string workingDirectory, string logFile, string runId, string behaviourId)
    {
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(command));
        var psi = new ProcessStartInfo
        {
            FileName = "powershell",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-EncodedCommand");
        psi.ArgumentList.Add(encoded);

        var process = Process.Start(psi) ?? throw new InvalidOperationException("PowerShell did not start.");
        _activeProcesses[runId] = process;
        var runDir = Path.GetDirectoryName(logFile)!;
        try
        {
            File.WriteAllText(Path.Combine(runDir, "run_pid.txt"), process.Id.ToString(CultureInfo.InvariantCulture));
        }
        catch (IOException)
        {
            // Run folder may already have been deleted during cleanup.
        }
        NotifyTrainingUpdated(runId, behaviourId, "started");

        _ = Task.Run(async () =>
        {
            try
            {
                await using var stream = new FileStream(logFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                await using var writer = new StreamWriter(stream) { AutoFlush = true };
                var lastPush = DateTimeOffset.MinValue;
                var gate = new SemaphoreSlim(1, 1);
                LiveProgressMetrics? latestProgress = null;

                async Task PumpAsync(StreamReader reader)
                {
                    while (await reader.ReadLineAsync() is { } line)
                    {
                        LiveProgressMetrics? snapshot;
                        await gate.WaitAsync();
                        try
                        {
                            await writer.WriteLineAsync(line);
                            if (TryParseProgress(line) is { } parsed)
                                latestProgress = parsed;
                            snapshot = latestProgress;
                        }
                        finally
                        {
                            gate.Release();
                        }

                        var now = clock.GetUtcNow();
                        if (now - lastPush >= TimeSpan.FromSeconds(2))
                        {
                            lastPush = now;
                            NotifyTrainingUpdated(runId, behaviourId, "progress", snapshot);
                        }
                    }
                }

                await Task.WhenAll(PumpAsync(process.StandardOutput), PumpAsync(process.StandardError));
                await process.WaitForExitAsync();
                try
                {
                    await File.WriteAllTextAsync(
                        Path.Combine(runDir, "exit_code.txt"),
                        process.ExitCode.ToString(CultureInfo.InvariantCulture));
                }
                catch (IOException)
                {
                    // Run folder may already have been deleted during cleanup.
                }
                NotifyTrainingUpdated(runId, behaviourId, process.ExitCode == 0 ? "finished" : "failed");
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Log pump ended early for laptop training {RunId}", runId);
            }
            finally
            {
                _activeProcesses.TryRemove(new KeyValuePair<string, Process>(runId, process));
                process.Dispose();
            }
        });
    }

    private sealed record LiveProgressMetrics(int Iter, int TotalIters, double ProgressPercent, long EnvSteps, double EpisodeSeconds, double FallsPerMinute);

    private static LiveProgressMetrics? TryParseProgress(string line)
    {
        var match = ProgressLineRegex().Match(line);
        if (!match.Success)
            return null;
        if (!int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var iter)
            || !int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var total)
            || total <= 0
            || !long.TryParse(match.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var steps)
            || !double.TryParse(match.Groups[4].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var epSec)
            || !double.TryParse(match.Groups[5].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var falls))
            return null;
        return new LiveProgressMetrics(iter, total, Math.Clamp(100.0 * iter / total, 0.0, 100.0), steps, epSec, falls);
    }

    private static bool? IsSavedPidAlive(string folder)
    {
        var pidPath = Path.Combine(folder, "run_pid.txt");
        if (!File.Exists(pidPath))
            return null;
        try
        {
            var raw = File.ReadAllText(pidPath).Trim();
            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) || pid <= 0)
                return false;
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return false;
        }
    }

    private static void WriteExitCode(string folder, int code)
    {
        try
        {
            File.WriteAllText(Path.Combine(folder, "exit_code.txt"), code.ToString(CultureInfo.InvariantCulture));
        }
        catch (IOException)
        {
            // Run folder may already have been deleted.
        }
    }

    private void NotifyTrainingUpdated(string runId, string behaviourId, string kind, LiveProgressMetrics? metrics = null)
    {
        object payload = metrics is null
            ? new { runId, behaviourId, kind }
            : new
            {
                runId,
                behaviourId,
                kind,
                iter = metrics.Iter,
                totalIters = metrics.TotalIters,
                progressPercent = metrics.ProgressPercent,
                envSteps = metrics.EnvSteps,
                episodeSeconds = metrics.EpisodeSeconds,
                fallsPerMinute = metrics.FallsPerMinute,
            };
        _ = hub.Clients.All.SendAsync("TrainingUpdated", payload)
            .ContinueWith(
                t => logger.LogDebug(t.Exception, "SignalR TrainingUpdated broadcast failed for {RunId}", runId),
                TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>Writes the STOP file; the trainer stops after its current iteration and saves a checkpoint.</summary>
    public TrainActionResponse RequestStop(string runId)
    {
        if (!IsAvailable)
            return new TrainActionResponse { Ok = false, Mode = "laptop", Output = "This run is on the laptop: stop it from the app running there." };

        var folder = RunFolder(runId);
        if (!Directory.Exists(folder))
            return new TrainActionResponse { Ok = false, Mode = "laptop", Output = $"The run folder {BehaviourTrainingPlan.LaptopRunFolder(runId)} is missing." };

        if (!_activeProcesses.ContainsKey(runId) && IsSavedPidAlive(folder) == false)
        {
            WriteExitCode(folder, 1);
            NotifyTrainingUpdated(runId, "", "stopped");
            return new TrainActionResponse
            {
                Ok = true,
                Mode = "laptop",
                RunId = runId,
                Output = "Trainer process had already exited; marked the run stopped so the GPU lane is free.",
            };
        }

        File.WriteAllText(Path.Combine(folder, "STOP"), $"stop requested {clock.GetUtcNow():O}{Environment.NewLine}");
        return new TrainActionResponse
        {
            Ok = true,
            Mode = "laptop",
            RunId = runId,
            Output = "Asked the trainer to stop. It finishes the current iteration (seconds), saves a checkpoint and says STOPPED in its window.",
        };
    }

    /// <summary>
    /// Stops a local training run immediately (used when deleting a model): writes <c>STOP</c> if the folder exists
    /// and terminates any tracked PowerShell/Python process tree so file handles release before deleting the run folder.
    /// </summary>
    public bool ForceStop(string runId)
    {
        if (!IsAvailable || !BehaviourRunAdoption.IsRunId(runId))
            return false;

        var stopped = false;
        var folder = RunFolder(runId);
        if (Directory.Exists(folder))
        {
            try
            {
                File.WriteAllText(Path.Combine(folder, "STOP"), $"force stop {clock.GetUtcNow():O}{Environment.NewLine}");
                stopped = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort before killing the process tree.
            }
        }

        if (_activeProcesses.TryRemove(runId, out var proc))
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                }
                stopped = true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception or ObjectDisposedException)
            {
                // Process already exited or disposed.
            }
        }
        else if (Directory.Exists(folder))
        {
            var pidPath = Path.Combine(folder, "run_pid.txt");
            if (File.Exists(pidPath)
                && int.TryParse(File.ReadAllText(pidPath).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var savedPid)
                && savedPid > 0)
            {
                try
                {
                    using var savedProc = Process.GetProcessById(savedPid);
                    if (!savedProc.HasExited)
                    {
                        savedProc.Kill(entireProcessTree: true);
                        savedProc.WaitForExit(3000);
                        stopped = true;
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception or IOException)
                {
                    // Saved process already exited.
                }
            }
        }

        return stopped;
    }

    /// <summary>
    /// Copies a laptop run's files to the cloud run archive in the background (only the files that changed); nothing when
    /// this app is not on the laptop. Called when a run stops running and whenever a finished run is read again, so a
    /// re-evaluated card reaches the archive too and runs from before the archive existed are copied once.
    /// </summary>
    public void Archive(string runId)
    {
        if (!IsAvailable || !archive.IsEnabled || !BehaviourRunAdoption.IsRunId(runId))
            return;
        var folder = RunFolder(runId);
        _ = Task.Run(async () =>
        {
            try
            {
                await archive.UploadAsync(runId, folder, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogWarning(ex, "Archiving laptop run {RunId} failed", runId);
            }
        });
    }

    /// <summary>
    /// A text file of a laptop run: from this PC's run folder while it is here, else from the cloud run archive (the Azure
    /// site, or a PC that did not train it). Null when neither has it.
    /// </summary>
    public async Task<string?> ReadRunFileAsync(string runId, string fileName, CancellationToken ct) =>
        await ReadRunBytesAsync(runId, fileName, ct) is { } bytes ? System.Text.Encoding.UTF8.GetString(bytes) : null;

    /// <summary>A file of a laptop run (the .onnx for the live player): this PC's run folder, else the cloud run archive.</summary>
    public async Task<byte[]?> ReadRunBytesAsync(string runId, string fileName, CancellationToken ct)
    {
        if (!BehaviourRunAdoption.IsRunId(runId))
            return null;
        if (IsAvailable && Directory.Exists(RunFolder(runId)))
            return ReadRunBytes(runId, fileName);
        return await archive.ReadAsync(runId, fileName, ct);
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

        var exitPath = Path.Combine(folder, "exit_code.txt");
        if (File.Exists(exitPath)
            && int.TryParse(File.ReadAllText(exitPath).Trim(), System.Globalization.CultureInfo.InvariantCulture, out var exitCode)
            && exitCode != 0)
        {
            var tail = ReadRunFile(session.RunId, "train.log") is { Length: > 0 } logText
                ? string.Join(" | ", logText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(3))
                : $"exit code {exitCode}";
            return new CloudRunProbe(SessionStates.Failed, checkpoint, $"Trainer exited ({exitCode}): {tail}", WrittenAt(exitPath));
        }

        // A session that already ended (stopped, failed, cancelled) never comes back to Running from its start grace.
        if (session.State != SessionStates.Running)
            return null;

        if (!_activeProcesses.ContainsKey(session.RunId) && IsSavedPidAlive(folder) == false)
        {
            WriteExitCode(folder, 1);
            return new CloudRunProbe(SessionStates.Failed, checkpoint,
                "Trainer process is no longer running (exited externally)." + (checkpoint ? " Its last checkpoint can be continued." : ""), now);
        }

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
    /// Deletes a laptop run: its folder under <c>unite/behaviour_runs</c> and its pipeline status (Delete behaviour /
    /// Delete all, owner 2026-12-08). Null when it is gone, else why it stayed (seen from Azure, or a file still open).
    /// A folder left behind would be adopted again by the next <c>/api/global/training/adopt</c>.
    /// </summary>
    public string? DeleteRun(string runId)
    {
        if (!BehaviourRunAdoption.IsRunId(runId))
            return null;
        if (!IsAvailable)
            return $"The laptop run {runId} is on your PC: delete it from http://localhost:8000 there, or its folder comes back on the next adopt.";

        if (_activeProcesses.ContainsKey(runId))
            ForceStop(runId);

        string? problem = null;
        foreach (var dir in new[] { RunFolder(runId), Path.Combine(local.RepoRoot!, PipelineStateDir, runId) })
        {
            if (!Directory.Exists(dir))
                continue;
            Exception? lastError = null;
            for (var attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                    lastError = null;
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    lastError = ex;
                    if (attempt < 3)
                        Thread.Sleep(150);
                }
            }
            if (lastError is not null)
                problem = $"Part of the laptop run {runId} could not be deleted ({lastError.Message}). Close its trainer window and delete again.";
        }

        if (problem is null)
            _ = archive.DeleteAsync(runId, CancellationToken.None);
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

        _ = archive.DeleteAllAsync(CancellationToken.None);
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

    [GeneratedRegex(@"iter\s+(\d+)/(\d+).*?steps=(\d+).*?ep=([\d.]+)s.*?falls/min=([\d.]+)", RegexOptions.CultureInvariant)]
    private static partial Regex ProgressLineRegex();
}
