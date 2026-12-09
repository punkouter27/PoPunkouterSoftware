using System.Diagnostics;
using PoPunkouterSoftware.Infrastructure;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Runs a UNITE tool from <c>docs/unite/tools</c> on the PC: Mark Complete (<c>brains.py publish</c>,
/// <c>run_report.py</c>) and Export to repo (<c>brains.py fetch</c>, <c>adopt_creature.py</c>, <c>accept_app.py</c>).
/// Prefers the pre-installed <c>scripts/global/.local/envs/robottrain</c> Python when present (zero <c>uv</c>
/// cold-resolve overhead), falling back to <c>uv run --no-project --python 3.12 [--with …] python …</c>.
/// </summary>
internal static class UniteToolRunner
{
    /// <summary>
    /// The <c>uv</c> arguments before the tool: Python 3.12 (the x64 build on Windows ARM, as the trainer uses, because
    /// mujoco has no win_arm64 wheel and its source build fails), plus <paramref name="with"/> packages for the run.
    /// </summary>
    internal static List<string> UvArgs(params string[] with)
    {
        var args = new List<string> { "run", "--no-project", "--python", BehaviourTrainingPlan.LaptopPython() };
        foreach (var package in with)
            args.AddRange(["--with", package]);
        args.Add("python");
        return args;
    }

    /// <summary>Resolves the pre-installed local <c>robottrain</c> Python if present beside <paramref name="workingDirectory"/>.</summary>
    internal static string? FindLocalRobottrainPython(string workingDirectory)
    {
        var dir = new DirectoryInfo(workingDirectory);
        for (var i = 0; i < 6 && dir is not null; i++, dir = dir.Parent)
        {
            var win = Path.Combine(dir.FullName, "scripts", "global", ".local", "envs", "robottrain", "Scripts", "python.exe");
            if (File.Exists(win))
                return win;
            var unix = Path.Combine(dir.FullName, "scripts", "global", ".local", "envs", "robottrain", "bin", "python");
            if (File.Exists(unix))
                return unix;
        }

        return null;
    }

    /// <summary>Runs the tool via local <c>robottrain</c> Python when available, else <c>uv</c>; returns (exit code 0, stdout + stderr).</summary>
    internal static async Task<(bool Ok, string Output)> RunAsync(string workingDirectory, IEnumerable<string> uvArgs, IEnumerable<string> args,
        ILogger logger, CancellationToken ct)
    {
        var localPy = FindLocalRobottrainPython(workingDirectory);
        var psi = new ProcessStartInfo(localPy ?? "uv")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (PoPunkouterSoftware.Shared.UniteSandbox.IsEnabled)
        {
            Directory.CreateDirectory(PoPunkouterSoftware.Shared.UniteSandbox.RootDir);
            psi.Environment["UNITE_BRAINS_INDEX"] = PoPunkouterSoftware.Shared.UniteSandbox.BrainsIndexPath;
            psi.Environment["UNITE_BRAINS_CACHE"] = PoPunkouterSoftware.Shared.UniteSandbox.BrainsCacheDir;
            psi.Environment["UNITE_LOCAL_STORE"] = "1";
        }
        if (localPy is not null)
        {
            psi.ArgumentList.Add("-u");
            foreach (var a in args)
                psi.ArgumentList.Add(a);
        }
        else
        {
            foreach (var a in uvArgs.Concat(args))
                psi.ArgumentList.Add(a);
        }

        try
        {
            using var process = Process.Start(psi) ?? throw new InvalidOperationException($"{psi.FileName} did not start");
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode == 0, await stdout + await stderr);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "UNITE tool failed to run in {Dir}", workingDirectory);
            return (false, $"Could not run the UNITE tool: {ex.Message}");
        }
    }
}
