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
    IConfiguration config, ILogger<BrainRepoExporter> logger)
{
    private string GitHubOwner => config["AppScan:Owner"] is { Length: > 0 } owner ? owner : "punkouter27";
    /// <summary>fetch runs verify_policy.py (sidecar check) with its own interpreter, so it needs that tool's pinned packages.</summary>
    private static readonly List<string> UvPython = UniteToolRunner.UvArgs(UniteToolRunner.VerifyPackages);

    /// <summary>True only on the PC (the app on localhost with the repo beside it).</summary>
    public bool IsAvailable => laptop.IsAvailable;

    /// <summary>The folder that holds this repo and its siblings (the same root LocalTrainingService uses), or null off the PC.</summary>
    public string? WorkspaceRoot => local.RepoRoot is { } root ? Directory.GetParent(root)?.FullName : null;

    /// <summary>All export targets (discovered from sibling <c>unite.app.json</c> manifests merged with built-in defaults).</summary>
    public IReadOnlyList<BrainExportTargets.Target> Targets => BrainExportTargets.Discover(WorkspaceRoot);

    /// <summary>
    /// The shared brain store index: the live <c>unite/brains.json</c> when the repo is here (Mark Complete just
    /// changed it), else the crawl's snapshot.
    /// </summary>
    public IReadOnlyList<BrainStoreIndex.Entry> ReadIndex()
    {
        var indexPath = UniteSandbox.IsEnabled
            ? UniteSandbox.BrainsIndexPath
            : local.RepoRoot is { } root ? Path.Combine(UnitePaths.UniteDir(root), "brains.json") : null;
        if (indexPath is not null && File.Exists(indexPath))
        {
            try
            {
                // Plus the brains marked Complete on the Azure site, until the PC copies them into this file.
                var entries = BrainStoreIndex.Parse(File.ReadAllText(indexPath));
                var known = entries.Select(e => e.PolicySha256).ToHashSet(StringComparer.Ordinal);
                var cloud = data.CloudBrains?.Current.Brains.Where(b => !known.Contains(b.PolicySha256))
                    .Select(b => new BrainStoreIndex.Entry(b.Name, b.Status, b.PolicySha256, b.App, b.Creature)) ?? [];
                return [.. entries, .. cloud];
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                logger.LogWarning(ex, "Could not read {Path}; using the crawl snapshot", indexPath);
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
        if (!BrainExportTargets.IsUniteApp(target.Repo, repoDir))
            return Fail($"{target.Repo} is not a UNITE app: only the Unreal apps (with a .uproject) and PoRobotTrain receive brains (RULES.md R52).");
        if (BrainExportTargets.ResolveFolder(workspace, target.Repo, targets) is not { } folder)
            return Fail($"{target.Repo} is not an app Copy to apps can write to.");

        var log = new StringBuilder();
        var ok = await ExportOneIntoRepoAsync(brain, target, root, workspace, repoDir, folder, targets, adoptCreature, runAccept, includeUe5Presets, log, ct);
        return new TrainActionResponse
        {
            Ok = ok,
            Mode = "export-to-repo",
            Output = log.ToString().TrimEnd(),
        };
    }

    /// <summary>
    /// Clones a registered Unreal app repo from GitHub into a clean temp folder, copies the model and every brain in the
    /// pack (contract adoption, hash-checked brains, model files, UE5 presets, optional acceptance), commits, and pushes
    /// directly to GitHub.
    /// </summary>
    public async Task<TrainActionResponse> CopyPackToGitHubAsync(string modelId, IReadOnlyList<BrainStoreIndex.Entry> brains,
        BrainExportTargets.Target target, bool runAccept = false, bool includeUe5Presets = true, CancellationToken ct = default)
    {
        if (!IsAvailable || local.RepoRoot is not { } root)
            return Fail(NotOnPc);
        if (!target.Repo.EndsWith("Unreal", StringComparison.Ordinal)
            && !string.Equals(target.Repo, "PoRobotTrain", StringComparison.Ordinal))
            return Fail($"{target.Repo} is not a registered UNITE app repo.");
        if (brains.Count == 0)
            return Fail($"No brains selected to copy for '{modelId}'.");

        var owner = GitHubOwner;
        var slug = $"{owner}/{target.Repo}";
        var remoteUrl = $"https://github.com/{slug}.git";
        var tempRoot = Path.Combine(Path.GetTempPath(), $"unite-pack-{target.Repo}-{Guid.NewGuid():N}");
        var repoDir = Path.Combine(tempRoot, target.Repo);
        var log = new StringBuilder();
        var inv = CultureInfo.InvariantCulture;

        try
        {
            Directory.CreateDirectory(tempRoot);
            var (cloned, cloneOut) = await CloneFromGitHubAsync(slug, remoteUrl, tempRoot, repoDir, ct);
            log.AppendLine(inv, $"[Clone {slug}] {(cloned ? "OK" : "FAILED")}");
            if (!string.IsNullOrWhiteSpace(cloneOut))
                log.AppendLine(cloneOut.Trim());
            log.AppendLine();
            if (!cloned)
                return Fail(log.AppendLine(inv, $"Could not clone {remoteUrl}. Make sure GitHub CLI (gh auth login) or git credentials have push access to {slug}.").ToString().TrimEnd());

            if (!BrainExportTargets.IsUniteApp(target.Repo, repoDir))
                return Fail(log.AppendLine(inv, $"{slug} is not a UNITE app: only Unreal apps (with a .uproject) and PoRobotTrain receive brains (RULES.md R52).").ToString().TrimEnd());

            // Honor unite.app.json from the cloned repo when present.
            var discovered = BrainExportTargets.Discover(tempRoot);
            var effectiveTarget = BrainExportTargets.Find(target.Repo, discovered) ?? target;
            if (BrainExportTargets.ResolveFolder(tempRoot, effectiveTarget.Repo, discovered) is not { } folder)
                return Fail(log.AppendLine(inv, $"Could not resolve UNITE brains folder inside {slug}.").ToString().TrimEnd());

            foreach (var brain in brains)
            {
                log.AppendLine(inv, $"=== {brain.Name} -> {slug} ===");
                var ok = await ExportOneIntoRepoAsync(brain, effectiveTarget, root, tempRoot, repoDir, folder, discovered,
                    adoptCreature: true, runAccept: runAccept, includeUe5Presets: includeUe5Presets, log, ct);
                log.AppendLine();
                if (!ok)
                    return Fail(log.AppendLine(inv, $"Stopped before pushing to {slug}: exporting '{brain.Name}' failed.").ToString().TrimEnd());
            }

            var (statusOk, statusOut) = await RunProcessAsync("git", repoDir, ["status", "--porcelain"], TimeSpan.FromMinutes(1), ct);
            if (!statusOk)
                return Fail(log.AppendLine(inv, $"git status failed: {statusOut}").ToString().TrimEnd());

            if (string.IsNullOrWhiteSpace(statusOut))
            {
                log.AppendLine(inv, $"[GitHub {slug}] Already up to date (no file changes to push).");
                return new TrainActionResponse { Ok = true, Mode = "copy-pack-github", Output = log.ToString().TrimEnd() };
            }

            var (addOk, addOut) = await RunProcessAsync("git", repoDir, ["add", "-A"], TimeSpan.FromMinutes(1), ct);
            if (!addOk)
                return Fail(log.AppendLine(inv, $"git add failed: {addOut}").ToString().TrimEnd());

            var commitMsg = $"UNITE: copy {modelId} pack ({brains.Count} {(brains.Count == 1 ? "brain" : "brains")})";
            var (commitOk, commitOut) = await RunProcessAsync("git", repoDir, ["commit", "-m", commitMsg], TimeSpan.FromMinutes(1), ct);
            log.AppendLine(inv, $"[Commit] {(commitOk ? "OK" : "FAILED")}");
            if (!string.IsNullOrWhiteSpace(commitOut))
                log.AppendLine(commitOut.Trim());
            if (!commitOk)
                return Fail(log.ToString().TrimEnd());

            var (pushOk, pushOut) = await RunProcessAsync("git", repoDir, ["push", "origin", "HEAD"], TimeSpan.FromMinutes(3), ct);
            log.AppendLine();
            log.AppendLine(inv, $"[Push -> {remoteUrl}] {(pushOk ? "OK" : "FAILED")}");
            if (!string.IsNullOrWhiteSpace(pushOut))
                log.AppendLine(pushOut.Trim());
            if (!pushOk)
                return Fail(log.ToString().TrimEnd());

            var (shaOk, shaOut) = await RunProcessAsync("git", repoDir, ["rev-parse", "--short", "HEAD"], TimeSpan.FromSeconds(15), ct);
            var sha = shaOk ? shaOut.Trim() : "";
            log.AppendLine();
            log.AppendLine(inv, $"Pushed {modelId} pack ({brains.Count} {(brains.Count == 1 ? "brain" : "brains")}) to https://github.com/{slug}{(sha.Length > 0 ? $" (commit {sha})" : "")}.");
            return new TrainActionResponse { Ok = true, Mode = "copy-pack-github", Output = log.ToString().TrimEnd() };
        }
        finally
        {
            DeleteTempDirectory(tempRoot);
        }
    }

    private async Task<bool> ExportOneIntoRepoAsync(BrainStoreIndex.Entry brain, BrainExportTargets.Target target,
        string root, string workspace, string repoDir, string folder, IReadOnlyList<BrainExportTargets.Target> targets,
        bool adoptCreature, bool runAccept, bool includeUe5Presets, StringBuilder log, CancellationToken ct)
    {
        var tools = UnitePaths.ToolsDir(root);
        var inv = CultureInfo.InvariantCulture;

        // 0. The model this brain was trained on must be in creatures/<id>/ for step 2a to deploy it, so when that folder is
        //    gone (Delete model on Step 1, a fresh clone) put it back from the snapshot stored with the brain (2026-12-08).
        if (!string.IsNullOrWhiteSpace(brain.Creature)
            && !Directory.Exists(Path.Combine(UnitePaths.UniteDir(root), "creatures", brain.Creature)))
        {
            var (restored, restoreOut) = await UniteToolRunner.RunAsync(tools, UvPython, ["brains.py", "restore-model", brain.Name], logger, ct);
            log.AppendLine(inv, $"[Model {brain.Creature}: restored from the brain store] {(restored ? "OK" : "FAILED")}");
            log.AppendLine(restoreOut.Trim());
            log.AppendLine();
            if (!restored)
            {
                log.AppendLine(inv, $"Stopped: {brain.Creature}'s model is not in creatures/ and could not be restored from the store.");
                return false;
            }
        }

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
                log.AppendLine(inv, $"Stopped before fetching brain: could not adopt creature '{brain.Creature}' into {target.Repo}.");
                return false;
            }
            // a creature with no skin.glb has nothing to import
            if (target.Repo.EndsWith("Unreal", StringComparison.Ordinal)
                && File.Exists(Path.Combine(tools, "..", "creatures", brain.Creature, "skin.glb")))
            {
                log.AppendLine(inv, $"Hint: to import {brain.Creature}'s skin.glb as SK_{brain.Creature}_Proxy in UE5 Editor, run:");
                log.AppendLine(inv, $"  UnrealEditor-Cmd <project>.uproject -ExecutePythonScript=\"PoPunkouterSoftware/unite/tools/ue_import_skin.py --creature {brain.Creature}\"");
                log.AppendLine();
            }
        }
        else if (!string.IsNullOrWhiteSpace(brain.Creature))
        {
            // Not adopting is not the same as locked: the app refuses a brain whose creature its lock does not list.
            var contractNote = IsCreatureLocked(repoDir, brain.Creature)
                ? $"[Contract] '{brain.Creature}' is already locked in {target.Repo}/contracts.lock.json."
                : $"[Contract] WARNING: '{brain.Creature}' is NOT in {target.Repo}/contracts.lock.json and was not adopted, so the app has no runtime for this brain's model. Tick 'Auto-adopt model contract if missing' and export again.";
            log.AppendLine(contractNote);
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
            return false;
        }

        var brainDir = Path.Combine(folder, brain.Name);
        log.AppendLine(inv, $"Copied into {where} (hash and sidecar checked). {ListInIndex(brain, target, workspace, brainDir, targets)}");

        // 2a. Physically deploy the model with it (R26/R27, owner 2026-12-08): the app runs from its own committed copy in
        //     unite/models/<id>/ (+ unite/data/), so later changes here never reach it until it is exported again.
        if (!string.IsNullOrWhiteSpace(brain.Creature))
        {
            string[] deployArgs = ["brains.py", "deploy-model", brain.Creature, "--repo", repoDir];
            var (deployOk, deployOut) = await UniteToolRunner.RunAsync(tools, UvPython, deployArgs, logger, ct);
            log.AppendLine();
            log.AppendLine(inv, $"[Deploy model {brain.Creature} -> {target.Repo}/unite/models/] {(deployOk ? "OK" : "FAILED")}");
            log.AppendLine(deployOut.Trim());
            if (!deployOk)
            {
                log.AppendLine("Stopped: the brain is in the repo but its model is not; the app cannot run it from its own copy (R26).");
                return false;
            }
        }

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

        // 3. Acceptance (owner, 2026-12-05: "prove it works inside the game"): accept_app.py for every app and creature (the
        //    app's lock and generated runtime drive the brain in the contract physics, filmed), then the app's own in-engine
        //    self-test when it plays this creature (PoBoxUnreal's ring has two R1s: any other model gets the first check only).
        if (runAccept)
            ok &= await AcceptAsync(brain, target, workspace, repoDir, brainDir, tools, root, log, ct);
        return ok;
    }

    private static async Task<(bool Ok, string Output)> CloneFromGitHubAsync(string slug, string remoteUrl, string workDir, string repoDir, CancellationToken ct)
    {
        var log = new StringBuilder();
        // Blobless shallow sparse clone: skips multi-GB Unreal Content/ .uasset and Git LFS files (~5-10s instead of minutes).
        var (cloned, cloneOut) = await RunProcessAsync("git", workDir,
            ["clone", "--depth", "1", "--filter=blob:none", "--sparse", remoteUrl, repoDir],
            TimeSpan.FromMinutes(2), ct);
        if (!string.IsNullOrWhiteSpace(cloneOut))
            log.AppendLine(cloneOut);
        if (!cloned)
            return (false, log.ToString().Trim());

        var (sparseOk, sparseOut) = await RunProcessAsync("git", repoDir,
            [
                "sparse-checkout", "set", "--no-cone",
                "/unite.app.json", "/contracts.lock.json",
                "/unite/**", "/agents/**", "/Source/**", "/sim/**", "/Scripts/**", "/scripts/**",
                "*.uproject",
            ],
            TimeSpan.FromMinutes(2), ct);
        if (!string.IsNullOrWhiteSpace(sparseOut))
            log.AppendLine(sparseOut);
        return (sparseOk, log.ToString().Trim());
    }

    private static async Task<(bool Ok, string Output)> RunProcessAsync(string fileName, string workDir, IReadOnlyList<string> args, TimeSpan timeoutSpan, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.Environment["GIT_LFS_SKIP_SMUDGE"] = "1";
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"{fileName} did not start.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutSpan);
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(timeout.Token);
        await proc.WaitForExitAsync(timeout.Token);
        var text = ((await stdoutTask) + "\n" + (await stderrTask)).Trim();
        return (proc.ExitCode == 0, text);
    }

    private static void DeleteTempDirectory(string path)
    {
        if (!Directory.Exists(path))
            return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(path, recursive: true);
        }
        catch (Exception)
        {
            // Best-effort temp cleanup.
        }
    }

    private static readonly List<string> AcceptPython =
        UniteToolRunner.UvArgs("mujoco==4.1.0", "onnx==1.23.2", "numpy==2.5.5", "onnxruntime==1.32.0", "pillow==13.0.0");

    private async Task<bool> AcceptAsync(BrainStoreIndex.Entry brain, BrainExportTargets.Target target, string workspace, string repoDir,
        string brainDir, string tools, string root, StringBuilder log, CancellationToken ct)
    {
        var inv = CultureInfo.InvariantCulture;
        var outDir = AcceptanceFolder(root, target.Repo, brain.Name);
        if (Directory.Exists(outDir))
            Directory.Delete(outDir, recursive: true); // never show an older run's clip or verdict as this one's
        var runtimeDir = target.OutDir is { Length: > 0 } o
            ? BrainExportTargets.ResolveInside(workspace, target.Repo, o) ?? Path.Combine(repoDir, "unite")
            : Path.Combine(repoDir, "unite");
        var args = new List<string> { "accept_app.py", "--repo", repoDir, "--brain-dir", brainDir, "--runtime-dir", runtimeDir, "--out", outDir };
        if (UniteSandbox.IsEnabled)
            args.Add("--allow-dev");
        var (accepted, output) = await UniteToolRunner.RunAsync(tools, AcceptPython, args, logger, ct);
        log.AppendLine();
        log.AppendLine(inv, $"[Acceptance: {target.Repo}'s own contract files drive the brain] {(accepted ? "ACCEPTED" : "NOT ACCEPTED")}");
        log.AppendLine(string.Join(Environment.NewLine, output.Split('\n')
            .Select(l => l.TrimEnd()).Where(l => l.Length > 0 && !l.StartsWith("{\"app\"", StringComparison.Ordinal)
                && !l.StartsWith("Installed ", StringComparison.Ordinal))));

        bool? engine = null;
        var script = BrainExportTargets.ResolveAcceptScript(workspace, target.Repo, Targets);
        if (!UniteSandbox.SkipUeAccept && script is not null && File.Exists(script) && BrainExportTargets.EngineTestCovers(target, brain.Creature))
        {
            var onnx = Directory.EnumerateFiles(brainDir, "*.onnx").Order(StringComparer.Ordinal).FirstOrDefault();
            if (onnx is not null)
            {
                var (engineOk, engineOut) = await RunAcceptScriptAsync(repoDir, script, onnx, ct);
                engine = engineOk;
                log.AppendLine();
                log.AppendLine(inv, $"[In-game self-test: {target.Repo}] {(engineOk ? "ACCEPTED" : "REFUSED / FAILED")}");
                log.AppendLine(engineOut.Trim());
            }
        }
        else if (script is not null)
        {
            log.AppendLine(inv, $"[In-game self-test: {target.Repo}] not run: it plays {string.Join(", ", target.AcceptCreatures ?? [])}, not {brain.Creature}.");
        }

        if (engine is { } e && Directory.Exists(outDir))
            await File.WriteAllTextAsync(Path.Combine(outDir, "engine.json"), e ? "{\"accepted\":true}" : "{\"accepted\":false}", ct);
        return accepted && engine != false;
    }

    /// <summary>Where the acceptance check of <paramref name="brain"/> for <paramref name="repo"/> writes (git-ignored).</summary>
    private static string AcceptanceFolder(string root, string repo, string brain) =>
        Path.Combine(UnitePaths.UniteDir(root), "accept_runs", repo, brain);

    /// <summary>
    /// The last acceptance check of a brain for a target, or null when none ran (or off the PC). The brain must be in the
    /// store index and the repo a known target: both come from those lists, never from the request as a path.
    /// </summary>
    public BrainAcceptanceDto? ReadAcceptance(string brainName, string repo)
    {
        if (AcceptanceFiles(brainName, repo) is not { } folder || !File.Exists(Path.Combine(folder, "verdict.json")))
            return null;
        var verdict = Path.Combine(folder, "verdict.json");
        bool? engine = null;
        var enginePath = Path.Combine(folder, "engine.json");
        if (File.Exists(enginePath))
            engine = File.ReadAllText(enginePath).Contains("true", StringComparison.Ordinal);
        return BrainAcceptance.Parse(File.ReadAllText(verdict), repo, File.GetLastWriteTimeUtc(verdict), engine);
    }

    /// <summary>The filmed rollout of the last acceptance check, or null.</summary>
    public string? AcceptanceClip(string brainName, string repo) =>
        AcceptanceFiles(brainName, repo) is { } folder && Path.Combine(folder, "clip.gif") is var clip && File.Exists(clip) ? clip : null;

    private string? AcceptanceFiles(string brainName, string repo)
    {
        if (local.RepoRoot is not { } root || BrainExportTargets.Find(repo, Targets) is not { } target)
            return null;
        return BrainStoreIndex.Find(ReadIndex(), brainName) is { } brain ? AcceptanceFolder(root, target.Repo, brain.Name) : null;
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

    public const string NotOnPc = "Copy to apps runs on the PC (this app on localhost): it writes into the repos beside this one.";

    private static TrainActionResponse Fail(string output) => new() { Ok = false, Mode = "export-to-repo", Output = output };
}
