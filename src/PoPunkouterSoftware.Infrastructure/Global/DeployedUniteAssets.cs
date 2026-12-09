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
    private readonly Dictionary<string, SortedSet<string>> _brainShas = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SortedSet<string>> _brainNames = new(StringComparer.Ordinal);

    /// <summary>How many sibling UNITE app folders were found beside this repo.</summary>
    public int AppsScanned { get; private set; }

    /// <summary>Sibling apps that reference <paramref name="creatureId"/> in their lock file, brain folder or registry.</summary>
    public IReadOnlyList<string> AppsUsingModel(string? creatureId) =>
        !string.IsNullOrWhiteSpace(creatureId) && _models.TryGetValue(creatureId, out var apps)
            ? [.. apps]
            : [];

    /// <summary>True when at least one sibling UNITE app deploys <paramref name="creatureId"/>.</summary>
    public bool IsModelDeployed(string? creatureId) => AppsUsingModel(creatureId).Count > 0;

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
            {
                Add(_brainNames, name, repo);
                Add(_brainShas, sha, repo);
                Add(_models, creature, repo);
            }
        }

        if (brainPackages is not null)
        {
            foreach (var (folderName, sidecarJson) in brainPackages)
            {
                Add(_brainNames, folderName, repo);
                if (sidecarJson is null)
                    continue;
                var (policyName, sha, creature) = ParseSidecar(sidecarJson);
                Add(_brainNames, policyName, repo);
                Add(_brainShas, sha, repo);
                Add(_models, creature, repo);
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
            foreach (var (name, sha, creature) in ParseRegistry(regJson))
            {
                Add(_brainNames, name, repo);
                Add(_brainShas, sha, repo);
                Add(_models, creature, repo);
            }
        }

        var brainsDir = Path.Combine(repoDir, target.Folder.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(brainsDir))
            return;

        foreach (var sub in Directory.EnumerateDirectories(brainsDir))
        {
            var folderName = Path.GetFileName(sub);
            Add(_brainNames, folderName, repo);
            foreach (var file in Directory.EnumerateFiles(sub, "*.json"))
            {
                if (file.EndsWith(".training.json", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (TryRead(file) is not { } sidecarJson)
                    continue;
                var (policyName, sha, creature) = ParseSidecar(sidecarJson);
                Add(_brainNames, policyName, repo);
                Add(_brainShas, sha, repo);
                Add(_models, creature, repo);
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
    public static List<(string Name, string Sha256, string Creature)> ParseRegistry(string json)
    {
        var items = new List<(string, string, string)>();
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
                if (name.Length > 0 || sha.Length > 0 || creature.Length > 0)
                    items.Add((name, sha, creature));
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
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return ("", "", "");

            var sha = Text(root, "policy_sha256");
            if (sha.Length == 0)
                sha = Text(root, "sha256");
            return (Text(root, "policy_name"), sha, Text(root, "creature"));
        }
        catch (JsonException)
        {
            return ("", "", "");
        }
    }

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

    private static void Add(Dictionary<string, SortedSet<string>> map, string? key, string repo)
    {
        if (string.IsNullOrWhiteSpace(key))
            return;
        if (!map.TryGetValue(key, out var set))
            map[key] = set = new SortedSet<string>(StringComparer.Ordinal);
        set.Add(repo);
    }
}
