using System.ComponentModel;
using System.Diagnostics;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Runs one UNITE factory cycle on the PC (<c>unite_factory.py cycle</c>, like the scheduled task, with the Python it
/// last ran with): the Training page's Check button, and <see cref="CheckSoon"/> after a behaviour is added, edited,
/// deleted, marked Complete or given its AI reward, so Next in line shows the change within a minute instead of
/// at the next 15-minute check (owner, 2026-12-16).
/// </summary>
public sealed class FactoryCheckRunner
{
    public const string AlreadyRunning = "A check is already running. The page updates when it finishes.";

    private readonly LocalTrainingService _local;
    private readonly TimeProvider _clock;
    private readonly ILogger<FactoryCheckRunner> _logger;
    private readonly FactoryCheckQueue _queue;
    private readonly Lock _gate = new();
    private Task? _running;

    public FactoryCheckRunner(LocalTrainingService local, IConfiguration config, TimeProvider clock, ILogger<FactoryCheckRunner> logger)
    {
        _local = local;
        _clock = clock;
        _logger = logger;
        // Only the owner's dev site on the PC: never in tests (Testing), the hermetic sandbox, or Azure.
        ChecksOnChange = local.IsAvailable && !UniteSandbox.IsEnabled && config.GetValue("Factory:CheckOnBehaviourChange", true);
        _queue = new FactoryCheckQueue(IsBusy, () => Start().Run, clock);
    }

    /// <summary>True when a behaviour change starts a check (see the constructor).</summary>
    public bool ChecksOnChange { get; }

    /// <summary>A behaviour changed: check soon (after the running check, if any). Returns at once.</summary>
    public void CheckSoon()
    {
        if (ChecksOnChange)
            _ = _queue.RequestAsync();
    }

    /// <summary>True while this site's check, or any cycle holding the factory's lock, runs.</summary>
    public bool IsBusy() =>
        _local.RepoRoot is { } root && (_running is { IsCompleted: false } || FactoryControls.IsCycleRunning(root, _clock.GetUtcNow()));

    /// <summary>Starts a check now: its task, or the reason (and HTTP status) it could not start.</summary>
    public (Task? Run, string? Problem, int Status) Start()
    {
        if (_local.RepoRoot is not { } root)
            return (null, "A check can only run when the site runs on your PC.", StatusCodes.Status409Conflict);
        lock (_gate)
        {
            if (IsBusy())
                return (null, AlreadyRunning, StatusCodes.Status409Conflict);
            var script = Path.Combine(root, "scripts", "global", "unite_factory.py");
            if (!File.Exists(script))
                return (null, "The factory script is missing from this PC's repo.", StatusCodes.Status409Conflict);

            var start = new ProcessStartInfo(FactoryControls.PythonPath(root) ?? "python")
            {
                WorkingDirectory = root,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add(script);
            start.ArgumentList.Add("cycle");
            Process? proc;
            try
            {
                proc = Process.Start(start);
            }
            catch (Win32Exception ex)
            {
                _logger.LogWarning(ex, "Could not start a factory check");
                return (null, "Python could not be started for the check: " + ex.Message, StatusCodes.Status500InternalServerError);
            }
            if (proc is null)
                return (null, "Python could not be started for the check.", StatusCodes.Status500InternalServerError);

            var logPath = Path.Combine(root, "scripts", "global", ".local", "unite_factory", "last_check.log");
            _running = Task.Run(() => CaptureAsync(proc, logPath));
            return (_running, null, StatusCodes.Status200OK);
        }
    }

    /// <summary>Waits for the check and keeps its output in last_check.log. Never throws.</summary>
    private async Task CaptureAsync(Process proc, string logPath)
    {
        try
        {
            using (proc)
            {
                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                var stderrTask = proc.StandardError.ReadToEndAsync();
                await proc.WaitForExitAsync();
                var combined = (await stdoutTask) + (await stderrTask);
                Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
                await File.WriteAllTextAsync(logPath, combined);
                if (proc.ExitCode != 0)
                    _logger.LogWarning("Factory check exited {ExitCode}: {Output}", proc.ExitCode, combined.Length > 400 ? combined[^400..] : combined);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not capture factory check output");
        }
    }
}
