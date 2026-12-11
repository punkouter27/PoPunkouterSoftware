using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Reads what is deployed in every UNITE app beside this repo for DEPLOYED PACKAGES (<c>/global/deployed</c>): each
/// <c>unite/brains/&lt;name&gt;/</c> package (files, sidecar details, on-disk hash, store entry, training log), the models
/// pinned in <c>contracts.lock.json</c>, and model files left outside the brains folder. Read-only: it never changes a repo.
/// </summary>
public static class DeployedPackageScanner
{
    /// <summary>Model file types reported when found outside <c>unite/brains/</c>.</summary>
    private static readonly string[] ModelExtensions = [".onnx", ".pt", ".pth"];

    /// <summary>
    /// Folders never walked for stray model files: build output, engine caches, vendored code and plugins (MuJoCo test
    /// data), virtual environments, training logs and built web copies.
    /// </summary>
    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "Intermediate", "DerivedDataCache", "Saved", "Binaries", "Plugins", "bin", "obj", "venv",
        "vendor", "external", "third_party", "logs", "runs", "__pycache__", "dist", "artifacts",
    };

    private const int MaxStrayFiles = 100;
    private const int MaxStrayDepth = 8;

    /// <summary>Builds the audit for every UNITE app found under <paramref name="workspaceRoot"/>.</summary>
    /// <param name="workspaceRoot">The folder holding this repo and its sibling repos.</param>
    /// <param name="uniteDir">This repo's <c>docs/unite</c> (current creature contracts), or null.</param>
    /// <param name="storeIndex">The shared brain store index (<c>brains.json</c>).</param>
    /// <param name="storePublished">Optional publish date per store entry name.</param>
    public static DeployedPackagesDto Scan(string workspaceRoot, string? uniteDir,
        IReadOnlyList<BrainStoreIndex.Entry> storeIndex, IReadOnlyDictionary<string, string>? storePublished = null)
    {
        var result = new DeployedPackagesDto { IsLocalPc = true, WorkspaceRoot = workspaceRoot };
        var contracts = new Dictionary<string, ContractHashes?>(StringComparer.Ordinal);

        foreach (var target in BrainExportTargets.Discover(workspaceRoot))
        {
            var repoDir = Path.Combine(workspaceRoot, target.Repo);
            var app = new DeployedAppDto
            {
                Repo = target.Repo,
                RepoFound = Directory.Exists(repoDir),
                BrainsFolder = target.Folder,
                Index = target.Index ?? target.NoIndex,
                RuntimeLang = target.RuntimeLang,
            };
            result.Apps.Add(app);
            if (!app.RepoFound)
            {
                app.Problems.Add($"{target.Repo} is not checked out beside this repo, so it could not be audited.");
                continue;
            }

            ScanModels(app, repoDir, uniteDir, contracts);

            var brainsDir = BrainExportTargets.ResolveInside(workspaceRoot, target.Repo, target.Folder);
            app.BrainsFolderFound = brainsDir is not null && Directory.Exists(brainsDir);
            if (app.BrainsFolderFound)
            {
                foreach (var dir in Directory.EnumerateDirectories(brainsDir!).Order(StringComparer.OrdinalIgnoreCase))
                    app.Packages.Add(ScanPackage(dir, app, uniteDir, contracts, storeIndex, storePublished));
            }
            else
            {
                app.Problems.Add($"No {target.Folder}/ folder yet: no UNITE brain has been exported to {target.Repo}.");
            }

            ScanStrayFiles(app, repoDir);
        }

        // The same policy (by hash) in several apps: note where else each copy lives.
        var byHash = result.Apps.SelectMany(a => a.Packages.Select(p => (App: a.Repo, Package: p)))
            .Where(x => !string.IsNullOrEmpty(x.Package.PolicySha256))
            .GroupBy(x => x.Package.PolicySha256!, StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var group in byHash)
        {
            foreach (var (appName, package) in group)
                package.AlsoIn = [.. group.Select(g => g.App).Where(a => a != appName).Distinct().Order(StringComparer.Ordinal)];
        }

        result.AppCount = result.Apps.Count(a => a.RepoFound);
        result.PackageCount = result.Apps.Sum(a => a.Packages.Count);
        result.UniquePolicyCount = byHash.Count;
        result.ModelPinCount = result.Apps.Sum(a => a.Models.Count);
        result.StrayFileCount = result.Apps.Sum(a => a.StrayFiles.Count);
        result.ProblemCount = result.Apps.Sum(a => a.Problems.Count + a.Packages.Sum(p => p.Problems.Count));
        result.TotalBytes = result.Apps.Sum(a => a.Packages.Sum(p => p.TotalBytes));
        return result;
    }

    private sealed record ContractHashes(string? Interface, string? Morphology, string? Physics)
    {
        public string? Interface16 => Interface is { Length: >= 16 } s ? s[..16] : Interface;
    }

    private static ContractHashes? CurrentContract(string? uniteDir, string creature,
        Dictionary<string, ContractHashes?> cache)
    {
        if (cache.TryGetValue(creature, out var known))
            return known;
        ContractHashes? hashes = null;
        if (uniteDir is not null && BehaviourIds.IsValid(creature))
        {
            var path = Path.Combine(uniteDir, "creatures", creature, "contract.json");
            if (TryParse(path) is { } doc)
            {
                using (doc)
                {
                    if (doc.RootElement.TryGetProperty("hashes", out var h) && h.ValueKind == JsonValueKind.Object)
                        hashes = new ContractHashes(Text(h, "interface_sha256"), Text(h, "morphology_sha256"), Text(h, "physics_sha256"));
                }
            }
        }

        cache[creature] = hashes;
        return hashes;
    }

    private static void ScanModels(DeployedAppDto app, string repoDir, string? uniteDir, Dictionary<string, ContractHashes?> contracts)
    {
        var lockPath = Path.Combine(repoDir, "contracts.lock.json");
        if (!File.Exists(lockPath))
        {
            app.Problems.Add("No contracts.lock.json: the app pins no UNITE model.");
            return;
        }

        using var doc = TryParse(lockPath);
        if (doc is null)
        {
            app.Problems.Add("contracts.lock.json could not be read.");
            return;
        }

        // Lock v2 lists creatures[]; the older single-creature form (PoRobotTrain's pin_contract.py) has the fields at the top.
        var root = doc.RootElement;
        IEnumerable<JsonElement> pins = root.TryGetProperty("creatures", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray()
            : Text(root, "creature") is { Length: > 0 } single ? [SingleCreaturePin(root, single)] : [];

        foreach (var c in pins)
        {
            var id = Text(c, "id");
            if (string.IsNullOrEmpty(id))
                continue;
            var hashes = c.TryGetProperty("hashes", out var h) && h.ValueKind == JsonValueKind.Object ? h : default;
            var pinInterface = hashes.ValueKind == JsonValueKind.Object ? Text(hashes, "interface_sha256") : null;
            var pinMorph = hashes.ValueKind == JsonValueKind.Object ? Text(hashes, "morphology_sha256") : null;
            var pinPhysics = hashes.ValueKind == JsonValueKind.Object ? Text(hashes, "physics_sha256") : null;
            var current = CurrentContract(uniteDir, id, contracts);
            var state = current is null ? "unknown"
                : Same(current.Interface, pinInterface) && Agrees(current.Morphology, pinMorph) && Agrees(current.Physics, pinPhysics) ? "current"
                : "stale";
            app.Models.Add(new DeployedModelPinDto
            {
                Id = id,
                ContractVersion = Int(c, "contract_version"),
                Mujoco = Text(c, "mujoco"),
                NObs = Int(c, "n_obs"),
                NAction = Int(c, "n_action"),
                InterfaceSha16 = pinInterface is { Length: >= 16 } s ? s[..16] : pinInterface,
                State = state,
            });
            if (state == "stale")
                app.Problems.Add($"Model {id} is pinned to older contract hashes: re-run emit_contract.py for {app.Repo}.");
            else if (state == "unknown")
                app.Problems.Add($"Model {id} has no contract in PoPunkouterSoftware (removed or renamed?).");
        }
    }

    /// <summary>A v2-shaped pin (<c>id</c> plus the same fields) built from a single-creature lock file.</summary>
    private static JsonElement SingleCreaturePin(JsonElement root, string id)
    {
        var copy = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var prop in root.EnumerateObject())
            copy[prop.Name] = prop.Value.Clone();
        copy["id"] = JsonSerializer.SerializeToElement(id);
        return JsonSerializer.SerializeToElement(copy);
    }

    private static DeployedPackageDto ScanPackage(string dir, DeployedAppDto app, string? uniteDir,
        Dictionary<string, ContractHashes?> contracts, IReadOnlyList<BrainStoreIndex.Entry> storeIndex,
        IReadOnlyDictionary<string, string>? storePublished)
    {
        var p = new DeployedPackageDto { Name = Path.GetFileName(dir) };
        var files = new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).ToList();
        p.Files = [.. files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => new DeployedFileDto { Name = Path.GetRelativePath(dir, f.FullName).Replace('\\', '/'), Bytes = f.Length })];
        p.TotalBytes = files.Sum(f => f.Length);
        p.Modified = files.Count == 0 ? null : new DateTimeOffset(files.Max(f => f.LastWriteTimeUtc), TimeSpan.Zero);

        var onnx = Path.Combine(dir, "policy.onnx");
        if (!File.Exists(onnx))
            onnx = files.FirstOrDefault(f => f.Extension.Equals(".onnx", StringComparison.OrdinalIgnoreCase))?.FullName ?? onnx;
        var sidecarPath = Path.Combine(dir, "policy.json");
        string? sidecarInterface = null;

        if (TryParse(sidecarPath) is { } sidecar)
        {
            using (sidecar)
            {
                var r = sidecar.RootElement;
                p.Creature = Text(r, "creature") ?? "";
                p.Skill = Text(r, "skill") ?? "";
                p.Tier = Text(r, "tier") ?? "";
                p.UniteVersion = Text(r, "unite_version");
                p.Mujoco = Text(r, "mujoco");
                p.NObs = Int(r, "n_obs");
                p.NAction = Int(r, "n_action");
                p.Portable = Bool(r, "portable");
                p.RobotReady = Bool(r, "robot_ready");
                p.Posture = Text(r, "posture");
                p.PolicySha256 = Text(r, "policy_sha256");
                sidecarInterface = Text(r, "interface_sha256");
                // UNITE v4 says scope + ready; a v3 sidecar is read from its per-scope flags until it is re-certified.
                var appName = r.TryGetProperty("app_scene", out var scene) && scene.ValueKind == JsonValueKind.Object ? Text(scene, "app") : null;
                p.AppName = appName;
                p.Scope = Text(r, "scope") ?? (appName is not null ? UniteBrainScope.App : p.Posture is not null ? UniteBrainScope.Posture : UniteBrainScope.Portable);
                p.Ready = r.TryGetProperty("ready", out _) ? Bool(r, "ready")
                    : Bool(r, p.Scope switch { UniteBrainScope.App => "app_ready", UniteBrainScope.Posture => "posture_portable", _ => "portable" });
                var reasonsKey = r.TryGetProperty("not_ready_reasons", out _) ? "not_ready_reasons"
                    : p.Scope == UniteBrainScope.Posture ? "posture_not_portable_reasons" : "not_portable_reasons";
                if (r.TryGetProperty(reasonsKey, out var reasons) && reasons.ValueKind == JsonValueKind.Array)
                    p.NotReadyReasons = [.. reasons.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)];
            }
        }
        else
        {
            p.Problems.Add("No readable policy.json sidecar: no loader will accept this package.");
        }

        if (File.Exists(onnx))
        {
            var actual = Sha256(onnx);
            if (p.PolicySha256 is { Length: > 0 } claimed)
            {
                p.HashMatches = string.Equals(actual, claimed, StringComparison.OrdinalIgnoreCase);
                if (p.HashMatches == false)
                    p.Problems.Add("policy.onnx does not match the policy_sha256 in its sidecar (edited or copied wrong; R39).");
            }
            else
            {
                p.PolicySha256 = actual;
            }
        }
        else
        {
            p.Problems.Add("No policy.onnx in the package.");
        }

        var entry = storeIndex.FirstOrDefault(e => !string.IsNullOrEmpty(p.PolicySha256)
                        && string.Equals(e.PolicySha256, p.PolicySha256, StringComparison.OrdinalIgnoreCase))
                    ?? BrainStoreIndex.Find(storeIndex, p.Name);
        if (entry is null)
        {
            p.Problems.Add("Not in the shared brain store: it did not arrive through Export to repo (or the store entry was removed).");
        }
        else
        {
            p.StoreName = entry.Name;
            p.StoreStatus = entry.Status;
            p.StorePublished = storePublished?.GetValueOrDefault(entry.Name);
            if (!string.Equals(entry.PolicySha256, p.PolicySha256, StringComparison.OrdinalIgnoreCase))
                p.Problems.Add($"The store's {entry.Name} has a different policy hash: this copy is out of date.");
            if (entry.Status == "legacy")
                p.Problems.Add("Legacy brain: every loader refuses it, so it should be removed from the app.");
        }

        if (p.Creature.Length > 0)
        {
            if (!app.Models.Any(m => m.Id == p.Creature))
                p.Problems.Add($"Its model {p.Creature} is not pinned in {app.Repo}'s contracts.lock.json.");
            var current = CurrentContract(uniteDir, p.Creature, contracts);
            if (current is null)
                p.Problems.Add($"Its model {p.Creature} has no contract in PoPunkouterSoftware (removed?).");
            else if (sidecarInterface is { Length: > 0 } && !Same(current.Interface, sidecarInterface))
                p.Problems.Add($"Trained against an older {p.Creature} interface: retrain or remove it.");
        }

        ReadTrainLog(Path.Combine(dir, "train_log.csv"), p);
        return p;
    }

    private static void ReadTrainLog(string path, DeployedPackageDto p)
    {
        if (!File.Exists(path))
            return;
        try
        {
            string? header = null, last = null;
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                if (header is null)
                    header = line;
                else
                    last = line;
            }

            if (header is null || last is null)
                return;
            var cols = header.Split(',');
            var vals = last.Split(',');
            string? Col(string name)
            {
                var i = Array.IndexOf(cols, name);
                return i >= 0 && i < vals.Length ? vals[i] : null;
            }

            if (int.TryParse(Col("iter"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var iter))
                p.TrainIterations = iter;
            if (long.TryParse(Col("env_steps"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var steps))
                p.TrainEnvSteps = steps;
            if (double.TryParse(Col("mean_return"), NumberStyles.Float, CultureInfo.InvariantCulture, out var ret))
                p.FinalMeanReturn = ret;
        }
        catch (IOException)
        {
            // A locked or half-written log just leaves the training columns empty.
        }
    }

    private static void ScanStrayFiles(DeployedAppDto app, string repoDir)
    {
        var brains = Path.GetFullPath(Path.Combine(repoDir, "unite", "brains")) + Path.DirectorySeparatorChar;
        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((repoDir, 0));
        var found = new List<DeployedStrayFileDto>();
        while (stack.Count > 0)
        {
            var (dir, depth) = stack.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    if (!ModelExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                        continue;
                    if (Path.GetFullPath(file).StartsWith(brains, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (found.Count >= MaxStrayFiles)
                    {
                        app.StrayFilesTruncated = true;
                        break;
                    }

                    var info = new FileInfo(file);
                    found.Add(new DeployedStrayFileDto
                    {
                        Path = Path.GetRelativePath(repoDir, file).Replace('\\', '/'),
                        Bytes = info.Length,
                        Modified = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                    });
                }

                if (depth >= MaxStrayDepth || app.StrayFilesTruncated)
                    continue;
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (name.StartsWith('.') || SkipDirs.Contains(name) || name.StartsWith("venv", StringComparison.OrdinalIgnoreCase))
                        continue;
                    stack.Push((sub, depth + 1));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Skip folders we cannot read.
            }
        }

        app.StrayFiles = [.. found.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)];
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static bool Same(string? a, string? b) =>
        !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the contract has no such hash, or the pin carries the same one.</summary>
    private static bool Agrees(string? contract, string? pin) => string.IsNullOrEmpty(contract) || Same(contract, pin);

    private static JsonDocument? TryParse(string path)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            return JsonDocument.Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static bool? Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean() : null;
}
