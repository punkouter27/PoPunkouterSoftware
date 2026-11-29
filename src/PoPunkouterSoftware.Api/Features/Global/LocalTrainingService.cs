using System.Diagnostics;
using System.Text;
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
        var queueFile = Path.Combine(queuesDir, $"{TrainingPayloadBuilder.SafeName(request.Name)}.json");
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

        var args = $"-NoExit -ExecutionPolicy Bypass -File \"{_runQueueScript}\" -QueueFile \"{queueFile}\""
            + (request.Dry ? " -DryRun" : "");
        var psi = new ProcessStartInfo
        {
            FileName = "powershell",
            Arguments = args,
            WorkingDirectory = _workspaceRoot!,
            UseShellExecute = true,
        };

        try
        {
            Process.Start(psi);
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
            Output = $"{kind} started in a new PowerShell window: {summary}.\nQueue file: {queueFile}\nReport: scripts/global/.local/runs/<stamp>/summary.md",
        };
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
