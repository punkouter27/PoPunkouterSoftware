using System.Diagnostics;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// "Re-check every brain" (Step 5, owner 2026-12-05): runs <c>docs/unite/tools/recheck_brains.py run</c> in its own
/// PowerShell window on the PC, which grades every stored brain whose card was graded under older pass rules again (and
/// marks brains of removed models not portable). Progress is the tool's status JSON, read here. The command is fixed:
/// nothing from the request reaches it.
/// </summary>
public sealed class BrainRechecker(BehaviourLaptopTrainer laptop, LocalTrainingService local, TimeProvider clock,
    ILogger<BrainRechecker> logger)
{
    /// <summary>Where the tool writes its progress, relative to the repo (git-ignored).</summary>
    public const string StatusFile = "scripts/global/.local/recheck/status.json";

    /// <summary>A "running" status not updated this long is a closed window, so a new re-check may start.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(30);

    public const string Command =
        "uv run --script docs/unite/tools/recheck_brains.py run --status " + StatusFile;

    public bool IsAvailable => laptop.IsAvailable && local.RepoRoot is not null;

    public BrainRecheckDto Read()
    {
        string? text = null;
        if (IsAvailable && Path.Combine(local.RepoRoot!, StatusFile) is var path && File.Exists(path))
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                text = reader.ReadToEnd();
            }
            catch (IOException)
            {
                // being rewritten this instant: the next read gets it
            }
        }

        var dto = BrainRecheck.Parse(text, IsAvailable);
        if (dto.State == "running" && Path.Combine(local.RepoRoot ?? "", StatusFile) is var p && File.Exists(p)
            && clock.GetUtcNow() - new DateTimeOffset(File.GetLastWriteTimeUtc(p), TimeSpan.Zero) > StaleAfter)
            dto.State = "interrupted";
        return dto;
    }

    public TrainActionResponse Start()
    {
        if (!IsAvailable)
            return new TrainActionResponse { Ok = false, Mode = "recheck", Output = "Re-check runs on the PC (this app on localhost), where the brains are." };
        if (Read().State == "running")
            return new TrainActionResponse { Ok = false, Mode = "recheck", Output = "A re-check is already running: its window shows each brain as it goes." };

        try
        {
            var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(Command));
            var psi = new ProcessStartInfo { FileName = "powershell", WorkingDirectory = local.RepoRoot!, UseShellExecute = false, CreateNoWindow = false };
            foreach (var a in new[] { "-NoExit", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded })
                psi.ArgumentList.Add(a);
            using var process = Process.Start(psi) ?? throw new InvalidOperationException("PowerShell did not start.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not start the brain re-check");
            return new TrainActionResponse { Ok = false, Mode = "recheck", Output = $"Could not start PowerShell: {ex.Message}" };
        }

        logger.LogInformation("Brain re-check started");
        return new TrainActionResponse
        {
            Ok = true,
            Mode = "recheck",
            Output = "Re-check started in a new PowerShell window. It grades every brain that was graded under older rules " +
                     "(a few minutes each); this panel shows its progress.",
        };
    }
}
