using System.ComponentModel;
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
        // Disabled by default on localhost so local dev never spawns factory cycles or interferes with Azure.
        // Opt-in only via Factory:CheckOnBehaviourChange=true.
        ChecksOnChange = local.IsAvailable && !UniteSandbox.IsEnabled && config.GetValue("Factory:CheckOnBehaviourChange", false);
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

    /// <summary>Stops any running factory cycle process holding <c>cycle.lock</c>.</summary>
    public bool CancelRunning() =>
        _local.RepoRoot is { } root && FactoryControls.TryStopCycleProcess(root);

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

            var python = FactoryControls.PythonPath(root) ?? "python";
            var logPath = Path.Combine(root, "scripts", "global", ".local", "unite_factory", "last_check.log");
            _running = Task.Run(() => CaptureAsync(python, script, root, logPath));
            return (_running, null, StatusCodes.Status200OK);
        }
    }

    /// <summary>Runs the check and keeps its output in last_check.log. Never throws.</summary>
    private async Task CaptureAsync(string python, string script, string root, string logPath)
    {
        try
        {
            var result = await ProcessRunner.RunAsync(
                python,
                [script, "cycle"],
                workingDirectory: root,
                timeout: TimeSpan.FromMinutes(15));
            if (!result.Started)
            {
                _logger.LogWarning("Python could not be started for the factory check.");
                return;
            }
            var combined = result.TimedOut
                ? "Factory check timed out after 15 minutes."
                : result.Stdout + result.Stderr;
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            await File.WriteAllTextAsync(logPath, combined);
            if (!result.Succeeded)
                _logger.LogWarning("Factory check exited {ExitCode}: {Output}", result.ExitCode, combined.Length > 400 ? combined[^400..] : combined);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or Win32Exception)
        {
            _logger.LogWarning(ex, "Could not capture factory check output");
        }
    }
}
