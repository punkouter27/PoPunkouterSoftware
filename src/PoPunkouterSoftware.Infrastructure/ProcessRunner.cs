using System.ComponentModel;
using System.Diagnostics;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>Structured outcome of a <see cref="ProcessRunner"/> invocation.</summary>
/// <param name="Started">False when <see cref="Process.Start(ProcessStartInfo)"/> returned null.</param>
/// <param name="ExitCode">Process exit code, or <c>-1</c> if not started / timed out (when not overridden by caller).</param>
/// <param name="Stdout">Captured standard output (empty for streaming runs or timeouts).</param>
/// <param name="Stderr">Captured standard error (empty for streaming runs or timeouts).</param>
/// <param name="TimedOut">True when the internal timeout elapsed before the process exited.</param>
public sealed record ProcessResult(bool Started, int ExitCode, string Stdout, string Stderr, bool TimedOut)
{
    public bool Succeeded => Started && !TimedOut && ExitCode == 0;
}

/// <summary>
/// Single safe subprocess helper: always passes arguments via <see cref="ProcessStartInfo.ArgumentList"/>,
/// drains stdout and stderr concurrently to avoid pipe deadlocks, applies a linked timeout token, and kills
/// the full process tree on timeout or cancellation.
/// </summary>
public static class ProcessRunner
{
    public static async Task<ProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> args,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string>? environment = null,
        bool closeStdin = false,
        IReadOnlyCollection<string>? removeEnvironment = null,
        CancellationToken ct = default)
    {
        var psi = BuildStartInfo(fileName, args, workingDirectory, environment, closeStdin, removeEnvironment);
        using var proc = Process.Start(psi);
        if (proc is null)
            return new ProcessResult(Started: false, ExitCode: -1, "", "", TimedOut: false);

        if (closeStdin)
            proc.StandardInput.Close();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout ?? TimeSpan.FromSeconds(60));

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(linked.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(linked.Token);

        try
        {
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            return new ProcessResult(Started: true, proc.ExitCode, stdout, stderr, TimedOut: false);
        }
        catch (OperationCanceledException)
        {
            KillTreeSafe(proc);
            await ObserveQuietlyAsync(stdoutTask).ConfigureAwait(false);
            await ObserveQuietlyAsync(stderrTask).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                throw;
            return new ProcessResult(Started: true, ExitCode: -1, "", "", TimedOut: true);
        }
    }

    public static async Task<ProcessResult> RunStreamingAsync(
        string fileName,
        IReadOnlyList<string> args,
        Action<string, bool> onLine,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string>? environment = null,
        IReadOnlyCollection<string>? removeEnvironment = null,
        CancellationToken ct = default)
    {
        var psi = BuildStartInfo(fileName, args, workingDirectory, environment, closeStdin: false, removeEnvironment);
        using var proc = Process.Start(psi);
        if (proc is null)
            return new ProcessResult(Started: false, ExitCode: -1, "", "", TimedOut: false);

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                onLine(e.Data, true);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                onLine(e.Data, false);
        };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout ?? TimeSpan.FromMinutes(10));

        try
        {
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            return new ProcessResult(Started: true, proc.ExitCode, "", "", TimedOut: false);
        }
        catch (OperationCanceledException)
        {
            KillTreeSafe(proc);
            if (ct.IsCancellationRequested)
                throw;
            return new ProcessResult(Started: true, ExitCode: 124, "", "", TimedOut: true);
        }
    }

    private static ProcessStartInfo BuildStartInfo(
        string fileName,
        IReadOnlyList<string> args,
        string? workingDirectory,
        IReadOnlyDictionary<string, string>? environment,
        bool closeStdin,
        IReadOnlyCollection<string>? removeEnvironment = null)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory ?? string.Empty,
            RedirectStandardInput = closeStdin,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        if (removeEnvironment is not null)
        {
            foreach (var name in removeEnvironment)
            {
                foreach (var existingKey in psi.Environment.Keys
                    .Where(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase))
                    .ToList())
                {
                    psi.Environment.Remove(existingKey);
                }
            }
        }
        if (environment is not null)
        {
            foreach (var (key, value) in environment)
                psi.Environment[key] = value;
        }
        return psi;
    }

    public static void KillTreeSafe(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Process already exited or cannot be killed in its current state.
        }
    }

    private static async Task ObserveQuietlyAsync(Task<string> task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
        {
            // Stream closed or cancelled during timeout teardown.
        }
    }
}
