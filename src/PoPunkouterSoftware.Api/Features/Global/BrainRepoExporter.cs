using System.Text.Json;
using System.Text.Json.Nodes;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Export to repo (Results page): copies a brain from the shared brain store into a UNITE consumer repo beside this one
/// with UNITE's own <c>brains.py fetch &lt;name&gt; --out &lt;repo&gt;/&lt;folder&gt;</c>, which downloads it, re-hashes it and
/// re-verifies its sidecar. PC only, like Mark Complete: it needs the repos beside this one and the owner's <c>az</c>
/// sign-in (Storage Blob Data Reader on <c>stpobrains</c>). When the target keeps a brain index
/// (<see cref="BrainExportTargets.Target.Index"/>: PoBoxUnreal's <c>agents/registry.json</c>) the brain's entry is added or
/// updated there too (<see cref="BrainRegistry"/>, keyed by hash, so a second export changes nothing); that file and the
/// copied folder are the only writes, both inside the target repo. A target without an index is copy-only, and says so.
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

        return [.. data.LoadBrains().Brains.Select(b => new BrainStoreIndex.Entry(b.Name, b.Status, b.PolicySha256, b.App))];
    }

    /// <summary>Runs <c>brains.py fetch</c> into the target's brain folder; the tool's own output is returned as is.</summary>
    public async Task<TrainActionResponse> ExportAsync(BrainStoreIndex.Entry brain, BrainExportTargets.Target target, CancellationToken ct)
    {
        if (!IsAvailable || local.RepoRoot is not { } root || WorkspaceRoot is not { } workspace)
            return Fail(NotOnPc);

        if (!Directory.Exists(Path.Combine(workspace, target.Repo)))
            return Fail($"{target.Repo} is not beside PoPunkouterSoftware in {workspace}: clone it there first.");
        if (BrainExportTargets.ResolveFolder(workspace, target.Repo) is not { } folder)
            return Fail($"{target.Repo} is not a target for Export to repo.");

        var tools = Path.Combine(root, "docs", "unite", "tools");
        string[] args = ["brains.py", "fetch", brain.Name, "--out", folder];
        var command = $"uv {string.Join(' ', UvPython)} {string.Join(' ', args)}";
        var (ok, output) = await UniteToolRunner.RunAsync(tools, UvPython, args, logger, ct);
        logger.LogInformation("Export to repo {Brain} -> {Repo}: {Ok}", brain.Name, target.Repo, ok);

        var where = $"{target.Repo}/{target.Folder}/{brain.Name}/";
        return new TrainActionResponse
        {
            Ok = ok,
            Mode = "export-to-repo",
            Output = $"In {tools}:\n{command}\n\n{output.Trim()}\n\n" + (ok
                ? $"Copied into {where} (hash and sidecar checked). {ListInIndex(brain, target, workspace, Path.Combine(folder, brain.Name))}"
                : $"Not exported. brains.py fetch needs the Azure CLI signed in with Storage Blob Data Reader on stpobrains (az login)."),
        };
    }

    /// <summary>Adds or updates the brain's entry in the target's own brain index; the sentence says what happened.</summary>
    private string ListInIndex(BrainStoreIndex.Entry brain, BrainExportTargets.Target target, string workspace, string brainFolder)
    {
        if (target.Index is not { } index)
            return $"Copy only: {target.NoIndex ?? $"{target.Repo} has no brain index"}; wire the brain in there if it needs it.";
        var display = $"{target.Repo}/{index}";
        if (BrainExportTargets.ResolveIndex(workspace, target.Repo) is not { } path || !File.Exists(path))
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
