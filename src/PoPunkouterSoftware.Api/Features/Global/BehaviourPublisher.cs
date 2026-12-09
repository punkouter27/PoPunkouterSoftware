using System.Text;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// The PC half of Mark Complete (U10/U11 in docs/architecture.md, UNITE contract): puts the approved brain in the shared brain store with
/// <c>brains.py publish</c> and writes its plain-language run report with <c>run_report.py</c>. Both are the UNITE tools,
/// run on the PC because publishing updates the git-tracked <c>docs/unite/brains.json</c> (committed from here) and
/// needs the owner's <c>az</c> sign-in on <c>stpobrains</c>.
/// </summary>
/// <remarks>
/// A cloud result's files are first copied from the bucket into <c>docs/unite/cloud_runs/&lt;run&gt;/</c> (git-ignored),
/// where the tools expect them. The .onnx is re-hashed before anything is published.
/// </remarks>
public sealed class BehaviourPublisher(BehaviourLaptopTrainer laptop, LocalTrainingService local, GcpTrainingService cloud,
    PlaygroundStore playground, ILogger<BehaviourPublisher> logger)
{
    private static readonly List<string> UvPython = UniteToolRunner.UvArgs();
    private static readonly string[] RunFiles = ["policy.onnx", "policy.json", "policy.training.json", "train_log.csv", "eval.json", "latest.pt"];

    /// <summary>True only on the PC (the app on localhost with the repo beside it).</summary>
    public bool IsAvailable => laptop.IsAvailable;

    public sealed record Result(bool Ok, string Output, string? ReportPath);

    public async Task<Result> PublishAsync(UniteBehaviourRecord behaviour, BehaviourCandidateDto candidate, int version,
        BehaviourVersionDto? previous, CancellationToken ct)
    {
        if (!IsAvailable || local.RepoRoot is not { } root)
            return new Result(false, "Mark Complete runs on the PC (this app on localhost): it publishes to the shared brain store and brains.json is committed from there.", null);

        var log = new StringBuilder();
        var folder = await MaterialiseAsync(root, candidate, log, ct);
        if (folder is null)
            return new Result(false, log.ToString(), null);

        var onnx = Path.Combine(folder, "policy.onnx");
        if (!UniteBrainStore.HashMatches(await File.ReadAllBytesAsync(onnx, ct), candidate.PolicySha256))
            return new Result(false, log.AppendLine("REFUSED: the brain file does not match the result's hash.").ToString(), null);

        var tools = UnitePaths.ToolsDir(root);
        var name = BehaviourVersioning.BrainName(behaviour.Id, version);
        var publishArgs = new List<string>
        {
            "brains.py", "publish", onnx, "--app", "UNITE", "--name", name,
            "--note", $"{behaviour.Title} v{version} (behaviour {behaviour.Id}, run {candidate.RunId})",
        };
        if (File.Exists(Path.Combine(folder, "latest.pt")))
            publishArgs.AddRange(["--checkpoint", Path.Combine(folder, "latest.pt")]);
        if (previous is not null)
            publishArgs.AddRange(["--parent", previous.PolicySha256]);
        if (UniteSandbox.IsLocalOnlyStore)
            publishArgs.Add("--local-only");

        var (published, publishOut) = await RunPythonAsync(tools, publishArgs, ct);
        log.AppendLine(publishOut.Trim());
        if (!published)
            return new Result(false, log.AppendLine("Not Complete: the shared brain store refused or could not be reached (az signed in, Contributor on stpobrains?).").ToString(), null);

        var reportArgs = new List<string> { "run_report.py", Path.Combine(folder, "policy.training.json") };
        if (UniteSandbox.IsEnabled)
        {
            var sandboxReports = Path.Combine(UniteSandbox.RootDir, "run_reports");
            Directory.CreateDirectory(sandboxReports);
            reportArgs.AddRange(["--out", Path.Combine(sandboxReports, $"{name}.html")]);
        }
        var before = previous is null ? null : PreviousCard(root, previous);
        if (before is not null)
            reportArgs.AddRange(["--before", before]);
        var (reported, reportOut) = await RunPythonAsync(tools, reportArgs, ct);
        log.AppendLine(reportOut.Trim());
        if (!reported)
            return new Result(false, log.AppendLine("Not Complete: the brain is in the store, but the run report (R45) failed.").ToString(), null);

        var report = reportOut.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.EndsWith(".html", StringComparison.OrdinalIgnoreCase));

        if (!UniteSandbox.IsEnabled)
        {
            // Refresh the brains snapshot (App_Data/global/brains.json) now, not at the next crawl: Step 2 reads each
            // behaviour's "Brain:" badge from it, and said "none in the store yet" for a brain just published (2026-12-05).
            // Best effort: the brain is published either way.
            var (refreshed, refreshOut) = await RunPythonAsync(Path.Combine(root, "scripts", "global"),
                ["-X", "utf8", "build_global_data.py", "--only", "brains"], ct);
            log.AppendLine(refreshed
                ? "Brain list refreshed: Step 2 shows the new brain."
                : $"note: the brain list could not be refreshed ({refreshOut.Trim().Split('\n').LastOrDefault()?.Trim()}); it updates at the next crawl, or run: python scripts/global/build_global_data.py --only brains");

            log.AppendLine("docs/unite/brains.json changed: commit it from the PC (git sync) so the site and other apps see the brain.");

            var copiedToPlayground = await playground.CopyPublishedBrainAsync(
                name, behaviour.Creature, behaviour.Skill, candidate.PolicySha256, folder, ct);
            if (copiedToPlayground)
                log.AppendLine("Copied finished model & brain into THE PLAYGROUND standalone store.");
        }
        else
        {
            log.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"Sandbox brain index updated at {UniteSandbox.BrainsIndexPath} (no Azure upload).");
        }
        return new Result(true, log.ToString(), report is null ? null : Path.GetFileName(report));
    }

    /// <summary>The run's files on this PC: the laptop run folder, or copied from the bucket for a cloud run.</summary>
    private async Task<string?> MaterialiseAsync(string root, BehaviourCandidateDto c, StringBuilder log, CancellationToken ct)
    {
        if (c.Target == TrainingTargets.Laptop)
            return laptop.RunFolder(c.RunId);

        var folder = Path.Combine(root, BehaviourTrainingPlan.CloudRunsDir, c.RunId);
        Directory.CreateDirectory(folder);
        foreach (var file in RunFiles)
        {
            var target = Path.Combine(folder, file);
            if (File.Exists(target))
                continue;
            if (await cloud.ReadRunBytesAsync(c.RunId, file, ct) is { } bytes)
                await File.WriteAllBytesAsync(target, bytes, ct);
            else if (file is "policy.onnx" or "policy.json" or "policy.training.json")
            {
                log.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"Could not copy {file} of {c.RunId} from the bucket.");
                return null;
            }
        }

        log.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"Copied {c.RunId} from the bucket into {BehaviourTrainingPlan.CloudRunsDir}/{c.RunId}/.");
        return folder;
    }

    /// <summary>The previous version's card for the report's before/after, when its run is on this PC.</summary>
    private string? PreviousCard(string root, BehaviourVersionDto previous)
    {
        var folder = previous.Target == TrainingTargets.Laptop
            ? laptop.RunFolder(previous.RunId)
            : Path.Combine(root, BehaviourTrainingPlan.CloudRunsDir, previous.RunId);
        var card = Path.Combine(folder, "policy.training.json");
        return File.Exists(card) ? card : null;
    }

    /// <summary>Runs a stdlib-only UNITE tool with uv's Python 3.12; (exit code 0, stdout + stderr).</summary>
    private Task<(bool Ok, string Output)> RunPythonAsync(string workingDirectory, IEnumerable<string> args, CancellationToken ct) =>
        UniteToolRunner.RunAsync(workingDirectory, UvPython, args, logger, ct);
}
