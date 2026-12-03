using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.ComponentModel;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Launches local GPU/CPU training directly from the web app when it is running locally on
/// the owner's PC (<c>Development</c> environment with <c>scripts/global/run_gpu_queue.ps1</c>
/// present). In Azure/Production this service is always unavailable; no separate local helper
/// or token is needed when running locally.
/// </summary>
public sealed class LocalTrainingService
{
    private readonly IWebHostEnvironment _env;
    private readonly GlobalDataStore _store;
    private readonly ILogger<LocalTrainingService> _logger;
    private readonly string? _repoRoot;
    private readonly string? _workspaceRoot;
    private readonly string? _runQueueScript;

    public LocalTrainingService(
        IWebHostEnvironment env,
        GlobalDataStore store,
        ILogger<LocalTrainingService> logger)
    {
        _env = env;
        _store = store;
        _logger = logger;
        _repoRoot = FindRepoRoot(env.ContentRootPath);
        _workspaceRoot = _repoRoot is null ? null : Directory.GetParent(_repoRoot)?.FullName;
        var script = _repoRoot is null ? null : Path.Combine(_repoRoot, "scripts", "global", "run_gpu_queue.ps1");
        _runQueueScript = script is not null && File.Exists(script) ? script : null;
    }

    /// <summary>True only when the web app is running locally on the owner's PC with the repo scripts present.</summary>
    public bool IsAvailable => _env.IsDevelopment() && _runQueueScript is not null && _workspaceRoot is not null;

    /// <summary>Resolved repo root when running locally, or null in hosted environments.</summary>
    public string? RepoRoot => _repoRoot;

    /// <summary>Saves the queue JSON and (unless <c>SaveOnly</c>) starts <c>run_gpu_queue.ps1</c> in a new PowerShell window.</summary>
    public TrainActionResponse Execute(LocalTrainRequest request)
    {
        if (!IsAvailable)
        {
            return new TrainActionResponse
            {
                Ok = false,
                Mode = "local",
                Output = "Local training is only available when running the web app locally on this PC (http://localhost:8000).",
            };
        }

        var catalog = _store.LoadQueue().Jobs;
        var (json, summary, error) = TrainingPayloadBuilder.BuildLocalQueuePayload(request, catalog);
        if (error is not null || json is null)
        {
            return new TrainActionResponse { Ok = false, Mode = "local", Output = error ?? "Invalid queue request." };
        }

        var queuesDir = Path.Combine(_repoRoot!, "scripts", "global", ".local", "queues");
        Directory.CreateDirectory(queuesDir);
        var runId = $"{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}"[..24];
        var queueName = TrainingPayloadBuilder.SafeName(request.Name);
        var queueFile = Path.Combine(queuesDir, request.SaveOnly ? $"{queueName}.json" : $"{queueName}_{runId}.json");
        File.WriteAllText(queueFile, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        if (request.SaveOnly)
        {
            return new TrainActionResponse
            {
                Ok = true,
                Mode = "local",
                Output = $"Saved {Path.GetFileName(queueFile)}: {summary}",
            };
        }

        var psi = new ProcessStartInfo
        {
            FileName = "powershell",
            WorkingDirectory = _workspaceRoot!,
            UseShellExecute = false,
            CreateNoWindow = false,
        };
        psi.ArgumentList.Add("-NoExit");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(_runQueueScript!);
        psi.ArgumentList.Add("-QueueFile");
        psi.ArgumentList.Add(queueFile);
        psi.ArgumentList.Add("-RunId");
        psi.ArgumentList.Add(runId);
        if (request.Dry)
            psi.ArgumentList.Add("-DryRun");

        try
        {
            using var process = Process.Start(psi);
            if (process is null)
                throw new InvalidOperationException("PowerShell did not start.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to start local training queue {QueueFile}", queueFile);
            return new TrainActionResponse
            {
                Ok = false,
                Mode = "local",
                Output = $"Could not start PowerShell: {ex.Message}",
            };
        }

        var kind = request.Dry ? "Dry run" : "Local training";
        _logger.LogInformation("{Kind} started from local web app: {Summary} ({QueueFile})", kind, summary, queueFile);
        return new TrainActionResponse
        {
            Ok = true,
            Mode = "local",
            RunId = runId,
            Output = $"{kind} started in a new PowerShell window: {summary}.\nQueue file: {queueFile}\nReport: scripts/global/.local/runs/<stamp>/summary.md",
        };
    }

    /// <summary>Read queue runner state and a bounded tail of its current log.</summary>
    public List<TrainingRunStatusDto> GetRuns()
    {
        var runs = new List<TrainingRunStatusDto>();
        if (!IsAvailable)
            return runs;
        var root = Path.Combine(_repoRoot!, "scripts", "global", ".local", "runs");
        if (!Directory.Exists(root))
            return runs;
        foreach (var dir in Directory.EnumerateDirectories(root).OrderByDescending(Path.GetFileName))
        {
            var statePath = Path.Combine(dir, "status.json");
            if (!File.Exists(statePath))
                continue;
            try
            {
                using var stateStream = new FileStream(statePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var stateReader = new StreamReader(stateStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var state = JsonSerializer.Deserialize(stateReader.ReadToEnd(), GlobalJsonContext.Default.LocalTrainingStateDto)
                    ?? throw new JsonException("Empty local training state.");
                if (!string.Equals(state.RunId, Path.GetFileName(dir), StringComparison.Ordinal))
                    throw new JsonException("Training run ID does not match its directory.");
                var status = state.Status;
                if (status is "starting" or "waiting" or "running")
                {
                    try
                    {
                        using var process = Process.GetProcessById(state.ProcessId);
                        if (process.HasExited || Math.Abs((process.StartTime.ToUniversalTime() - state.ProcessStartedUtc.UtcDateTime).TotalSeconds) > 2)
                            status = "interrupted";
                    }
                    catch (ArgumentException) { status = "interrupted"; }
                    catch (InvalidOperationException) { status = "interrupted"; }
                    catch (Win32Exception ex)
                    {
                        _logger.LogWarning(ex, "Cannot check local training process for {RunId}", state.RunId);
                        status = "unknown";
                    }
                }
                var logName = state.Log;
                var log = !string.IsNullOrEmpty(logName) && Path.GetFileName(logName) == logName
                    ? Path.Combine(dir, logName) : Path.Combine(dir, "queue.log");
                if (!File.Exists(log))
                    log = Path.Combine(dir, "queue.log");
                runs.Add(new TrainingRunStatusDto
                {
                    Id = state.RunId,
                    Location = "Local",
                    Job = state.Job ?? state.Queue,
                    Status = status,
                    StartedUtc = state.StartedUtc,
                    JobStartedUtc = state.JobStartedUtc,
                    PlannedHours = state.PlannedHours,
                    Detail = state.Dry ? "Dry run" : null,
                    Log = File.Exists(log) ? ReadTail(log) : null,
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _logger.LogWarning(ex, "Could not read local training status {StatePath}", statePath);
                runs.Add(new TrainingRunStatusDto
                {
                    Id = Path.GetFileName(dir),
                    Location = "Local",
                    Job = "Unknown",
                    Status = "unknown",
                    Detail = "Could not read this run's status.",
                });
            }
        }
        return runs.Where(IsActive).Concat(runs.Where(run => !IsActive(run)).Take(30)).ToList();
    }

    private static bool IsActive(TrainingRunStatusDto run) => run.Status is "starting" or "waiting" or "running";

    private static string ReadTail(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(Math.Max(0, stream.Length - 16384), SeekOrigin.Begin);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    internal static string? FindRepoRoot(string contentRootPath)
    {
        var dir = new DirectoryInfo(contentRootPath);
        for (var i = 0; i < 6 && dir is not null; i++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PoPunkouterSoftware.slnx")))
                return dir.FullName;
        }

        return null;
    }
}
