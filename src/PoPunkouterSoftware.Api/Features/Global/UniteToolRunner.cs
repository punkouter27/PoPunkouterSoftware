using System.Diagnostics;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Single source of truth for pinned UNITE v3 Python packages and subprocess execution on the PC.
/// Prefers the pre-installed <c>scripts/global/.local/envs/robottrain</c> (or <c>docs/unite/tools/.venv</c>)
/// Python when present, falling back to <c>uv run --no-project --python 3.12 [--with …] python …</c>.
/// </summary>
internal static class UniteToolRunner
{
    internal const string Mujoco = "mujoco==4.1.0";
    internal const string Numpy = "numpy==2.5.5";
    internal const string Onnx = "onnx==1.23.2";

    internal static readonly string[] VerifyPackages = [Onnx, Numpy];
    internal static readonly string[] MujocoPackages = [Mujoco, Numpy];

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

    /// <summary>True when the venv that <paramref name="venvPython"/> belongs to has mujoco installed.</summary>
    internal static bool HasMujoco(string venvPython)
    {
        var bin = Path.GetDirectoryName(venvPython);
        if (bin is null || Path.GetDirectoryName(bin) is not { } venv)
            return false;
        if (Directory.Exists(Path.Combine(venv, "Lib", "site-packages", "mujoco")))
            return true;
        var lib = Path.Combine(venv, "lib");
        return Directory.Exists(lib) && Directory.EnumerateDirectories(lib, "python*")
            .Any(py => Directory.Exists(Path.Combine(py, "site-packages", "mujoco")));
    }

    /// <summary>Resolves the pre-installed local <c>robottrain</c> Python if present beside <paramref name="workingDirectory"/>.</summary>
    internal static string? FindLocalRobottrainPython(string workingDirectory)
    {
        var dir = new DirectoryInfo(workingDirectory);
        for (var i = 0; i < 6 && dir is not null; i++, dir = dir.Parent)
        {
            var win = Path.Combine(dir.FullName, "scripts", "global", ".local", "envs", "robottrain", "Scripts", "python.exe");
            if (File.Exists(win) && HasMujoco(win))
                return win;
            var unix = Path.Combine(dir.FullName, "scripts", "global", ".local", "envs", "robottrain", "bin", "python");
            if (File.Exists(unix) && HasMujoco(unix))
                return unix;
        }

        return null;
    }

    /// <summary>Resolves <c>robottrain</c>, <c>docs/unite/tools/.venv</c>, or <c>uv run</c> with <paramref name="fallbackPackages"/>.</summary>
    internal static (string Exe, List<string> PrefixArgs) ResolvePython(string repoRoot, string toolsDir, params string[] fallbackPackages)
    {
        var candidates = new[]
        {
            Path.Combine(repoRoot, "scripts", "global", ".local", "envs", "robottrain", "Scripts", "python.exe"),
            Path.Combine(repoRoot, "scripts", "global", ".local", "envs", "robottrain", "bin", "python"),
            Path.Combine(toolsDir, ".venv", "Scripts", "python.exe"),
            Path.Combine(toolsDir, ".venv", "bin", "python"),
        };
        foreach (var c in candidates)
        {
            if (File.Exists(c) && HasMujoco(c))
                return (c, []);
        }

        return ("uv", UvArgs(fallbackPackages));
    }

    /// <summary>Runs a short Python tool that prints a final JSON line on stdout (45 s timeout).</summary>
    internal static async Task<(bool Started, int ExitCode, string? JsonLine, string Stdout, string Stderr, bool TimedOut)> RunJsonLineAsync(
        string repoRoot, string toolsDir, IReadOnlyList<string> toolArgs, string[] fallbackPackages, CancellationToken ct, int timeoutSeconds = 45)
    {
        var (exe, prefixArgs) = ResolvePython(repoRoot, toolsDir, fallbackPackages);
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = toolsDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in prefixArgs)
            psi.ArgumentList.Add(a);
        foreach (var a in toolArgs)
            psi.ArgumentList.Add(a);
        psi.Environment["PYTHONUTF8"] = "1";

        using var process = Process.Start(psi);
        if (process is null)
            return (false, -1, null, "", "", false);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var stdout = (await stdoutTask).Trim();
            var stderr = (await stderrTask).Trim();
            var jsonLine = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .LastOrDefault(line => line.StartsWith('{') && line.EndsWith('}'));
            return (true, process.ExitCode, jsonLine, stdout, stderr, false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (true, -1, null, "", "", true);
        }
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
        if (UniteSandbox.IsEnabled)
        {
            Directory.CreateDirectory(UniteSandbox.RootDir);
            psi.Environment["UNITE_BRAINS_INDEX"] = UniteSandbox.BrainsIndexPath;
            psi.Environment["UNITE_BRAINS_CACHE"] = UniteSandbox.BrainsCacheDir;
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
