using System.Collections.Concurrent;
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
    UniteToolsClient tools, IConfiguration config, ILogger<BrainRepoExporter> logger)
{
    private string GitHubOwner => config["AppScan:Owner"] is { Length: > 0 } owner ? owner : "punkouter27";
    private string? GitHubToken => config["GitHub:PersonalAccessToken"] is { Length: > 0 } pat ? pat : null;
    /// <summary>fetch runs verify_policy.py (sidecar check) with its own interpreter, so it needs that tool's pinned packages.</summary>
    private static readonly List<string> UvPython = UniteToolRunner.UvArgs(UniteToolRunner.VerifyPackages);
    private static readonly TimeSpan RemoteExportPoll = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RemoteExportLimit = TimeSpan.FromMinutes(10);
    private const int MaxRemoteMissedPolls = 20;
    private readonly ConcurrentDictionary<string, PackExportJob> _packJobs = new(StringComparer.Ordinal);

    private bool IsLocal => laptop.IsAvailable && !tools.UseOnPc;
    private bool IsRemote => tools.IsConfigured && GitHubToken is not null;

    /// <summary>True on the PC (local repo tools) or on Azure when the UNITE tools service and GitHub token are configured.</summary>
    public bool IsAvailable => IsLocal || IsRemote;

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
        if (!IsLocal || local.RepoRoot is not { } root || WorkspaceRoot is not { } workspace)
            return Fail("Local sibling-folder export runs only on the PC (localhost). Use Export to GitHub from Azure.");

        var targets = Targets;
        var repoDir = Path.Combine(workspace, target.Repo);
        if (!Directory.Exists(repoDir))
            return Fail($"{target.Repo} is not beside PoPunkouterSoftware in {workspace}: clone it there first.");
        if (!BrainExportTargets.IsUniteApp(target.Repo, repoDir))
            return Fail($"{target.Repo} is not a UNITE app: only the Unreal apps (with a .uproject) and PoRobotTrain receive brains (RULES.md R52).");
        if (BrainExportTargets.ResolveFolder(workspace, target.Repo, targets) is not { } folder)
            return Fail($"{target.Repo} is not an app Copy to apps can write to.");
        if (BrainExportTargets.CreatureNotAllowedReason(target, brain.Creature) is { } disallowed)
            return Fail(disallowed);

        var log = new StringBuilder();
        var ok = await ExportOneIntoRepoAsync(brain, target, root, workspace, repoDir, folder, targets, adoptCreature, runAccept, includeUe5Presets, log, ct);
        if (ok && target.Index is null)
            ok &= await RefreshAgentRegistryAsync(repoDir, log, ct);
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
        BrainExportTargets.Target target, bool runAccept = false, bool includeUe5Presets = true, bool dryRun = false, CancellationToken ct = default)
    {
        if (!IsAvailable)
            return Fail(NotOnPc);
        if (!target.Repo.EndsWith("Unreal", StringComparison.Ordinal)
            && !string.Equals(target.Repo, "PoRobotTrain", StringComparison.Ordinal))
            return Fail($"{target.Repo} is not a registered UNITE app repo.");
        if (BrainExportTargets.CreatureNotAllowedReason(target, modelId) is { } disallowed)
            return Fail(disallowed);
        if (brains.Count == 0)
            return Fail($"No brains selected to copy for '{modelId}'.");

        if (!IsLocal && IsRemote)
            return await CopyPackRemoteAsync(modelId, brains, target, includeUe5Presets, dryRun, ct);
        if (local.RepoRoot is not { } root)
            return Fail(NotOnPc);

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
            var (cloned, cloneOut) = await CloneFromGitHubAsync(target.Repo, slug, remoteUrl, tempRoot, repoDir, ct);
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
            if (BrainExportTargets.CreatureNotAllowedReason(effectiveTarget, modelId) is { } effectiveDisallowed)
                return Fail(log.AppendLine(effectiveDisallowed).ToString().TrimEnd());

            foreach (var brain in brains)
            {
                log.AppendLine(inv, $"=== {brain.Name} -> {slug} ===");
                var ok = await ExportOneIntoRepoAsync(brain, effectiveTarget, root, tempRoot, repoDir, folder, discovered,
                    adoptCreature: true, runAccept: runAccept, includeUe5Presets: includeUe5Presets, log, ct);
                log.AppendLine();
                if (!ok)
                    return Fail(log.AppendLine(inv, $"Stopped before pushing to {slug}: exporting '{brain.Name}' failed.").ToString().TrimEnd());
            }

            if (effectiveTarget.Index is null && File.Exists(Path.Combine(repoDir, "scripts", "agent_registry.py")))
            {
                // Stage newly fetched brains first so scripts/agent_registry.py (which uses git ls-files) includes them too.
                var (preAddOk, preAddOut) = await RunProcessAsync("git", repoDir, ["add", "-A"], TimeSpan.FromMinutes(1), ct);
                if (!preAddOk)
                    return Fail(log.AppendLine(inv, $"git add failed before registry refresh: {preAddOut}").ToString().TrimEnd());
                if (!await RefreshAgentRegistryAsync(repoDir, log, ct))
                    return Fail(log.AppendLine(inv, $"Stopped before pushing to {slug}: refreshing agents/registry.json failed.").ToString().TrimEnd());
                log.AppendLine();
            }

            var (statusOk, statusOut) = await RunProcessAsync("git", repoDir, ["status", "--porcelain"], TimeSpan.FromMinutes(1), ct);
            if (!statusOk)
                return Fail(log.AppendLine(inv, $"git status failed: {statusOut}").ToString().TrimEnd());

            if (string.IsNullOrWhiteSpace(statusOut))
            {
                log.AppendLine(inv, $"[GitHub {slug}] Already up to date (no file changes to push).");
                return new TrainActionResponse { Ok = true, Mode = dryRun ? "copy-pack-dry-run" : "copy-pack-github", Output = log.ToString().TrimEnd() };
            }

            if (dryRun)
            {
                log.AppendLine(inv, $"[Dry run] Verified pack & presets for {slug}. Skipping git commit and push.");
                log.AppendLine("Files that would be changed:");
                log.AppendLine(statusOut.Trim());
                return new TrainActionResponse { Ok = true, Mode = "copy-pack-dry-run", Output = log.ToString().TrimEnd() };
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
            if (target.Repo.EndsWith("Unreal", StringComparison.Ordinal)
                && File.Exists(Path.Combine(repoDir, "unite", "models", brain.Creature, "skin.glb")))
            {
                log.AppendLine(inv, $"[Skinned mesh package] {target.Repo}/unite/models/{brain.Creature}/skin.glb deployed with 1:1 MuJoCo rig & verified binding.");
                log.AppendLine(inv, $"  Import as SK_{brain.Creature}_Proxy in UE5 Editor: UnrealEditor-Cmd <project>.uproject -ExecutePythonScript=\"PoPunkouterSoftware/unite/tools/ue_import_skin.py --creature {brain.Creature} --model-dir {target.Repo}/unite/models/{brain.Creature}\"");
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
            ok &= await AcceptAsync(brain, target, workspace, repoDir, brainDir, tools, root, targets, log, ct);
        return ok;
    }

    private static async Task<(bool Ok, string Output)> CloneFromGitHubAsync(string repo, string slug, string remoteUrl, string workDir, string repoDir, CancellationToken ct)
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

        var sparsePaths = new List<string>
        {
            "/unite.app.json", "/contracts.lock.json",
            "/unite/**", "/agents/**", "/Source/**", "/sim/**", "/Scripts/**", "/scripts/**",
            "*.uproject",
        };
        if (string.Equals(repo, "PoRobotTrain", StringComparison.Ordinal))
        {
            sparsePaths.Add("/RobotControl/**");
            sparsePaths.Add("/mjcf/**");
        }
        var (sparseOk, sparseOut) = await RunProcessAsync("git", repoDir,
            ["sparse-checkout", "set", "--no-cone", .. sparsePaths],
            TimeSpan.FromMinutes(2), ct);
        if (!string.IsNullOrWhiteSpace(sparseOut))
            log.AppendLine(sparseOut);
        return (sparseOk, log.ToString().Trim());
    }

    private static async Task<(bool Ok, string Output)> RunProcessAsync(string fileName, string workDir, IReadOnlyList<string> args, TimeSpan timeoutSpan, CancellationToken ct)
    {
        var env = new Dictionary<string, string>
        {
            ["GIT_LFS_SKIP_SMUDGE"] = "1",
            ["GIT_TERMINAL_PROMPT"] = "0",
        };
        var result = await ProcessRunner.RunAsync(fileName, args, workDir, timeoutSpan, env, ct: ct);
        if (!result.Started)
            throw new InvalidOperationException($"{fileName} did not start.");
        if (result.TimedOut)
            return (false, $"{fileName} timed out after {timeoutSpan.TotalSeconds:0}s.");
        var text = (result.Stdout + "\n" + result.Stderr).Trim();
        return (result.ExitCode == 0, text);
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
        string brainDir, string tools, string root, IReadOnlyList<BrainExportTargets.Target> targets, StringBuilder log, CancellationToken ct)
    {
        var inv = CultureInfo.InvariantCulture;
        var outDir = AcceptanceFolder(root, target.Repo, brain.Name);
        if (Directory.Exists(outDir))
            Directory.Delete(outDir, recursive: true); // never show an older run's clip or verdict as this one's
        var args = new List<string> { "accept_app.py", "--repo", repoDir, "--brain-dir", brainDir, "--out", outDir };
        if (target.OutDir is { Length: > 0 } o)
        {
            var runtimeDir = BrainExportTargets.ResolveInside(workspace, target.Repo, o) ?? Path.Combine(repoDir, "unite");
            args.AddRange(["--runtime-dir", runtimeDir]);
        }
        if (UniteSandbox.IsEnabled)
            args.Add("--allow-dev");
        var (accepted, output) = await UniteToolRunner.RunAsync(tools, AcceptPython, args, logger, ct);
        log.AppendLine();
        log.AppendLine(inv, $"[Acceptance: {target.Repo}'s own contract files drive the brain] {(accepted ? "ACCEPTED" : "NOT ACCEPTED")}");
        log.AppendLine(string.Join(Environment.NewLine, output.Split('\n')
            .Select(l => l.TrimEnd()).Where(l => l.Length > 0 && !l.StartsWith("{\"app\"", StringComparison.Ordinal)
                && !l.StartsWith("Installed ", StringComparison.Ordinal))));

        bool? engine = null;
        var script = BrainExportTargets.ResolveAcceptScript(workspace, target.Repo, targets);
        if (!UniteSandbox.SkipUeAccept && script is not null && File.Exists(script) && BrainExportTargets.EngineTestCovers(target, brain.Creature))
        {
            var onnx = Directory.EnumerateFiles(brainDir, "*.onnx").Order(StringComparer.Ordinal).FirstOrDefault();
            if (onnx is not null)
            {
                var (engineOk, engineOut) = await RunAcceptScriptAsync(repoDir, script, onnx, WorkspaceRoot, ct);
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

    internal static bool IsCreatureLocked(string repoDir, string creature)
    {
        var lockPath = Path.Combine(repoDir, "contracts.lock.json");
        if (!File.Exists(lockPath))
            return false;
        try
        {
            return DeployedUniteAssets.ParseLockCreatures(File.ReadAllText(lockPath))
                .Contains(creature, StringComparer.Ordinal);
        }
        catch (IOException)
        {
            // Treat unreadable lock as not locked so adopt_creature reports cleanly.
            return false;
        }
    }

    private async Task<bool> RefreshAgentRegistryAsync(string repoDir, StringBuilder log, CancellationToken ct)
    {
        var scriptPath = Path.Combine(repoDir, "scripts", "agent_registry.py");
        if (!File.Exists(scriptPath))
            return true;

        var inv = CultureInfo.InvariantCulture;
        string? venvPy = FindVenvPython(repoDir);
        if (venvPy is null && WorkspaceRoot is { } ws)
            venvPy = FindVenvPython(Path.Combine(ws, "PoRobotTrain"));

        bool ok;
        string output;
        if (venvPy is not null)
        {
            var result = await ProcessRunner.RunAsync(
                venvPy,
                ["scripts/agent_registry.py"],
                workingDirectory: repoDir,
                timeout: TimeSpan.FromMinutes(2),
                ct: ct);
            if (!result.Started)
            {
                ok = false;
                output = $"{venvPy} did not start.";
            }
            else if (result.TimedOut)
            {
                ok = false;
                output = "scripts/agent_registry.py timed out after 2 minutes.";
            }
            else
            {
                ok = result.ExitCode == 0;
                output = (result.Stdout + "\n" + result.Stderr).Trim();
            }
        }
        else
        {
            var uvArgs = UniteToolRunner.UvArgs(UniteToolRunner.Onnx, UniteToolRunner.Numpy, "pyyaml==6.0.2");
            (ok, output) = await UniteToolRunner.RunAsync(repoDir, uvArgs, ["scripts/agent_registry.py"], logger, ct);
        }

        log.AppendLine();
        log.AppendLine(inv, $"[Registry agents/registry.json] {(ok ? "OK" : "FAILED")}");
        if (!string.IsNullOrWhiteSpace(output))
            log.AppendLine(output.Trim());
        return ok;
    }

    private static string? FindVenvPython(string repoDir)
    {
        var win = Path.Combine(repoDir, ".venv", "Scripts", "python.exe");
        if (File.Exists(win))
            return win;
        var unix = Path.Combine(repoDir, ".venv", "bin", "python");
        return File.Exists(unix) ? unix : null;
    }

    private static async Task<(bool Ok, string Output)> RunAcceptScriptAsync(string repoDir, string scriptPath, string onnxPath,
        string? localWorkspaceRoot, CancellationToken ct)
    {
        Dictionary<string, string>? env = null;
        if (FindVenvPython(repoDir) is null && localWorkspaceRoot is not null
            && FindVenvPython(Path.Combine(localWorkspaceRoot, "PoRobotTrain")) is { } localVenvPy)
        {
            env = new Dictionary<string, string> { ["POROBOT_PYTHON"] = localVenvPy };
        }

        var result = await ProcessRunner.RunAsync(
            "powershell",
            ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath, "-Brain", onnxPath],
            workingDirectory: repoDir,
            timeout: TimeSpan.FromMinutes(6),
            environment: env,
            removeEnvironment: ["PSModulePath"],
            ct: ct);
        if (!result.Started)
            throw new InvalidOperationException("powershell did not start.");
        if (result.TimedOut)
            return (false, "Accept script timed out after 6 minutes.");
        return (result.ExitCode == 0, (result.Stdout + "\n" + result.Stderr).Trim());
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
            var skinLv = UniteInventoryService.ReadSkinDetailLevel(local.RepoRoot, brain.Creature);
            var modelVer = UniteInventoryService.ReadModelVersion(local.RepoRoot, brain.Creature, skinLv);
            var result = BrainRegistry.Upsert(File.ReadAllText(path), new BrainRegistry.Brain(
                brain.Name, brain.App.Length > 0 ? brain.App : "UNITE", brain.Status, brain.PolicySha256, relative, sidecar,
                Version: BrainRegistry.ParseVersion(brain.Name), ModelVersion: modelVer));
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

    private async Task<TrainActionResponse> CopyPackRemoteAsync(string modelId, IReadOnlyList<BrainStoreIndex.Entry> brains,
        BrainExportTargets.Target target, bool includeUe5Presets, bool dryRun, CancellationToken ct)
    {
        var token = GitHubToken;
        if (string.IsNullOrWhiteSpace(token))
            return Fail(NotOnPc);

        var (job, problem) = await tools.StartExportPackAsync(new
        {
            owner = GitHubOwner,
            repo = target.Repo,
            modelId,
            brains = brains.Select(b => b.Name).ToList(),
            folder = target.Folder,
            index = target.Index,
            runtimeLang = target.RuntimeLang ?? "py",
            outDir = target.OutDir ?? "unite",
            includeUe5Presets,
            dryRun,
            githubToken = token,
        }, ct);
        if (job is null)
            return Fail(problem ?? "The UNITE tools service could not start the GitHub export.");

        var deadline = DateTimeOffset.UtcNow + RemoteExportLimit;
        for (var missed = 0; job.State == ModelImportStates.Running && DateTimeOffset.UtcNow < deadline && missed < MaxRemoteMissedPolls;)
        {
            await Task.Delay(RemoteExportPoll, ct);
            if (await tools.GetJobAsync(job.Id, ct) is { } next)
            {
                job = next;
                missed = 0;
            }
            else
            {
                missed++;
            }
        }

        if (job.State == ModelImportStates.Done)
        {
            return new TrainActionResponse
            {
                Ok = true,
                Mode = dryRun ? "copy-pack-dry-run" : "copy-pack-github",
                Output = string.Join('\n', job.Log),
            };
        }

        return Fail(BuildRemoteFailure(job));
    }

    /// <summary>
    /// Starts a GitHub model-pack export asynchronously so Azure App Service requests never stay open for minutes while
    /// <c>ca-unite-tools</c> cold-starts, clones, fetches brains, and pushes. Clients poll <see cref="GetCopyPackJobAsync"/>.
    /// </summary>
    public ModelPackExportJobDto StartCopyPackJob(string modelId, IReadOnlyList<BrainStoreIndex.Entry> brains,
        BrainExportTargets.Target target, bool runAccept, bool includeUe5Presets, bool dryRun,
        Func<TrainActionResponse, Task>? onCompleted = null)
    {
        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromHours(2);
        foreach (var (id, existing) in _packJobs)
        {
            if (existing.StartedAt < cutoff && existing.State != ModelImportStates.Running)
                _packJobs.TryRemove(id, out _);
        }

        var job = new PackExportJob(Guid.NewGuid().ToString("N")[..12], modelId, target.Repo, dryRun);
        _packJobs[job.JobId] = job;
        _ = Task.Run(async () =>
        {
            TrainActionResponse result;
            try
            {
                result = !IsLocal && IsRemote
                    ? await RunRemotePackJobAsync(job, modelId, brains, target, includeUe5Presets, dryRun)
                    : await CopyPackToGitHubAsync(modelId, brains, target, runAccept, includeUe5Presets, dryRun, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Async copy-pack {JobId} ({Model} -> {Repo}) failed", job.JobId, modelId, target.Repo);
                result = Fail($"Export failed: {ex.Message}");
            }

            job.Complete(result);
            if (onCompleted is not null)
            {
                try
                {
                    await onCompleted(result);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Post-export callback failed for {JobId}", job.JobId);
                }
            }
        }, CancellationToken.None);
        return job.Snapshot();
    }

    public async Task<ModelPackExportJobDto?> GetCopyPackJobAsync(string jobId, string? remoteJobId, CancellationToken ct)
    {
        if (_packJobs.TryGetValue(jobId, out var job))
            return job.Snapshot();

        // If the App Service worker recycled mid-export, recover directly from ca-unite-tools using its job id.
        if (!string.IsNullOrWhiteSpace(remoteJobId) && IsRemote && await tools.GetJobAsync(remoteJobId, ct) is { } remote)
        {
            var dto = new ModelPackExportJobDto
            {
                JobId = jobId,
                RemoteJobId = remote.Id,
                ModelId = remote.ModelId,
                State = remote.State,
                Phase = ActiveRemotePhase(remote),
            };
            if (remote.State == ModelImportStates.Done)
                dto.Result = new TrainActionResponse { Ok = true, Mode = "copy-pack-github", Output = string.Join('\n', remote.Log) };
            else if (remote.State == ModelImportStates.Failed)
                dto.Result = Fail(BuildRemoteFailure(remote));
            return dto;
        }

        return null;
    }

    private async Task<TrainActionResponse> RunRemotePackJobAsync(PackExportJob job, string modelId,
        IReadOnlyList<BrainStoreIndex.Entry> brains, BrainExportTargets.Target target, bool includeUe5Presets, bool dryRun)
    {
        var token = GitHubToken;
        if (string.IsNullOrWhiteSpace(token))
            return Fail(NotOnPc);

        job.SetPhase("waking tools service");
        var (remote, problem) = await tools.StartExportPackAsync(new
        {
            owner = GitHubOwner,
            repo = target.Repo,
            modelId,
            brains = brains.Select(b => b.Name).ToList(),
            folder = target.Folder,
            index = target.Index,
            runtimeLang = target.RuntimeLang ?? "py",
            outDir = target.OutDir ?? "unite",
            includeUe5Presets,
            dryRun,
            githubToken = token,
        }, CancellationToken.None);
        if (remote is null)
            return Fail(problem ?? "The UNITE tools service could not start the GitHub export.");

        job.SetRemote(remote.Id, ActiveRemotePhase(remote));
        var deadline = DateTimeOffset.UtcNow + RemoteExportLimit;
        for (var missed = 0; remote.State == ModelImportStates.Running && DateTimeOffset.UtcNow < deadline && missed < MaxRemoteMissedPolls;)
        {
            await Task.Delay(RemoteExportPoll, CancellationToken.None);
            if (await tools.GetJobAsync(remote.Id, CancellationToken.None) is { } next)
            {
                remote = next;
                missed = 0;
                job.SetRemote(remote.Id, ActiveRemotePhase(remote));
            }
            else
            {
                missed++;
            }
        }

        var output = string.Join('\n', remote.Log);
        if (remote.State == ModelImportStates.Done)
        {
            return new TrainActionResponse
            {
                Ok = true,
                Mode = dryRun ? "copy-pack-dry-run" : "copy-pack-github",
                Output = output,
            };
        }

        return Fail(BuildRemoteFailure(remote));
    }

    private static string ActiveRemotePhase(UniteToolsClient.RemoteJob remote)
    {
        var running = remote.Steps.FirstOrDefault(s => s.State == ModelImportStates.Running)?.Name;
        return !string.IsNullOrWhiteSpace(running) ? running : remote.State;
    }

    private static string BuildRemoteFailure(UniteToolsClient.RemoteJob remote)
    {
        var output = string.Join('\n', remote.Log);
        var err = remote.State == ModelImportStates.Running
            ? "The export job timed out or lost contact with the UNITE tools service."
            : remote.Error ?? "The remote export job failed. See the log.";
        return string.IsNullOrWhiteSpace(output) ? err : $"{output}\n{err}";
    }

    private sealed class PackExportJob(string jobId, string modelId, string repo, bool dryRun)
    {
        private readonly Lock _gate = new();
        public string JobId { get; } = jobId;
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        private string? _remoteJobId;
        private string _state = ModelImportStates.Running;
        private string _phase = "starting";
        private TrainActionResponse? _result;

        public string State { get { lock (_gate) return _state; } }

        public void SetPhase(string phase) { lock (_gate) _phase = phase; }

        public void SetRemote(string remoteId, string phase)
        {
            lock (_gate)
            {
                _remoteJobId = remoteId;
                _phase = phase;
            }
        }

        public void Complete(TrainActionResponse result)
        {
            lock (_gate)
            {
                _result = result;
                _state = result.Ok ? ModelImportStates.Done : ModelImportStates.Failed;
                _phase = dryRun && result.Ok ? "dry-run done" : _state;
            }
        }

        public ModelPackExportJobDto Snapshot()
        {
            lock (_gate)
            {
                return new ModelPackExportJobDto
                {
                    JobId = JobId,
                    RemoteJobId = _remoteJobId,
                    ModelId = modelId,
                    Repo = repo,
                    State = _state,
                    Phase = _phase,
                    Result = _result,
                };
            }
        }
    }

    public const string NotOnPc = "Exporting to GitHub repos needs your PC (localhost:8000) or the UNITE tools service with a GitHub token configured.";

    private static TrainActionResponse Fail(string output) => new() { Ok = false, Mode = "export-to-repo", Output = output };
}
