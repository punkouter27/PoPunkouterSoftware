using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Unified Adopt &amp; Export (Step 6):
/// 1. Checks if the brain's creature is already locked in the target repo's <c>contracts.lock.json</c>; when missing and
///    <c>adoptCreature</c> is enabled, runs <c>adopt_creature.py</c> to add the creature to the lock and generate its runtime.
/// 2. Copies the brain from the shared brain store with <c>brains.py fetch</c> (hash &amp; sidecar verified).
/// 3. Updates the target repo's brain index (e.g. PoBoxUnreal's <c>agents/registry.json</c>) when declared.
/// 4. Optionally runs the target repo's acceptance check (<c>accept_brain.ps1</c>) and appends its verdict.
/// </summary>
public sealed class BrainRepoExporter(BehaviourLaptopTrainer laptop, LocalTrainingService local, GlobalDataStore data,
    ILogger<BrainRepoExporter> logger)
{
    /// <summary>fetch runs verify_policy.py (sidecar check) with its own interpreter, so it needs that tool's pinned packages.</summary>
    private static readonly List<string> UvPython = UniteToolRunner.UvArgs("onnx==1.23.2", "numpy==2.5.5");

    /// <summary>True only on the PC (the app on localhost with the repo beside it).</summary>
    public bool IsAvailable => laptop.IsAvailable;

    /// <summary>The folder that holds this repo and its siblings (the same root LocalTrainingService uses), or null off the PC.</summary>
    public string? WorkspaceRoot => local.RepoRoot is { } root ? Directory.GetParent(root)?.FullName : null;

    /// <summary>All export targets (discovered from sibling <c>unite.app.json</c> manifests merged with built-in defaults).</summary>
    public IReadOnlyList<BrainExportTargets.Target> Targets => BrainExportTargets.Discover(WorkspaceRoot);

    /// <summary>
    /// The shared brain store index: the live <c>docs/unite/brains.json</c> when the repo is here (Mark Complete just
    /// changed it), else the crawl's snapshot.
    /// </summary>
    public IReadOnlyList<BrainStoreIndex.Entry> ReadIndex()
    {
        if (local.RepoRoot is { } root && Path.Combine(root, "docs", "unite", "brains.json") is var path && File.Exists(path))
        {
            try
            {
                return BrainStoreIndex.Parse(File.ReadAllText(path));
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                logger.LogWarning(ex, "Could not read {Path}; using the crawl snapshot", path);
            }
        }

        return [.. data.LoadBrains().Brains.Select(b => new BrainStoreIndex.Entry(b.Name, b.Status, b.PolicySha256, b.App, b.Creature))];
    }

    /// <summary>Runs Adopt (if needed) + <c>brains.py fetch</c> + UE5 preset bundle + registry upsert + optional acceptance test.</summary>
    public async Task<TrainActionResponse> ExportAsync(BrainStoreIndex.Entry brain, BrainExportTargets.Target target,
        bool adoptCreature = true, bool runAccept = false, bool includeUe5Presets = true, CancellationToken ct = default)
    {
        if (!IsAvailable || local.RepoRoot is not { } root || WorkspaceRoot is not { } workspace)
            return Fail(NotOnPc);

        var targets = Targets;
        var repoDir = Path.Combine(workspace, target.Repo);
        if (!Directory.Exists(repoDir))
            return Fail($"{target.Repo} is not beside PoPunkouterSoftware in {workspace}: clone it there first.");
        if (BrainExportTargets.ResolveFolder(workspace, target.Repo, targets) is not { } folder)
            return Fail($"{target.Repo} is not a target for Export to repo.");

        var tools = Path.Combine(root, "docs", "unite", "tools");
        var log = new StringBuilder();
        var inv = CultureInfo.InvariantCulture;

        // 1. Adopt creature contract into target repo if missing (so custom rigged FBX brains are never refused on load).
        if (adoptCreature && !string.IsNullOrWhiteSpace(brain.Creature) && !IsCreatureLocked(repoDir, brain.Creature))
        {
            var lang = target.RuntimeLang is { Length: > 0 } l ? l : "py";
            var outDir = target.OutDir is { Length: > 0 } o ? o : "unite";
            string[] adoptArgs = ["adopt_creature.py", brain.Creature, "--repo", repoDir, "--lang", lang, "--out-dir", outDir];
            var (adoptOk, adoptOut) = await UniteToolRunner.RunAsync(tools, UvPython, adoptArgs, logger, ct);
            log.AppendLine(inv, $"[Adopt {brain.Creature} -> {target.Repo}] {(adoptOk ? "OK" : "FAILED")}");
            log.AppendLine(adoptOut.Trim());
            log.AppendLine();
            if (!adoptOk)
            {
                return new TrainActionResponse
                {
                    Ok = false,
                    Mode = "export-to-repo",
                    Output = log.AppendLine(inv, $"Stopped before fetching brain: could not adopt creature '{brain.Creature}' into {target.Repo}.").ToString(),
                };
            }
            if (target.Repo.EndsWith("Unreal", StringComparison.Ordinal))
            {
                log.AppendLine(inv, $"Hint: to import {brain.Creature}'s skin.glb as SK_{brain.Creature}_Proxy in UE5 Editor, run:");
                log.AppendLine(inv, $"  UnrealEditor-Cmd <project>.uproject -ExecutePythonScript=\"PoPunkouterSoftware/docs/unite/tools/ue_import_skin.py --creature {brain.Creature}\"");
                log.AppendLine();
            }
        }
        else if (!string.IsNullOrWhiteSpace(brain.Creature))
        {
            log.AppendLine(inv, $"[Contract] '{brain.Creature}' is already locked in {target.Repo}/contracts.lock.json.");
        }

        // 2. Fetch brain + verify hash and sidecar.
        string[] args = ["brains.py", "fetch", brain.Name, "--out", folder];
        var command = $"uv {string.Join(' ', UvPython)} {string.Join(' ', args)}";
        var (ok, output) = await UniteToolRunner.RunAsync(tools, UvPython, args, logger, ct);
        logger.LogInformation("Export to repo {Brain} -> {Repo}: {Ok}", brain.Name, target.Repo, ok);

        var where = $"{target.Repo}/{target.Folder}/{brain.Name}/";
        log.AppendLine(inv, $"In {tools}:");
        log.AppendLine(command);
        log.AppendLine();
        log.AppendLine(output.Trim());
        log.AppendLine();
        if (!ok)
        {
            log.AppendLine("Not exported. brains.py fetch needs the Azure CLI signed in with Storage Blob Data Reader on stpobrains (az login).");
            return new TrainActionResponse { Ok = false, Mode = "export-to-repo", Output = log.ToString() };
        }

        var brainDir = Path.Combine(folder, brain.Name);
        log.AppendLine(inv, $"Copied into {where} (hash and sidecar checked). {ListInIndex(brain, target, workspace, brainDir, targets)}");

        // 2b. Optional UE5 Lumen Lite / MegaLights, MetaSounds Grain Player, and PCG arena presets for Unreal targets.
        if (includeUe5Presets && target.Repo.EndsWith("Unreal", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(brain.Creature))
        {
            var arena = target.Repo.Contains("Race", StringComparison.OrdinalIgnoreCase) ? "track" : "court";
            string[] ueArgs = ["unite_ue_export.py", "--creature", brain.Creature, "--out", brainDir, "--arena", arena];
            var (ueOk, ueOut) = await UniteToolRunner.RunAsync(tools, UvPython, ueArgs, logger, ct);
            log.AppendLine();
            log.AppendLine(inv, $"[UE5 Presets: Lumen Lite / MegaLights / MetaSounds / PCG ({arena})] {(ueOk ? "OK" : "SKIPPED")}");
            if (!string.IsNullOrWhiteSpace(ueOut))
                log.AppendLine(ueOut.Trim());
        }

        // 3. Optional in-app acceptance check (e.g. Scripts/accept_brain.ps1).
        if (runAccept && BrainExportTargets.ResolveAcceptScript(workspace, target.Repo, targets) is { } acceptScript && File.Exists(acceptScript))
        {
            var onnx = Directory.EnumerateFiles(brainDir, "*.onnx").Order(StringComparer.Ordinal).FirstOrDefault();
            if (onnx is not null)
            {
                var (acceptOk, acceptOut) = await RunAcceptScriptAsync(repoDir, acceptScript, onnx, ct);
                log.AppendLine();
                log.AppendLine(inv, $"[Accept {target.Repo}] {(acceptOk ? "ACCEPTED" : "REFUSED / FAILED")}");
                log.AppendLine(acceptOut.Trim());
                ok = acceptOk;
            }
        }

        return new TrainActionResponse
        {
            Ok = ok,
            Mode = "export-to-repo",
            Output = log.ToString().TrimEnd(),
        };
    }

    private static bool IsCreatureLocked(string repoDir, string creature)
    {
        var lockPath = Path.Combine(repoDir, "contracts.lock.json");
        if (!File.Exists(lockPath))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(lockPath));
            if (doc.RootElement.TryGetProperty("creatures", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                return list.EnumerateArray().Any(e =>
                    e.ValueKind == JsonValueKind.Object
                    && e.TryGetProperty("id", out var id)
                    && string.Equals(id.GetString(), creature, StringComparison.Ordinal));
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            // Treat unreadable lock as not locked so adopt_creature reports cleanly.
        }
        return false;
    }

    private static async Task<(bool Ok, string Output)> RunAcceptScriptAsync(string repoDir, string scriptPath, string onnxPath, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("powershell")
        {
            WorkingDirectory = repoDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add("-Brain");
        psi.ArgumentList.Add(onnxPath);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("powershell did not start.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(6));
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(timeout.Token);
        await proc.WaitForExitAsync(timeout.Token);
        var text = (await stdoutTask) + "\n" + (await stderrTask);
        return (proc.ExitCode == 0, text.Trim());
    }

    /// <summary>Adds or updates the brain's entry in the target's own brain index; the sentence says what happened.</summary>
    private string ListInIndex(BrainStoreIndex.Entry brain, BrainExportTargets.Target target, string workspace, string brainFolder,
        IReadOnlyList<BrainExportTargets.Target> targets)
    {
        if (target.Index is not { } index)
            return $"Copy only: {target.NoIndex ?? $"{target.Repo} has no brain index"}; wire the brain in there if it needs it.";
        var display = $"{target.Repo}/{index}";
        if (BrainExportTargets.ResolveIndex(workspace, target.Repo, targets) is not { } path || !File.Exists(path))
            return $"Copy only: {display} does not exist, so no entry was written.";

        try
        {
            var onnx = Directory.EnumerateFiles(brainFolder, "*.onnx").Order(StringComparer.Ordinal).FirstOrDefault();
            if (onnx is null)
                return $"{display} not changed: no .onnx in {brainFolder}.";
            var sidecarPath = Path.ChangeExtension(onnx, ".json");
            var sidecar = File.Exists(sidecarPath) ? JsonNode.Parse(File.ReadAllText(sidecarPath)) as JsonObject : null;
            var relative = Path.GetRelativePath(Path.Combine(workspace, target.Repo), onnx).Replace('\\', '/');
            var result = BrainRegistry.Upsert(File.ReadAllText(path), new BrainRegistry.Brain(
                brain.Name, brain.App.Length > 0 ? brain.App : "UNITE", brain.Status, brain.PolicySha256, relative, sidecar));
            if (result.Problem is { } problem)
                return $"{display} not changed: {problem}.";
            if (result.Json is { } json)
                File.WriteAllText(path, json);
            logger.LogInformation("Export to repo {Brain}: {Index} {Outcome}", brain.Name, display, result.Outcome);
            return $"Listed in {display} ({result.Outcome}).";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(ex, "Could not update {Index}", path);
            return $"{display} not changed: {ex.Message}";
        }
    }

    public const string NotOnPc = "Export to repo runs on the PC (this app on localhost): it writes into the repos beside this one.";

    private static TrainActionResponse Fail(string output) => new() { Ok = false, Mode = "export-to-repo", Output = output };
}
