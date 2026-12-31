using System.Globalization;
using System.Text.Json;
using Azure.Core;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Manages The Playground's standalone extra copy of finished UNITE models and brains (<c>manifest.json</c>,
/// <c>models/&lt;id&gt;/…</c>, <c>brains/&lt;name&gt;/…</c>) in <see cref="IPlaygroundFiles"/>: the blob container
/// <c>playground</c> on the site's account in Azure, a folder under <c>App_Data/global/playground/</c> otherwise.
/// A brain gets there when its behaviour is marked Complete (the complete endpoint calls <see cref="ExportBrainAsync"/>,
/// owner 2026-12-10), by <b>Add to the Playground</b> on a published brain (the same call), or by
/// <see cref="SyncAllAsync"/>. Once copied, The Playground serves it from its own copy even if the original creature or
/// brain is later removed or edited.
/// </summary>
public sealed class PlaygroundStore(
    IWebHostEnvironment env,
    IConfiguration config,
    TokenCredential credential,
    GlobalDataStore data,
    UniteBrainStore brainStore,
    UniteCloudCreatures cloudModels,
    LocalTrainingService local,
    TimeProvider clock,
    ILogger<PlaygroundStore> logger) : IDisposable
{
    private const string Manifest = "manifest.json";
    private static readonly string[] PackageFiles = ["scene.xml", "creature.xml", "contract.json", "skin.glb"];

    private static readonly TimeSpan NamesTtl = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private IPlaygroundFiles? _files;
    private (DateTimeOffset At, HashSet<string> Names)? _names;
    private readonly HashSet<string> _unresolvableBrains = new(StringComparer.OrdinalIgnoreCase);

    public void Dispose() => _gate.Dispose();

    /// <summary>The disk folder used when the store is not blob (tests, a PC without Azure).</summary>
    public string RootDir => Path.Combine(env.ContentRootPath, "App_Data", "global", "playground");

    /// <summary>The store in use (chosen once, from configuration).</summary>
    public IPlaygroundFiles Files => _files ??= PlaygroundFiles.Create(config, credential, RootDir);

    /// <summary>Reads the current Playground manifest, auto-syncing any newly finished models and behaviors.</summary>
    public async Task<PlaygroundManifestDto> GetManifestAsync(CancellationToken ct = default)
    {
        var existing = await ReadManifestAsync(ct);
        if (existing.Brains.Count > 0 && !HasMissingFinishedBrains(existing))
            return existing;

        var synced = await SyncAllAsync(clearUnresolvable: false, ct);
        return synced.Manifest;
    }

    private bool HasMissingFinishedBrains(PlaygroundManifestDto manifest)
    {
        var have = manifest.Brains.Select(b => b.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var creature in data.LoadUniteGallery().Creatures)
        {
            if (!GlobalUniteGalleryEndpoints.CreatureId().IsMatch(creature.Id))
                continue;
            foreach (var brain in creature.Brains)
            {
                if (IsFinishedBrain(brain.Name, brain.PolicySha256, brain.Status)
                    && !have.Contains(brain.Name)
                    && !_unresolvableBrains.Contains(brain.Name))
                    return true;
            }
        }

        foreach (var brain in data.LoadBrains().Brains)
        {
            if (GlobalUniteGalleryEndpoints.CreatureId().IsMatch(brain.Creature)
                && IsFinishedBrain(brain.Name, brain.PolicySha256, brain.Status)
                && !have.Contains(brain.Name)
                && !_unresolvableBrains.Contains(brain.Name))
                return true;
        }

        return false;
    }

    private static bool IsFinishedBrain(string? name, string? sha, string? status) =>
        !string.IsNullOrWhiteSpace(name)
        && !string.IsNullOrWhiteSpace(sha)
        && SanitizeName(name) == name
        && !string.Equals(status, "legacy", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The names of the brains that have a copy here, for UNITE Home's "In the Playground" mark. Never syncs, and is
    /// remembered for a minute (and refreshed by every write), so the inventory does not read the manifest on each load.
    /// </summary>
    public async Task<IReadOnlySet<string>> BrainNamesAsync(CancellationToken ct = default)
    {
        if (_names is { } cached && clock.GetUtcNow() - cached.At < NamesTtl)
            return cached.Names;
        var manifest = await ReadManifestAsync(ct);
        return Remember(manifest);
    }

    private HashSet<string> Remember(PlaygroundManifestDto manifest)
    {
        var names = manifest.Brains.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
        _names = (clock.GetUtcNow(), names);
        return names;
    }

    /// <summary>
    /// Copies all finished published brains (from both the gallery and the live brain store) and their creature models into
    /// the Playground's store, while preserving any previously copied Playground models/brains that no longer exist upstream.
    /// A model already in the store is not copied again (Export to Playground refreshes it).
    /// </summary>
    public Task<PlaygroundSyncResponseDto> SyncAllAsync(CancellationToken ct = default) =>
        SyncAllAsync(clearUnresolvable: true, ct);

    private async Task<PlaygroundSyncResponseDto> SyncAllAsync(bool clearUnresolvable, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (clearUnresolvable)
                _unresolvableBrains.Clear();

            var manifest = await ReadManifestAsync(ct);
            var modelsById = manifest.Models.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
            var brainsByName = manifest.Brains.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);
            var now = Now();

            var modelsCopied = 0;
            var brainsCopied = 0;
            var skipped = 0;
            var galleryCreatures = data.LoadUniteGallery().Creatures;
            var galleryByCreature = galleryCreatures
                .Where(c => !string.IsNullOrWhiteSpace(c.Id))
                .GroupBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            foreach (var creature in galleryCreatures)
            {
                if (!GlobalUniteGalleryEndpoints.CreatureId().IsMatch(creature.Id))
                    continue;

                if (!modelsById.ContainsKey(creature.Id) && await CopyModelAsync(creature.Id, creature, now, ct) is { } copiedModel)
                {
                    modelsById[creature.Id] = copiedModel;
                    modelsCopied++;
                }

                foreach (var brain in creature.Brains)
                {
                    if (!IsFinishedBrain(brain.Name, brain.PolicySha256, brain.Status))
                        continue;

                    if (!await Files.ExistsAsync(BrainPath(brain.Name, "policy.onnx"), ct))
                    {
                        var (onnx, sidecar) = await ResolveBrainBytesAsync(brain.Name, brain.PolicySha256,
                            UniteBrainStore.BlobName(brain.Blob, brain.OnnxFile), UniteBrainStore.BlobName(brain.Blob, brain.SidecarFile), ct);
                        if (onnx is null || sidecar is null)
                        {
                            _unresolvableBrains.Add(brain.Name);
                            skipped++;
                            continue;
                        }
                        await Files.WriteAsync(BrainPath(brain.Name, "policy.json"), sidecar, ct);
                        await Files.WriteAsync(BrainPath(brain.Name, "policy.onnx"), onnx, ct);
                        brainsCopied++;
                    }

                    if (modelsById.ContainsKey(creature.Id))
                    {
                        _unresolvableBrains.Remove(brain.Name);
                        brainsByName[brain.Name] = new PlaygroundBrainDto
                        {
                            Name = brain.Name,
                            CreatureId = creature.Id,
                            Skill = string.IsNullOrWhiteSpace(brain.Skill) ? "stand" : brain.Skill,
                            Status = string.IsNullOrWhiteSpace(brain.Status) ? "release" : brain.Status,
                            Portable = brain.Portable,
                            PolicySha256 = brain.PolicySha256,
                            Published = brain.Published ?? "",
                            CopiedAtUtc = brainsByName.TryGetValue(brain.Name, out var prev) ? prev.CopiedAtUtc : now,
                            CornersPassed = brain.Corners?.Values.Count(c => c.Pass) ?? 0,
                            CornersTotal = brain.Corners?.Count ?? 0,
                        };
                    }
                    else
                    {
                        _unresolvableBrains.Add(brain.Name);
                    }
                }
            }

            // Also include any newly published non-legacy brains from the shared brain store not yet in the gallery snapshot.
            foreach (var brain in data.LoadBrains().Brains)
            {
                if (!GlobalUniteGalleryEndpoints.CreatureId().IsMatch(brain.Creature)
                    || !IsFinishedBrain(brain.Name, brain.PolicySha256, brain.Status))
                    continue;
                if (brainsByName.ContainsKey(brain.Name) && modelsById.ContainsKey(brain.Creature))
                    continue;

                galleryByCreature.TryGetValue(brain.Creature, out var galleryCreature);
                if (!modelsById.ContainsKey(brain.Creature) && await CopyModelAsync(brain.Creature, galleryCreature, now, ct) is { } copiedModel)
                {
                    modelsById[brain.Creature] = copiedModel;
                    modelsCopied++;
                }

                if (!modelsById.ContainsKey(brain.Creature))
                {
                    _unresolvableBrains.Add(brain.Name);
                    skipped++;
                    continue;
                }

                if (!await Files.ExistsAsync(BrainPath(brain.Name, "policy.onnx"), ct))
                {
                    var folder = $"stpobrains/{UniteBrainStore.ContainerName}/{brain.Creature}/{brain.PolicySha256}/";
                    var onnxFile = brain.Files.FirstOrDefault(f => f.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)) ?? "policy.onnx";
                    var sidecarFile = brain.Files.FirstOrDefault(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                                                                      && !f.EndsWith(".training.json", StringComparison.OrdinalIgnoreCase)) ?? "policy.json";
                    var (onnx, sidecar) = await ResolveBrainBytesAsync(brain.Name, brain.PolicySha256,
                        UniteBrainStore.BlobName(folder, onnxFile), UniteBrainStore.BlobName(folder, sidecarFile), ct);
                    if (onnx is null || sidecar is null)
                    {
                        _unresolvableBrains.Add(brain.Name);
                        skipped++;
                        continue;
                    }
                    await Files.WriteAsync(BrainPath(brain.Name, "policy.json"), sidecar, ct);
                    await Files.WriteAsync(BrainPath(brain.Name, "policy.onnx"), onnx, ct);
                    brainsCopied++;
                }

                _unresolvableBrains.Remove(brain.Name);
                brainsByName[brain.Name] = new PlaygroundBrainDto
                {
                    Name = brain.Name,
                    CreatureId = brain.Creature,
                    Skill = string.IsNullOrWhiteSpace(brain.Skill) ? "stand" : brain.Skill,
                    Status = string.IsNullOrWhiteSpace(brain.Status) ? "release" : brain.Status,
                    Portable = brain.Portable,
                    PolicySha256 = brain.PolicySha256,
                    Published = brain.Published ?? now[..10],
                    CopiedAtUtc = brainsByName.TryGetValue(brain.Name, out var prev) ? prev.CopiedAtUtc : now,
                    CornersPassed = brain.CornersPassed ?? 0,
                    CornersTotal = brain.CornersTotal ?? 0,
                };
            }

            manifest.SyncedAtUtc = now;
            manifest.Models = [.. modelsById.Values.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)];
            manifest.Brains = [.. brainsByName.Values
                .Where(b => modelsById.ContainsKey(b.CreatureId))
                .OrderBy(b => b.CreatureId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase)];

            await WriteManifestAsync(manifest, ct);
            var msg = $"The Playground now holds {manifest.Models.Count} model(s) and {manifest.Brains.Count} brain(s)" +
                (brainsCopied > 0 ? $" (+{brainsCopied} newly copied)" : "") +
                (skipped > 0 ? $" ({skipped} could not be read)" : "") + ".";
            return new PlaygroundSyncResponseDto
            {
                Ok = true,
                ModelsCopied = modelsCopied,
                BrainsCopied = brainsCopied,
                Skipped = skipped,
                Message = msg,
                Manifest = manifest,
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Export to Playground: copies one published brain (from the shared brain store, by hash) and its creature's model
    /// (the repo's package or a cloud model's) into the Playground's store, replacing an older copy of either.
    /// </summary>
    public async Task<PlaygroundSyncResponseDto> ExportBrainAsync(string brainName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(brainName) || SanitizeName(brainName) != brainName)
            return Refused("That is not a brain name.");
        var brain = data.LoadBrains().Brains
                        .FirstOrDefault(b => string.Equals(b.Name, brainName, StringComparison.Ordinal))
                    ?? SandboxBrain(brainName);
        if (brain is null)
            return Refused($"{brainName} is not in the shared brain store: mark it Complete first.");
        if (!GlobalUniteGalleryEndpoints.CreatureId().IsMatch(brain.Creature))
            return Refused($"{brainName} names no known creature.");

        // brains.py publish keeps a brain in stpobrains/brains/<creature>/<sha>/ under the file names in its entry.
        var folder = $"stpobrains/{UniteBrainStore.ContainerName}/{brain.Creature}/{brain.PolicySha256}/";
        var onnxFile = brain.Files.FirstOrDefault(f => f.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)) ?? "policy.onnx";
        var sidecarFile = brain.Files.FirstOrDefault(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                                                          && !f.EndsWith(".training.json", StringComparison.OrdinalIgnoreCase)) ?? "policy.json";
        var cardFile = brain.Files.FirstOrDefault(f => f.EndsWith(".training.json", StringComparison.OrdinalIgnoreCase));

        await _gate.WaitAsync(ct);
        try
        {
            var gallery = data.LoadUniteGallery().Creatures
                .FirstOrDefault(c => string.Equals(c.Id, brain.Creature, StringComparison.OrdinalIgnoreCase));
            var now = Now();
            var model = await CopyModelAsync(brain.Creature, gallery, now, ct);
            if (model is null)
                return Refused($"The model {brain.Creature} could not be read (its scene and runtime are needed).");

            var (onnx, sidecar) = await ResolveBrainBytesAsync(brain.Name, brain.PolicySha256,
                UniteBrainStore.BlobName(folder, onnxFile), UniteBrainStore.BlobName(folder, sidecarFile), ct);
            if (onnx is null || sidecar is null)
                return Refused($"{brainName} could not be read from the shared brain store (or it does not match its hash).");

            await Files.WriteAsync(BrainPath(brain.Name, "policy.json"), sidecar, ct);
            if (UniteBrainStore.BlobName(folder, cardFile) is { } cardBlob && await brainStore.GetAsync(cardBlob, ct) is { } card)
                await Files.WriteAsync(BrainPath(brain.Name, "policy.training.json"), card, ct);
            await Files.WriteAsync(BrainPath(brain.Name, "policy.onnx"), onnx, ct);

            var manifest = await ReadManifestAsync(ct);
            manifest.Models.RemoveAll(m => string.Equals(m.Id, model.Id, StringComparison.OrdinalIgnoreCase));
            manifest.Models.Add(model);
            manifest.Models = [.. manifest.Models.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)];
            manifest.Brains.RemoveAll(b => string.Equals(b.Name, brain.Name, StringComparison.OrdinalIgnoreCase));
            manifest.Brains.Add(new PlaygroundBrainDto
            {
                Name = brain.Name,
                CreatureId = model.Id,
                Skill = string.IsNullOrWhiteSpace(brain.Skill) ? "stand" : brain.Skill,
                Status = string.IsNullOrWhiteSpace(brain.Status) ? "release" : brain.Status,
                Portable = brain.Portable,
                PolicySha256 = brain.PolicySha256,
                Published = brain.Published ?? now[..10],
                CopiedAtUtc = now,
                CornersPassed = brain.CornersPassed ?? 0,
                CornersTotal = brain.CornersTotal ?? 0,
            });
            manifest.Brains = [.. manifest.Brains
                .OrderBy(b => b.CreatureId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase)];
            manifest.SyncedAtUtc = now;
            _unresolvableBrains.Remove(brain.Name);
            await WriteManifestAsync(manifest, ct);
            logger.LogInformation("Exported brain {Brain} ({Creature}) to The Playground ({Where})", brain.Name, model.Id, Files.Where);
            return new PlaygroundSyncResponseDto
            {
                Ok = true,
                ModelsCopied = 1,
                BrainsCopied = 1,
                Message = $"{brain.Name} and the {model.Name} model are in The Playground.",
                Manifest = manifest,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or Azure.RequestFailedException)
        {
            logger.LogWarning(ex, "Could not export brain {Brain} to The Playground", brainName);
            return Refused($"{brainName} could not be written to The Playground's store.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Stages a trained candidate brain (e.g. from Quick smoke or an 8-Way RL Matrix run) straight into The Playground
    /// without waiting for a full release publish, so all 8 matrix variants can be watched side-by-side immediately.
    /// </summary>
    public async Task<PlaygroundSyncResponseDto> StageCandidateBrainAsync(
        string brainName,
        string creatureId,
        string skill,
        string label,
        string policySha256,
        byte[] onnx,
        byte[] sidecar,
        int cornersPassed,
        int cornersTotal,
        double? trainingDurationSeconds = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(brainName) || SanitizeName(brainName) != brainName)
            return Refused("That is not a valid Playground brain name.");
        if (!GlobalUniteGalleryEndpoints.CreatureId().IsMatch(creatureId))
            return Refused($"'{creatureId}' is not a known creature.");

        await _gate.WaitAsync(ct);
        try
        {
            var gallery = data.LoadUniteGallery().Creatures
                .FirstOrDefault(c => string.Equals(c.Id, creatureId, StringComparison.OrdinalIgnoreCase));
            var now = Now();
            var manifest = await ReadManifestAsync(ct);
            var model = manifest.Models.FirstOrDefault(m => string.Equals(m.Id, creatureId, StringComparison.OrdinalIgnoreCase))
                        ?? await CopyModelAsync(creatureId, gallery, now, ct);
            if (model is null)
                return Refused($"The model {creatureId} could not be read (its scene and runtime are needed).");

            await Files.WriteAsync(BrainPath(brainName, "policy.json"), sidecar, ct);
            await Files.WriteAsync(BrainPath(brainName, "policy.onnx"), onnx, ct);

            manifest.Models.RemoveAll(m => string.Equals(m.Id, model.Id, StringComparison.OrdinalIgnoreCase));
            manifest.Models.Add(model);
            manifest.Models = [.. manifest.Models.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)];
            manifest.Brains.RemoveAll(b => string.Equals(b.Name, brainName, StringComparison.OrdinalIgnoreCase));
            manifest.Brains.Add(new PlaygroundBrainDto
            {
                Name = brainName,
                Label = string.IsNullOrWhiteSpace(label) ? null : label.Trim(),
                CreatureId = model.Id,
                Skill = string.IsNullOrWhiteSpace(skill) ? "stand" : skill,
                Status = "candidate",
                Portable = false,
                PolicySha256 = policySha256,
                Published = now[..10],
                CopiedAtUtc = now,
                CornersPassed = cornersPassed,
                CornersTotal = cornersTotal,
                TrainingDurationSeconds = trainingDurationSeconds,
            });
            manifest.Brains = [.. manifest.Brains
                .OrderBy(b => b.CreatureId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase)];
            manifest.SyncedAtUtc = now;
            _unresolvableBrains.Remove(brainName);
            await WriteManifestAsync(manifest, ct);
            logger.LogInformation("Staged candidate brain {Brain} ({Creature}) in The Playground ({Where})", brainName, model.Id, Files.Where);
            return new PlaygroundSyncResponseDto
            {
                Ok = true,
                ModelsCopied = 1,
                BrainsCopied = 1,
                Message = $"{brainName} is staged in The Playground.",
                Manifest = manifest,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or Azure.RequestFailedException)
        {
            logger.LogWarning(ex, "Could not stage candidate brain {Brain} in The Playground", brainName);
            return Refused($"{brainName} could not be written to The Playground's store.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Remove from The Playground: drops one brain's copy, and its model's copy when no other copied brain uses that
    /// model. The original brain and model are not touched (a removed copy can be exported again).
    /// </summary>
    public async Task<PlaygroundSyncResponseDto> RemoveBrainAsync(string brainName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(brainName) || SanitizeName(brainName) != brainName)
            return Refused("That is not a brain name.");

        await _gate.WaitAsync(ct);
        try
        {
            var manifest = await ReadManifestAsync(ct);
            var brain = manifest.Brains.FirstOrDefault(b => string.Equals(b.Name, brainName, StringComparison.Ordinal));
            if (brain is null)
                return Refused($"{brainName} is not in The Playground.");

            manifest.Brains.Remove(brain);
            await Files.DeleteFolderAsync($"brains/{brain.Name}", ct);
            var modelGone = !manifest.Brains.Any(b => string.Equals(b.CreatureId, brain.CreatureId, StringComparison.OrdinalIgnoreCase));
            if (modelGone && GlobalUniteGalleryEndpoints.CreatureId().IsMatch(brain.CreatureId))
            {
                manifest.Models.RemoveAll(m => string.Equals(m.Id, brain.CreatureId, StringComparison.OrdinalIgnoreCase));
                await Files.DeleteFolderAsync($"models/{brain.CreatureId}", ct);
            }

            await WriteManifestAsync(manifest, ct);
            logger.LogInformation("Removed brain {Brain} from The Playground ({Where})", brain.Name, Files.Where);
            return new PlaygroundSyncResponseDto
            {
                Ok = true,
                Message = modelGone
                    ? $"{brain.Name} and its model {brain.CreatureId} were removed from The Playground."
                    : $"{brain.Name} was removed from The Playground.",
                Manifest = manifest,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or Azure.RequestFailedException)
        {
            logger.LogWarning(ex, "Could not remove brain {Brain} from The Playground", brainName);
            return Refused($"{brainName} could not be removed from The Playground's store.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A model file from the Playground's copy, or null (paths are matched by the endpoint's allow-list).</summary>
    public Task<byte[]?> ReadModelFileAsync(string creatureId, string relativePath, CancellationToken ct) =>
        GlobalUniteGalleryEndpoints.CreatureId().IsMatch(creatureId) && !relativePath.Contains("..", StringComparison.Ordinal)
            ? Files.ReadAsync($"models/{creatureId}/{relativePath}", ct)
            : Task.FromResult<byte[]?>(null);

    /// <summary>A brain's <c>onnx</c> or <c>sidecar</c> from the Playground's copy, or null.</summary>
    public Task<byte[]?> ReadBrainFileAsync(string brainName, string kind, CancellationToken ct)
    {
        var file = kind switch
        {
            "onnx" => "policy.onnx",
            "sidecar" => "policy.json",
            _ => null,
        };
        return file is null || string.IsNullOrWhiteSpace(brainName) || SanitizeName(brainName) != brainName
            ? Task.FromResult<byte[]?>(null)
            : Files.ReadAsync(BrainPath(brainName, file), ct);
    }

    /// <summary>
    /// Copies a creature's package, runtime and thumbnail into <c>models/&lt;id&gt;/</c>: from the repo copy (disk) when it
    /// has one, else from the cloud model store. Null when neither has its scene and runtime.
    /// </summary>
    private async Task<PlaygroundModelDto?> CopyModelAsync(string creatureId, GlobalUniteGalleryCreatureDto? galleryCreature, string now,
        CancellationToken ct)
    {
        var creaturesRoot = UnitePaths.CreaturesRoot(env.ContentRootPath);
        var galleryRoot = Path.Combine(env.ContentRootPath, "App_Data", "global", "unite_gallery");
        var srcDir = creaturesRoot is null ? null : Path.Combine(creaturesRoot, creatureId);
        var fromRepo = srcDir is not null && File.Exists(Path.Combine(srcDir, "scene.xml"));
        var runtimeName = $"{creatureId}.gen.js";

        async Task<byte[]?> Package(string path) =>
            fromRepo
                ? GlobalUniteGalleryEndpoints.Inside(srcDir!, path) is { } full && File.Exists(full) ? await File.ReadAllBytesAsync(full, ct) : null
                : await cloudModels.GetFileAsync(creatureId, "files", path, ct);

        async Task<byte[]?> Gallery(string path) =>
            GlobalUniteGalleryEndpoints.Inside(galleryRoot, path) is { } full && File.Exists(full)
                ? await File.ReadAllBytesAsync(full, ct)
                : await cloudModels.GetFileAsync(creatureId, "gallery", path, ct);

        var scene = await Package("scene.xml");
        var runtime = await Gallery($"runtime/{runtimeName}");
        if (scene is null || runtime is null)
            return null;

        var meshes = fromRepo
            ? Directory.Exists(Path.Combine(srcDir!, "meshes"))
                ? Directory.EnumerateFiles(Path.Combine(srcDir!, "meshes")).Select(f => $"meshes/{Path.GetFileName(f)}")
                : []
            : cloudModels.Current.Unite.FirstOrDefault(c => c.Id == creatureId)?.Files.Keys
                  .Where(k => k.StartsWith("meshes/", StringComparison.Ordinal)) ?? [];

        var dest = $"models/{creatureId}/";
        var files = new List<string>();
        string? skin = null;
        foreach (var name in PackageFiles)
        {
            var bytes = name == "scene.xml" ? scene : await Package(name);
            if (bytes is null)
                continue;
            await Files.WriteAsync(dest + name, bytes, ct);
            if (name == "skin.glb")
                skin = name;
            else
                files.Add(name);
        }
        // Skinned creatures render skin.glb and strip visual-only STLs in WASM, so skip copying meshes when skin.glb is present.
        if (skin is null)
        {
            foreach (var name in meshes.Where(m => PlaygroundEndpoints.PlaygroundModelFile().IsMatch(m)).Order(StringComparer.Ordinal))
            {
                if (await Package(name) is not { } bytes)
                    continue;
                await Files.WriteAsync(dest + name, bytes, ct);
                files.Add(name);
            }
        }
        await Files.WriteAsync(dest + runtimeName, runtime, ct);
        string? thumbName = null;
        if (await Gallery($"{creatureId}.webp") is { } webpThumb)
        {
            await Files.WriteAsync(dest + "thumb.webp", webpThumb, ct);
            thumbName = "thumb.webp";
        }
        else if (await Gallery($"{creatureId}.gif") is { } gifThumb)
        {
            await Files.WriteAsync(dest + "thumb.gif", gifThumb, ct);
            thumbName = "thumb.gif";
        }

        return new PlaygroundModelDto
        {
            Id = creatureId,
            Name = FriendlyModelName(creatureId),
            Kind = galleryCreature?.Kind ?? "creature",
            ControlDt = galleryCreature?.ControlDt is > 0 ? galleryCreature.ControlDt : 0.02,
            RuntimeFile = runtimeName,
            ThumbnailFile = thumbName,
            SkinFile = skin,
            Files = files,
            Termination = galleryCreature?.Termination,
            CopiedAtUtc = now,
        };
    }

    /// <summary>A published brain's .onnx and sidecar, hash-checked: a sibling deployed repo, the PC cache, then the store.</summary>
    private async Task<(byte[]? Onnx, byte[]? Sidecar)> ResolveBrainBytesAsync(string name, string sha, string? onnxBlob,
        string? sidecarBlob, CancellationToken ct)
    {
        // 1. Sibling deployed UNITE repos on the PC (instant, works without an az sign-in).
        var workspaceRoot = local.RepoRoot is { } r ? Directory.GetParent(r)?.FullName : null;
        if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot))
        {
            foreach (var target in BrainExportTargets.Discover(workspaceRoot))
            {
                var dir = Path.Combine(workspaceRoot, target.Repo, target.Folder, name);
                if (await ReadPairAsync(Path.Combine(dir, "policy.onnx"), Path.Combine(dir, "policy.json"), sha, ct) is { } hit)
                    return hit;
            }
        }

        // 1b. The hermetic sandbox's own cache (UNITE_SANDBOX=1): a brain marked Complete there never reaches the shared store.
        if (UniteSandbox.IsEnabled && Directory.Exists(UniteSandbox.BrainsCacheDir))
        {
            foreach (var dir in Directory.EnumerateDirectories(UniteSandbox.BrainsCacheDir, sha, SearchOption.AllDirectories))
            {
                if (await ReadPairAsync(Path.Combine(dir, "policy.onnx"), Path.Combine(dir, "policy.json"), sha, ct) is { } hit)
                    return hit;
            }
        }

        // 2. The PC's UNITE brain cache.
        if (local.RepoRoot is { } root)
        {
            var dir = Path.Combine(UnitePaths.UniteDir(root), ".brains_cache", sha);
            if (await ReadPairAsync(Path.Combine(dir, "policy.onnx"), Path.Combine(dir, "policy.json"), sha, ct) is { } hit)
                return hit;
        }

        // 3. The shared brain store (stpobrains/brains).
        if (onnxBlob is not null && sidecarBlob is not null)
        {
            var onnx = await brainStore.GetAsync(onnxBlob, ct);
            var sidecar = await brainStore.GetAsync(sidecarBlob, ct);
            if (onnx is not null && sidecar is not null && UniteBrainStore.HashMatches(onnx, sha))
                return (onnx, sidecar);
        }

        return (null, null);
    }

    /// <summary>
    /// A brain published in the hermetic sandbox (<c>UNITE_SANDBOX=1</c>), which keeps its own index outside the shared store's
    /// snapshot so a test never writes to Azure; null outside the sandbox or when it holds no such brain.
    /// </summary>
    private static GlobalStoreBrainDto? SandboxBrain(string name)
    {
        if (!UniteSandbox.IsEnabled || !File.Exists(UniteSandbox.BrainsIndexPath))
            return null;
        try
        {
            var index = JsonSerializer.Deserialize(File.ReadAllText(UniteSandbox.BrainsIndexPath), GlobalCrawlerJsonContext.Default.GlobalBrainsDto);
            return index?.Brains?.FirstOrDefault(b => string.Equals(b.Name, name, StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
    }

    private static async Task<(byte[]?, byte[]?)?> ReadPairAsync(string onnxPath, string sidecarPath, string sha, CancellationToken ct)
    {
        if (!File.Exists(onnxPath) || !File.Exists(sidecarPath))
            return null;
        var onnx = await File.ReadAllBytesAsync(onnxPath, ct);
        return UniteBrainStore.HashMatches(onnx, sha) ? (onnx, await File.ReadAllBytesAsync(sidecarPath, ct)) : null;
    }

    private async Task<PlaygroundManifestDto> ReadManifestAsync(CancellationToken ct)
    {
        try
        {
            return await Files.ReadAsync(Manifest, ct) is { } bytes
                ? JsonSerializer.Deserialize(bytes, GlobalJsonContext.Default.PlaygroundManifestDto) ?? new PlaygroundManifestDto()
                : new PlaygroundManifestDto();
        }
        catch (Exception ex) when (ex is IOException or JsonException or Azure.RequestFailedException or Azure.Identity.AuthenticationFailedException)
        {
            logger.LogWarning(ex, "Could not read the Playground manifest; starting fresh");
            return new PlaygroundManifestDto();
        }
    }

    private async Task WriteManifestAsync(PlaygroundManifestDto manifest, CancellationToken ct)
    {
        await Files.WriteAsync(Manifest, JsonSerializer.SerializeToUtf8Bytes(manifest, GlobalJsonContext.Default.PlaygroundManifestDto), ct);
        Remember(manifest);
    }

    private string Now() => clock.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static string BrainPath(string name, string file) => $"brains/{name}/{file}";

    private static PlaygroundSyncResponseDto Refused(string message) => new() { Ok = false, Message = message };

    private static string SanitizeName(string name) =>
        new([.. name.Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')]);

    private static string FriendlyModelName(string id) => id switch
    {
        "unitree_r1_a5" => "Unitree R1",
        _ => string.Join(' ', id.Split('_', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..])),
    };
}
