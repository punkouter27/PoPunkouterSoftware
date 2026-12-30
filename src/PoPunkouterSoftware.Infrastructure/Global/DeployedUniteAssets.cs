using System.Text.Json;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Which UNITE models (creatures) and published brains are currently deployed into sibling UNITE apps
/// (the Unreal apps and PoRobotTrain, discovered beside this repo via <see cref="BrainExportTargets.Discover"/>).
/// Delete actions keep ONLY models and brains deployed to another app (owner, 2026-12-08).
/// </summary>
public sealed class DeployedUniteAssets
{
    private readonly Dictionary<string, SortedSet<string>> _models = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, int>> _modelVersions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SortedSet<string>> _brainShas = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SortedSet<string>> _brainNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, string>> _appBrainShas = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, int>> _appBrainVersions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, int>> _appSkillVersions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _appRawShas = new(StringComparer.Ordinal);

    /// <summary>How many sibling UNITE app folders were found beside this repo.</summary>
    public int AppsScanned { get; private set; }

    /// <summary>Sibling apps that reference <paramref name="creatureId"/> in their lock file, brain folder or registry.</summary>
    public IReadOnlyList<string> AppsUsingModel(string? creatureId) =>
        !string.IsNullOrWhiteSpace(creatureId) && _models.TryGetValue(creatureId, out var apps)
            ? [.. apps]
            : [];

    /// <summary>True when at least one sibling UNITE app deploys <paramref name="creatureId"/>.</summary>
    public bool IsModelDeployed(string? creatureId) => AppsUsingModel(creatureId).Count > 0;

    /// <summary>Per-repo deployed model version (v1, v2, ...) read from each repo's <c>unite/deployed.json</c>.</summary>
    public Dictionary<string, int> DeployedModelVersions(string? creatureId)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(creatureId))
            return result;
        foreach (var repo in AppsUsingModel(creatureId))
        {
            if (_modelVersions.TryGetValue(creatureId, out var map) && map.TryGetValue(repo, out var ver) && ver > 0)
                result[repo] = ver;
            else
                result[repo] = 1;
        }
        return result;
    }

    /// <summary>Per-repo highest deployed behavior/brain version for a creature's skill or brain name.</summary>
    public Dictionary<string, int> DeployedBehaviorVersions(string? creatureId, string? skill, string? brainName, string? policySha256 = null)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        var repos = new SortedSet<string>(AppsUsingBrain(policySha256, brainName), StringComparer.Ordinal);
        var skillKey = !string.IsNullOrWhiteSpace(creatureId) && !string.IsNullOrWhiteSpace(skill)
            ? $"{creatureId.Trim()}__{skill.Trim()}"
            : null;
        if (skillKey is not null)
        {
            foreach (var (repo, bySkill) in _appSkillVersions)
            {
                if (bySkill.ContainsKey(skillKey))
                    repos.Add(repo);
            }
        }
        var trimmedName = brainName?.Trim() ?? "";
        foreach (var repo in repos)
        {
            var ver = 0;
            if (trimmedName.Length > 0 && _appBrainVersions.TryGetValue(repo, out var byName) && byName.TryGetValue(trimmedName, out var bv))
                ver = Math.Max(ver, bv);
            if (skillKey is not null && _appSkillVersions.TryGetValue(repo, out var bySkill) && bySkill.TryGetValue(skillKey, out var sv))
                ver = Math.Max(ver, sv);
            if (ver <= 0 && trimmedName.Length > 0)
                ver = BrainRegistry.ParseVersion(trimmedName);
            result[repo] = ver > 0 ? ver : 1;
        }
        return result;
    }

    /// <summary>Sibling apps that deploy the brain identified by <paramref name="policySha256"/> or <paramref name="name"/>.</summary>
    public IReadOnlyList<string> AppsUsingBrain(string? policySha256, string? name)
    {
        var apps = new SortedSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(policySha256) && _brainShas.TryGetValue(policySha256.Trim(), out var bySha))
            apps.UnionWith(bySha);
        if (!string.IsNullOrWhiteSpace(name) && _brainNames.TryGetValue(name.Trim(), out var byName))
            apps.UnionWith(byName);
        return [.. apps];
    }

    /// <summary>True when at least one sibling UNITE app deploys the brain.</summary>
    public bool IsBrainDeployed(string? policySha256, string? name) => AppsUsingBrain(policySha256, name).Count > 0;

    /// <summary>Per-repo deployed policy SHA-256 for the brain (empty string when the repo references the brain name without a known SHA).</summary>
    public Dictionary<string, string> DeployedBrainShas(string? policySha256, string? name)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var trimmedSha = policySha256?.Trim() ?? "";
        var trimmedName = name?.Trim() ?? "";
        foreach (var repo in AppsUsingBrain(policySha256, name))
        {
            if (trimmedSha.Length > 0 && _appRawShas.TryGetValue(repo, out var shas) && shas.Contains(trimmedSha))
                result[repo] = trimmedSha;
            else if (trimmedName.Length > 0 && _appBrainShas.TryGetValue(repo, out var byName) && byName.TryGetValue(trimmedName, out var repoSha))
                result[repo] = repoSha;
            else
                result[repo] = "";
        }
        return result;
    }

    /// <summary>
    /// Merges remote GitHub repo metadata (<c>contracts.lock.json</c>, <c>agents/registry.json</c>, <c>unite/deployed.json</c>)
    /// without incrementing <see cref="AppsScanned"/> (which remains strictly the local sibling repo count).
    /// </summary>
    public void MergeRemoteAppFiles(string repo, string? contractsLockJson = null, string? registryJson = null, string? deployedJson = null)
    {
        if (string.IsNullOrWhiteSpace(repo))
            return;
        if (contractsLockJson is not null)
        {
            foreach (var id in ParseLockCreatures(contractsLockJson))
                Add(_models, id, repo);
        }
        if (registryJson is not null)
        {
            foreach (var (name, sha, creature, skill, version) in ParseRegistryFull(registryJson))
                RecordBrain(repo, name, sha, creature, skill, version);
        }
        if (deployedJson is not null)
        {
            foreach (var (modelId, modelVersion, brains, brainVersions) in ParseDeployedJsonFull(deployedJson))
            {
                Add(_models, modelId, repo);
                RecordModelVersion(modelId, repo, modelVersion);
                foreach (var b in brains)
                {
                    Add(_brainNames, b, repo);
                    var bv = brainVersions.TryGetValue(b, out var v) && v > 0 ? v : BrainRegistry.ParseVersion(b);
                    RecordAppBrainVersion(repo, b, bv);
                }
            }
        }
    }

    /// <summary>
    /// Merges successful, non-dry-run export records from <c>UniteEvents</c> so GitHub-pushed packs show as deployed
    /// without requiring a local sibling <c>git pull</c>. Does not increment <see cref="AppsScanned"/>.
    /// </summary>
    public void AddExportEvents(IEnumerable<UniteHistoryEntryDto>? events)
    {
        if (events is null)
            return;
        foreach (var entry in events)
        {
            if (entry is null
                || !string.Equals(entry.Kind, HistoryKinds.Export, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(entry.Outcome, HistoryOutcomes.Ok, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (entry.Action.Contains("dry-run", StringComparison.OrdinalIgnoreCase)
                || entry.Details.Any(d => d.Contains("dry-run", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var repo = "";
            var model = "";
            var brainNames = new List<string>();
            var shas = new List<string>();
            foreach (var rawLine in entry.Details)
            {
                var line = rawLine?.Trim() ?? "";
                if (line.StartsWith("Repo:", StringComparison.OrdinalIgnoreCase))
                {
                    repo = line["Repo:".Length..].Trim();
                }
                else if (line.StartsWith("Model:", StringComparison.OrdinalIgnoreCase))
                {
                    model = line["Model:".Length..].Trim();
                }
                else if (line.StartsWith("Brains:", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var part in line["Brains:".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var trimmed = part.Trim();
                        if (trimmed.Length > 0)
                            brainNames.Add(trimmed);
                    }
                }
                else if (line.StartsWith("Brain:", StringComparison.OrdinalIgnoreCase))
                {
                    var brainVal = line["Brain:".Length..].Trim();
                    var paren = brainVal.IndexOf(" (", StringComparison.Ordinal);
                    if (paren > 0)
                        brainVal = brainVal[..paren].Trim();
                    if (brainVal.Length > 0)
                        brainNames.Add(brainVal);
                }
                else if (line.StartsWith("SHA-256:", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var part in line["SHA-256:".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var trimmed = part.Trim();
                        if (trimmed.Length > 0)
                            shas.Add(trimmed);
                    }
                }
            }

            if (repo.Length == 0 && !string.IsNullOrWhiteSpace(entry.Key))
            {
                var parts = entry.Key.Split(':');
                if (parts.Length >= 4 && parts[0].Equals("export", StringComparison.OrdinalIgnoreCase)
                    && (parts[1].Equals("pack", StringComparison.OrdinalIgnoreCase) || parts[1].Equals("repo", StringComparison.OrdinalIgnoreCase)))
                {
                    repo = parts[2].Trim();
                }
            }
            if (repo.Length == 0)
                continue;

            if (model.Length == 0)
                model = entry.Creature?.Trim() ?? "";
            if (model.Length > 0)
                Add(_models, model, repo);

            foreach (var sha in shas)
                RecordSha(repo, sha);
            for (var i = 0; i < brainNames.Count; i++)
            {
                var name = brainNames[i];
                Add(_brainNames, name, repo);
                if (shas.Count == brainNames.Count)
                    RecordAppBrainSha(repo, name, shas[i]);
                else if (shas.Count == 1 && brainNames.Count == 1)
                    RecordAppBrainSha(repo, name, shas[0]);
            }
        }
    }

    /// <summary>Scans every sibling UNITE app folder under <paramref name="workspaceRoot"/>.</summary>
    public static DeployedUniteAssets Scan(string? workspaceRoot)
    {
        var result = new DeployedUniteAssets();
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            return result;

        foreach (var target in BrainExportTargets.Discover(workspaceRoot))
        {
            var repoDir = Path.Combine(workspaceRoot, target.Repo);
            if (!Directory.Exists(repoDir) || !BrainExportTargets.IsUniteApp(target.Repo, repoDir))
                continue;

            result.AppsScanned++;
            result.ScanApp(target.Repo, repoDir, target);
        }

        return result;
    }

    /// <summary>Records one app's JSON payloads in memory (no I/O, for unit tests).</summary>
    public void AddAppFiles(string repo, string? contractsLockJson = null, string? registryJson = null,
        IEnumerable<(string FolderName, string? SidecarJson)>? brainPackages = null)
    {
        AppsScanned++;
        if (contractsLockJson is not null)
        {
            foreach (var id in ParseLockCreatures(contractsLockJson))
                Add(_models, id, repo);
        }

        if (registryJson is not null)
        {
            foreach (var (name, sha, creature) in ParseRegistry(registryJson))
                RecordBrain(repo, name, sha, creature);
        }

        if (brainPackages is not null)
        {
            foreach (var (folderName, sidecarJson) in brainPackages)
            {
                Add(_brainNames, folderName, repo);
                if (sidecarJson is null)
                    continue;
                var (policyName, sha, creature) = ParseSidecar(sidecarJson);
                RecordBrain(repo, policyName, sha, creature);
                if (!string.IsNullOrWhiteSpace(sha))
                    RecordAppBrainSha(repo, folderName, sha);
            }
        }
    }

    private void ScanApp(string repo, string repoDir, BrainExportTargets.Target target)
    {
        var lockPath = Path.Combine(repoDir, "contracts.lock.json");
        if (TryRead(lockPath) is { } lockJson)
        {
            foreach (var id in ParseLockCreatures(lockJson))
                Add(_models, id, repo);
        }

        var deployedPath = Path.Combine(repoDir, "unite", "deployed.json");
        if (TryRead(deployedPath) is { } deployedJson)
        {
            foreach (var (modelId, modelVersion, brains, brainVersions) in ParseDeployedJsonFull(deployedJson))
            {
                Add(_models, modelId, repo);
                RecordModelVersion(modelId, repo, modelVersion);
                foreach (var b in brains)
                {
                    Add(_brainNames, b, repo);
                    var bv = brainVersions.TryGetValue(b, out var v) && v > 0 ? v : BrainRegistry.ParseVersion(b);
                    RecordAppBrainVersion(repo, b, bv);
                }
            }
        }

        var registryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(repoDir, "agents", "registry.json"),
        };
        if (!string.IsNullOrWhiteSpace(target.Index))
            registryPaths.Add(Path.Combine(repoDir, target.Index.Replace('/', Path.DirectorySeparatorChar)));

        foreach (var regPath in registryPaths)
        {
            if (TryRead(regPath) is not { } regJson)
                continue;
            foreach (var (name, sha, creature, skill, version) in ParseRegistryFull(regJson))
                RecordBrain(repo, name, sha, creature, skill, version);
        }

        var brainsDir = Path.Combine(repoDir, target.Folder.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(brainsDir))
            return;

        foreach (var sub in Directory.EnumerateDirectories(brainsDir))
        {
            var folderName = Path.GetFileName(sub);
            Add(_brainNames, folderName, repo);
            RecordAppBrainVersion(repo, folderName, BrainRegistry.ParseVersion(folderName));
            foreach (var file in Directory.EnumerateFiles(sub, "*.json"))
            {
                if (file.EndsWith(".training.json", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (TryRead(file) is not { } sidecarJson)
                    continue;
                var (policyName, sha, creature, skill) = ParseSidecarFull(sidecarJson);
                var ver = BrainRegistry.ParseVersion(folderName);
                RecordBrain(repo, policyName, sha, creature, skill, ver);
                if (!string.IsNullOrWhiteSpace(sha))
                    RecordAppBrainSha(repo, folderName, sha);
            }
        }
    }

    /// <summary>Creature ids pinned in a <c>contracts.lock.json</c> (both <c>creatures[].id</c> and top-level <c>creature</c>).</summary>
    public static List<string> ParseLockCreatures(string json)
    {
        var ids = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return ids;

            if (Text(root, "creature") is { Length: > 0 } single)
                ids.Add(single);

            if (root.TryGetProperty("creatures", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in list.EnumerateArray())
                {
                    if (Text(entry, "id") is { Length: > 0 } id)
                        ids.Add(id);
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed lock file so one broken repo cannot block scanning the rest.
        }

        return ids;
    }

    /// <summary>Policies listed in a sibling app's <c>agents/registry.json</c>.</summary>
    public static List<(string Name, string Sha256, string Creature)> ParseRegistry(string json) =>
        [.. ParseRegistryFull(json).Select(x => (x.Name, x.Sha256, x.Creature))];

    public static List<(string Name, string Sha256, string Creature, string Skill, int Version)> ParseRegistryFull(string json)
    {
        var items = new List<(string, string, string, string, int)>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("policies", out var policies) || policies.ValueKind != JsonValueKind.Array)
                return items;

            foreach (var entry in policies.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    continue;
                var name = Text(entry, "name");
                var sha = Text(entry, "policy_sha256");
                if (sha.Length == 0)
                    sha = Text(entry, "sha256");
                var creature = Text(entry, "creature");
                var skill = Text(entry, "skill");
                var ver = IntProp(entry, "version");
                if (ver <= 0)
                    ver = BrainRegistry.ParseVersion(name);
                if (name.Length > 0 || sha.Length > 0 || creature.Length > 0)
                    items.Add((name, sha, creature, skill, ver));
            }
        }
        catch (JsonException)
        {
            // Ignore malformed registry.
        }

        return items;
    }

    /// <summary>Brain identity and creature read from a deployed sidecar <c>*.json</c> under <c>unite/brains/&lt;name&gt;/</c>.</summary>
    public static (string PolicyName, string Sha256, string Creature) ParseSidecar(string json)
    {
        var (n, s, c, _) = ParseSidecarFull(json);
        return (n, s, c);
    }

    public static (string PolicyName, string Sha256, string Creature, string Skill) ParseSidecarFull(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return ("", "", "", "");

            var sha = Text(root, "policy_sha256");
            if (sha.Length == 0)
                sha = Text(root, "sha256");
            return (Text(root, "policy_name"), sha, Text(root, "creature"), Text(root, "skill"));
        }
        catch (JsonException)
        {
            return ("", "", "", "");
        }
    }

    private static int IntProp(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)
            ? i
            : 0;

    private static string? TryRead(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Text(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()?.Trim() ?? ""
            : "";

    /// <summary>Models and their deployed brain names from a consumer repo's <c>unite/deployed.json</c>.</summary>
    public static List<(string ModelId, List<string> Brains)> ParseDeployedJson(string json) =>
        [.. ParseDeployedJsonFull(json).Select(x => (x.ModelId, x.Brains))];

    public static List<(string ModelId, int ModelVersion, List<string> Brains, Dictionary<string, int> BrainVersions)> ParseDeployedJsonFull(string json)
    {
        var items = new List<(string, int, List<string>, Dictionary<string, int>)>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Object)
            {
                return items;
            }

            foreach (var prop in models.EnumerateObject())
            {
                var brains = new List<string>();
                var brainVersions = new Dictionary<string, int>(StringComparer.Ordinal);
                var modelVersion = 1;
                if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    var mv = IntProp(prop.Value, "model_version");
                    var skinLv = IntProp(prop.Value, "skin_detail_level");
                    modelVersion = Math.Max(1, Math.Max(mv, 1 + skinLv));
                    if (prop.Value.TryGetProperty("brains", out var list) && list.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var b in list.EnumerateArray())
                        {
                            if (b.ValueKind == JsonValueKind.String && b.GetString()?.Trim() is { Length: > 0 } brainName)
                                brains.Add(brainName);
                        }
                    }
                    if (prop.Value.TryGetProperty("brain_versions", out var bvObj) && bvObj.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var bp in bvObj.EnumerateObject())
                        {
                            if (bp.Value.ValueKind == JsonValueKind.Number && bp.Value.TryGetInt32(out var v) && v > 0)
                                brainVersions[bp.Name] = v;
                        }
                    }
                }
                items.Add((prop.Name, modelVersion, brains, brainVersions));
            }
        }
        catch (JsonException)
        {
            // Ignore malformed deployed.json.
        }

        return items;
    }

    private void RecordModelVersion(string modelId, string repo, int version)
    {
        if (string.IsNullOrWhiteSpace(modelId) || string.IsNullOrWhiteSpace(repo) || version <= 0)
            return;
        if (!_modelVersions.TryGetValue(modelId, out var map))
            _modelVersions[modelId] = map = new Dictionary<string, int>(StringComparer.Ordinal);
        map[repo] = map.TryGetValue(repo, out var existing) ? Math.Max(existing, version) : version;
    }

    private void RecordAppBrainVersion(string repo, string brainName, int version)
    {
        if (string.IsNullOrWhiteSpace(repo) || string.IsNullOrWhiteSpace(brainName) || version <= 0)
            return;
        if (!_appBrainVersions.TryGetValue(repo, out var map))
            _appBrainVersions[repo] = map = new Dictionary<string, int>(StringComparer.Ordinal);
        map[brainName] = map.TryGetValue(brainName, out var existing) ? Math.Max(existing, version) : version;
    }

    private void RecordAppSkillVersion(string repo, string creature, string skill, int version)
    {
        if (string.IsNullOrWhiteSpace(repo) || string.IsNullOrWhiteSpace(creature) || string.IsNullOrWhiteSpace(skill) || version <= 0)
            return;
        var key = $"{creature.Trim()}__{skill.Trim()}";
        if (!_appSkillVersions.TryGetValue(repo, out var map))
            _appSkillVersions[repo] = map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        map[key] = map.TryGetValue(key, out var existing) ? Math.Max(existing, version) : version;
    }

    private void RecordBrain(string repo, string? name, string? sha, string? creature, string? skill = null, int version = 0)
    {
        Add(_brainNames, name, repo);
        Add(_models, creature, repo);
        var ver = version > 0 ? version : BrainRegistry.ParseVersion(name);
        if (!string.IsNullOrWhiteSpace(name))
            RecordAppBrainVersion(repo, name, ver);
        if (!string.IsNullOrWhiteSpace(creature) && !string.IsNullOrWhiteSpace(skill))
            RecordAppSkillVersion(repo, creature, skill, ver);
        if (!string.IsNullOrWhiteSpace(sha))
        {
            RecordSha(repo, sha);
            if (!string.IsNullOrWhiteSpace(name))
                RecordAppBrainSha(repo, name, sha);
        }
    }

    private void RecordSha(string repo, string sha)
    {
        var trimmed = sha.Trim();
        if (trimmed.Length == 0)
            return;
        Add(_brainShas, trimmed, repo);
        if (!_appRawShas.TryGetValue(repo, out var set))
            _appRawShas[repo] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        set.Add(trimmed);
    }

    private void RecordAppBrainSha(string repo, string brainName, string sha)
    {
        var trimmedName = brainName.Trim();
        var trimmedSha = sha.Trim();
        if (trimmedName.Length == 0 || trimmedSha.Length == 0)
            return;
        if (!_appBrainShas.TryGetValue(repo, out var map))
            _appBrainShas[repo] = map = new Dictionary<string, string>(StringComparer.Ordinal);
        map[trimmedName] = trimmedSha;
    }

    private static void Add(Dictionary<string, SortedSet<string>> map, string? key, string repo)
    {
        if (string.IsNullOrWhiteSpace(key))
            return;
        if (!map.TryGetValue(key, out var set))
            map[key] = set = new SortedSet<string>(StringComparer.Ordinal);
        set.Add(repo);
    }
}
