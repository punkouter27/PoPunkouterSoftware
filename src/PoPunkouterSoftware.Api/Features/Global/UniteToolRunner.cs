using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Single source of truth for pinned UNITE Python packages and subprocess execution on the PC.
/// Prefers the pre-installed <c>scripts/global/.local/envs/robottrain</c> (or <c>unite/tools/.venv</c>)
/// Python when present, falling back to <c>uv run --no-project --python 3.12 [--with …] python …</c>.
/// </summary>
internal static class UniteToolRunner
{
    internal const string Mujoco = "mujoco==4.2.0";
    internal const string Numpy = "numpy==2.5.5";
    internal const string Onnx = "onnx==1.23.2";
    internal const string Torch = "torch==2.14.1";

    internal static readonly string[] VerifyPackages = [Onnx, Numpy];
    internal static readonly string[] MujocoPackages = [Mujoco, Numpy];
    internal static readonly string[] SkillSmokePackages = [Mujoco, Numpy, Torch];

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

    /// <summary>Resolves <c>robottrain</c>, <c>unite/tools/.venv</c>, or <c>uv run</c> with <paramref name="fallbackPackages"/>.</summary>
    internal static (string Exe, List<string> PrefixArgs) ResolvePython(string repoRoot, string toolsDir, params string[] fallbackPackages)
    {
        var candidates = new[]
        {
            Path.Combine(repoRoot, "scripts", "global", ".local", "envs", "robottrain", "Scripts", "python.exe"),
            Path.Combine(repoRoot, "scripts", "global", ".local", "envs", "robottrain", "bin", "python"),
            Path.Combine(toolsDir, ".venv", "Scripts", "python.exe"),
            Path.Combine(toolsDir, ".venv", "bin", "python"),
        };
        var uvArgs = UvArgs(fallbackPackages);
        foreach (var c in candidates)
        {
            if (File.Exists(c) && HasMujoco(c) && HasRequiredPackages(c, uvArgs))
                return (c, []);
        }

        return ("uv", uvArgs);
    }

    /// <summary>Runs a short Python tool that prints a final JSON line on stdout (45 s timeout).</summary>
    internal static async Task<(bool Started, int ExitCode, string? JsonLine, string Stdout, string Stderr, bool TimedOut)> RunJsonLineAsync(
        string repoRoot, string toolsDir, IReadOnlyList<string> toolArgs, string[] fallbackPackages, CancellationToken ct, int timeoutSeconds = 45)
    {
        var (exe, prefixArgs) = ResolvePython(repoRoot, toolsDir, fallbackPackages);
        var args = new List<string>(prefixArgs.Count + toolArgs.Count);
        args.AddRange(prefixArgs);
        args.AddRange(toolArgs);
        var env = new Dictionary<string, string> { ["PYTHONUTF8"] = "1" };

        var result = await ProcessRunner.RunAsync(
            exe,
            args,
            workingDirectory: toolsDir,
            timeout: TimeSpan.FromSeconds(timeoutSeconds),
            environment: env,
            ct: ct);
        if (!result.Started)
            return (false, -1, null, "", "", false);
        if (result.TimedOut)
            return (true, -1, null, "", "", true);

        var stdout = result.Stdout.Trim();
        var stderr = result.Stderr.Trim();
        var jsonLine = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(line => line.StartsWith('{') && line.EndsWith('}'));
        return (true, result.ExitCode, jsonLine, stdout, stderr, false);
    }

    /// <summary>Maps a pip package spec (e.g. <c>pillow==13.0.0</c>) to its importable site-packages folder name.</summary>
    internal static string PackageModuleDir(string spec)
    {
        var end = spec.IndexOfAny(['=', '<', '>', '!', '~', ';', '[']);
        var name = (end >= 0 ? spec[..end] : spec).Trim().ToLowerInvariant();
        return name switch
        {
            "pillow" => "PIL",
            "pyyaml" => "yaml",
            _ => name.Replace('-', '_'),
        };
    }

    /// <summary>True when the venv containing <paramref name="venvPython"/> has every <c>--with</c> package in <paramref name="uvArgs"/>.</summary>
    internal static bool HasRequiredPackages(string venvPython, IEnumerable<string> uvArgs)
    {
        var bin = Path.GetDirectoryName(venvPython);
        if (bin is null || Path.GetDirectoryName(bin) is not { } venv)
            return false;

        var required = new List<string>();
        var takeNext = false;
        foreach (var arg in uvArgs)
        {
            if (takeNext)
            {
                required.Add(PackageModuleDir(arg));
                takeNext = false;
            }
            else if (string.Equals(arg, "--with", StringComparison.Ordinal))
            {
                takeNext = true;
            }
        }

        if (required.Count == 0)
            return true;

        var sitePackagesDirs = new List<string>();
        var winSite = Path.Combine(venv, "Lib", "site-packages");
        if (Directory.Exists(winSite))
            sitePackagesDirs.Add(winSite);
        var unixLib = Path.Combine(venv, "lib");
        if (Directory.Exists(unixLib))
        {
            foreach (var py in Directory.EnumerateDirectories(unixLib, "python*"))
            {
                var sp = Path.Combine(py, "site-packages");
                if (Directory.Exists(sp))
                    sitePackagesDirs.Add(sp);
            }
        }

        return required.All(mod => sitePackagesDirs.Any(sp => Directory.Exists(Path.Combine(sp, mod))));
    }

    /// <summary>Runs the tool via local <c>robottrain</c> Python when available, else <c>uv</c>; returns (exit code 0, stdout + stderr).</summary>
    internal static async Task<(bool Ok, string Output)> RunAsync(string workingDirectory, IEnumerable<string> uvArgs, IEnumerable<string> args,
        ILogger logger, CancellationToken ct)
    {
        var uvArgList = uvArgs as IReadOnlyCollection<string> ?? uvArgs.ToList();
        var localPy = FindLocalRobottrainPython(workingDirectory);
        var useLocal = localPy is not null && HasRequiredPackages(localPy, uvArgList);
        var env = new Dictionary<string, string>();
        if (UniteSandbox.IsEnabled)
        {
            Directory.CreateDirectory(UniteSandbox.RootDir);
            env["UNITE_BRAINS_INDEX"] = UniteSandbox.BrainsIndexPath;
            env["UNITE_BRAINS_CACHE"] = UniteSandbox.BrainsCacheDir;
            env["UNITE_LOCAL_STORE"] = "1";
        }
        var argList = useLocal
            ? new List<string> { "-u" }.Concat(args).ToList()
            : uvArgList.Concat(args).ToList();

        try
        {
            var result = await ProcessRunner.RunAsync(
                useLocal ? localPy! : "uv",
                argList,
                workingDirectory: workingDirectory,
                timeout: TimeSpan.FromMinutes(10),
                environment: env.Count > 0 ? env : null,
                ct: ct);
            if (!result.Started)
                throw new InvalidOperationException($"{localPy ?? "uv"} did not start");
            if (result.TimedOut)
                return (false, "UNITE tool timed out after 10 minutes.");
            return (result.ExitCode == 0, result.Stdout + result.Stderr);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "UNITE tool failed to run in {Dir}", workingDirectory);
            return (false, $"Could not run the UNITE tool: {ex.Message}");
        }
    }
}
