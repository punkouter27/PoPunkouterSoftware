using System.Diagnostics;
using PoPunkouterSoftware.Infrastructure;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Runs a UNITE tool from <c>docs/unite/tools</c> with uv's Python 3.12 (<c>uv run --no-project --python 3.12 [--with …] python …</c>),
/// on the PC only: Mark Complete (<c>brains.py publish</c>, <c>run_report.py</c>) and Export to repo (<c>brains.py fetch</c>).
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

    /// <summary>Runs <c>uv</c> with <paramref name="uvArgs"/> then <paramref name="args"/>; (exit code 0, stdout + stderr).</summary>
    internal static async Task<(bool Ok, string Output)> RunAsync(string workingDirectory, IEnumerable<string> uvArgs, IEnumerable<string> args,
        ILogger logger, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("uv")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in uvArgs.Concat(args))
            psi.ArgumentList.Add(a);

        try
        {
            using var process = Process.Start(psi) ?? throw new InvalidOperationException("uv did not start");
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
