using System.Globalization;
using System.Text.Json;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Manages THE PLAYGROUND's standalone extra copy of finished UNITE models and brains under
/// <c>App_Data/global/playground/</c>. Once a model and brain are copied here (automatically on
/// Mark Complete or via <see cref="SyncAllAsync"/>), THE PLAYGROUND serves them from its own
/// copy even if the original creature or brain is later removed or edited.
/// </summary>
public sealed class PlaygroundStore(
    IWebHostEnvironment env,
    GlobalDataStore data,
    UniteBrainStore brainStore,
    LocalTrainingService local,
    TimeProvider clock,
    ILogger<PlaygroundStore> logger) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public void Dispose() => _gate.Dispose();

    public string RootDir => Path.Combine(env.ContentRootPath, "App_Data", "global", "playground");
    public string ModelsDir => Path.Combine(RootDir, "models");
    public string BrainsDir => Path.Combine(RootDir, "brains");
    public string ManifestPath => Path.Combine(RootDir, "manifest.json");

    /// <summary>Reads the current Playground manifest, auto-syncing once if the folder has never been populated.</summary>
    public async Task<PlaygroundManifestDto> GetManifestAsync(CancellationToken ct = default)
    {
        if (File.Exists(ManifestPath))
        {
            var existing = ReadManifestUnsafe();
            if (existing.Brains.Count > 0)
                return existing;
        }

        var synced = await SyncAllAsync(ct);
        return synced.Manifest;
    }

    /// <summary>
    /// Copies all finished published brains and their creature models from the gallery, local
    /// <c>docs/unite/creatures/</c>, and brain store into <c>App_Data/global/playground/</c>,
    /// while preserving any previously copied Playground models/brains that no longer exist upstream.
    /// </summary>
    public async Task<PlaygroundSyncResponseDto> SyncAllAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(ModelsDir);
            Directory.CreateDirectory(BrainsDir);

            var manifest = ReadManifestUnsafe();
            var modelsById = manifest.Models.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
            var brainsByName = manifest.Brains.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

            var gallery = data.LoadUniteGallery();
            var creaturesRoot = UnitePaths.CreaturesRoot(env.ContentRootPath);
            var galleryRoot = Path.Combine(env.ContentRootPath, "App_Data", "global", "unite_gallery");
            var workspaceRoot = local.RepoRoot is { } r ? Directory.GetParent(r)?.FullName : null;
            var now = clock.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

            var modelsCopied = 0;
            var brainsCopied = 0;
            var skipped = 0;

            foreach (var creature in gallery.Creatures)
            {
                if (!GlobalUniteGalleryEndpoints.CreatureId().IsMatch(creature.Id))
                    continue;

                var copiedModel = CopyModelFiles(creature.Id, creature, creaturesRoot, galleryRoot, now);
                if (copiedModel is not null)
                {
                    modelsById[creature.Id] = copiedModel;
                    modelsCopied++;
                }

                foreach (var brain in creature.Brains)
                {
                    if (string.IsNullOrWhiteSpace(brain.Name) || string.IsNullOrWhiteSpace(brain.PolicySha256))
                        continue;

                    var brainDest = Path.Combine(BrainsDir, SanitizeName(brain.Name));
                    var onnxDest = Path.Combine(brainDest, "policy.onnx");
                    var sidecarDest = Path.Combine(brainDest, "policy.json");

                    var hasCopy = File.Exists(onnxDest) && File.Exists(sidecarDest);
                    if (!hasCopy)
                    {
                        var (onnxBytes, sidecarBytes) = await ResolveBrainBytesAsync(brain, workspaceRoot, ct);
                        if (onnxBytes is not null && sidecarBytes is not null)
                        {
                            Directory.CreateDirectory(brainDest);
                            await File.WriteAllBytesAsync(onnxDest, onnxBytes, ct);
                            await File.WriteAllBytesAsync(sidecarDest, sidecarBytes, ct);
                            hasCopy = true;
                            brainsCopied++;
                        }
                        else
                        {
                            skipped++;
                            continue;
                        }
                    }

                    if (hasCopy && modelsById.ContainsKey(creature.Id))
                    {
                        var passed = brain.Corners?.Values.Count(c => c.Pass) ?? 0;
                        var total = brain.Corners?.Count ?? 0;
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
                            CornersPassed = passed,
                            CornersTotal = total,
                        };
                    }
                }
            }

            manifest.SyncedAtUtc = now;
            manifest.Models = [.. modelsById.Values.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)];
            manifest.Brains = [.. brainsByName.Values
                .Where(b => modelsById.ContainsKey(b.CreatureId) && File.Exists(Path.Combine(BrainsDir, SanitizeName(b.Name), "policy.onnx")))
                .OrderBy(b => b.CreatureId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase)];

            WriteManifestUnsafe(manifest);
            var msg = $"Playground synced: {manifest.Models.Count} model(s), {manifest.Brains.Count} finished brain(s) stored locally" +
                (brainsCopied > 0 ? $" (+{brainsCopied} newly copied)" : "") +
                (skipped > 0 ? $" ({skipped} unavailable offline)" : "") + ".";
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
    /// Auto-copies a newly published brain directly from its local run folder right after Mark Complete,
    /// so THE PLAYGROUND receives an immediate standalone copy without waiting for a manual sync.
    /// </summary>
    public async Task<bool> CopyPublishedBrainAsync(
        string brainName,
        string creatureId,
        string skill,
        string policySha256,
        string runFolder,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(brainName)
            || !GlobalUniteGalleryEndpoints.CreatureId().IsMatch(creatureId)
            || !Directory.Exists(runFolder))
        {
            return false;
        }

        await _gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(ModelsDir);
            Directory.CreateDirectory(BrainsDir);

            var creaturesRoot = UnitePaths.CreaturesRoot(env.ContentRootPath);
            var galleryRoot = Path.Combine(env.ContentRootPath, "App_Data", "global", "unite_gallery");
            var galleryCreature = data.LoadUniteGallery().Creatures
                .FirstOrDefault(c => string.Equals(c.Id, creatureId, StringComparison.OrdinalIgnoreCase));
            var now = clock.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

            var model = CopyModelFiles(creatureId, galleryCreature, creaturesRoot, galleryRoot, now);
            var onnxSrc = Path.Combine(runFolder, "policy.onnx");
            var sidecarSrc = Path.Combine(runFolder, "policy.json");
            if (model is null || !File.Exists(onnxSrc) || !File.Exists(sidecarSrc))
                return false;

            var safeBrain = SanitizeName(brainName);
            var brainDest = Path.Combine(BrainsDir, safeBrain);
            Directory.CreateDirectory(brainDest);
            File.Copy(onnxSrc, Path.Combine(brainDest, "policy.onnx"), overwrite: true);
            File.Copy(sidecarSrc, Path.Combine(brainDest, "policy.json"), overwrite: true);
            var cardSrc = Path.Combine(runFolder, "policy.training.json");
            if (File.Exists(cardSrc))
                File.Copy(cardSrc, Path.Combine(brainDest, "policy.training.json"), overwrite: true);

            var manifest = ReadManifestUnsafe();
            manifest.Models.RemoveAll(m => string.Equals(m.Id, creatureId, StringComparison.OrdinalIgnoreCase));
            manifest.Models.Add(model);
            manifest.Models = [.. manifest.Models.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)];

            manifest.Brains.RemoveAll(b => string.Equals(b.Name, brainName, StringComparison.OrdinalIgnoreCase));
            manifest.Brains.Add(new PlaygroundBrainDto
            {
                Name = brainName,
                CreatureId = creatureId,
                Skill = string.IsNullOrWhiteSpace(skill) ? "stand" : skill,
                Status = "release",
                Portable = true,
                PolicySha256 = policySha256,
                Published = now[..10],
                CopiedAtUtc = now,
            });
            manifest.Brains = [.. manifest.Brains
                .OrderBy(b => b.CreatureId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase)];
            manifest.SyncedAtUtc = now;
            WriteManifestUnsafe(manifest);
            logger.LogInformation("Copied finished brain {Brain} ({Creature}) into THE PLAYGROUND", brainName, creatureId);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(ex, "Could not auto-copy brain {Brain} into THE PLAYGROUND", brainName);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public string? ResolveModelFile(string creatureId, string relativePath)
    {
        if (!GlobalUniteGalleryEndpoints.CreatureId().IsMatch(creatureId))
            return null;
        var root = Path.Combine(ModelsDir, creatureId);
        return GlobalUniteGalleryEndpoints.Inside(root, relativePath);
    }

    public string? ResolveBrainFile(string brainName, string kind)
    {
        var safe = SanitizeName(brainName);
        if (string.IsNullOrWhiteSpace(safe) || !string.Equals(safe, brainName, StringComparison.Ordinal))
            return null;
        var fileName = kind switch
        {
            "onnx" => "policy.onnx",
            "sidecar" => "policy.json",
            _ => null,
        };
        if (fileName is null)
            return null;
        return GlobalUniteGalleryEndpoints.Inside(Path.Combine(BrainsDir, safe), fileName);
    }

    private PlaygroundModelDto? CopyModelFiles(
        string creatureId,
        GlobalUniteGalleryCreatureDto? galleryCreature,
        string? creaturesRoot,
        string galleryRoot,
        string now)
    {
        var dest = Path.Combine(ModelsDir, creatureId);
        var srcDir = creaturesRoot is null ? null : Path.Combine(creaturesRoot, creatureId);
        var runtimeSrc = Path.Combine(galleryRoot, "runtime", $"{creatureId}.gen.js");
        var thumbSrc = Path.Combine(galleryRoot, $"{creatureId}.gif");

        if (srcDir is not null && Directory.Exists(srcDir) && File.Exists(Path.Combine(srcDir, "scene.xml")))
        {
            Directory.CreateDirectory(dest);
            foreach (var name in new[] { "scene.xml", "creature.xml", "contract.json", "skin.glb" })
            {
                var src = Path.Combine(srcDir, name);
                if (File.Exists(src))
                    File.Copy(src, Path.Combine(dest, name), overwrite: true);
            }

            var meshSrc = Path.Combine(srcDir, "meshes");
            if (Directory.Exists(meshSrc))
            {
                var meshDest = Path.Combine(dest, "meshes");
                Directory.CreateDirectory(meshDest);
                foreach (var f in Directory.EnumerateFiles(meshSrc))
                {
                    var ext = Path.GetExtension(f);
                    if (ext.Equals(".stl", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".obj", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".png", StringComparison.OrdinalIgnoreCase))
                    {
                        File.Copy(f, Path.Combine(meshDest, Path.GetFileName(f)), overwrite: true);
                    }
                }
            }

            if (File.Exists(runtimeSrc))
                File.Copy(runtimeSrc, Path.Combine(dest, $"{creatureId}.gen.js"), overwrite: true);
            if (File.Exists(thumbSrc))
                File.Copy(thumbSrc, Path.Combine(dest, "thumb.gif"), overwrite: true);
        }

        var runtimeDest = Path.Combine(dest, $"{creatureId}.gen.js");
        if (!File.Exists(Path.Combine(dest, "scene.xml")) || !File.Exists(runtimeDest))
            return null;

        var files = new List<string>();
        foreach (var f in new[] { "scene.xml", "creature.xml", "contract.json" })
        {
            if (File.Exists(Path.Combine(dest, f)))
                files.Add(f);
        }
        var destMeshes = Path.Combine(dest, "meshes");
        if (Directory.Exists(destMeshes))
        {
            foreach (var f in Directory.EnumerateFiles(destMeshes).Order(StringComparer.Ordinal))
                files.Add($"meshes/{Path.GetFileName(f)}");
        }

        return new PlaygroundModelDto
        {
            Id = creatureId,
            Name = FriendlyModelName(creatureId),
            Kind = galleryCreature?.Kind ?? "creature",
            ControlDt = galleryCreature?.ControlDt is > 0 ? galleryCreature.ControlDt : 0.02,
            RuntimeFile = $"{creatureId}.gen.js",
            ThumbnailFile = File.Exists(Path.Combine(dest, "thumb.gif")) ? "thumb.gif" : null,
            SkinFile = File.Exists(Path.Combine(dest, "skin.glb")) ? "skin.glb" : null,
            Files = files,
            Termination = galleryCreature?.Termination,
            CopiedAtUtc = now,
        };
    }

    private async Task<(byte[]? Onnx, byte[]? Sidecar)> ResolveBrainBytesAsync(
        GlobalUniteGalleryBrainDto brain,
        string? workspaceRoot,
        CancellationToken ct)
    {
        // 1. Check sibling deployed UNITE repos first (instant local disk copy, works even offline / without Azure az login).
        if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot))
        {
            foreach (var target in BrainExportTargets.Discover(workspaceRoot))
            {
                var dir = Path.Combine(workspaceRoot, target.Repo, target.Folder, brain.Name);
                var onnxPath = Path.Combine(dir, "policy.onnx");
                var sidecarPath = Path.Combine(dir, "policy.json");
                if (File.Exists(onnxPath) && File.Exists(sidecarPath))
                {
                    var onnx = await File.ReadAllBytesAsync(onnxPath, ct);
                    if (UniteBrainStore.HashMatches(onnx, brain.PolicySha256))
                        return (onnx, await File.ReadAllBytesAsync(sidecarPath, ct));
                }
            }
        }

        // 2. Check local UNITE brain cache (%LOCALAPPDATA%/unite/brains or docs/unite/.cache).
        if (local.RepoRoot is { } root)
        {
            var localCacheDir = Path.Combine(UnitePaths.UniteDir(root), ".brains_cache", brain.PolicySha256);
            var onnxPath = Path.Combine(localCacheDir, "policy.onnx");
            var sidecarPath = Path.Combine(localCacheDir, "policy.json");
            if (File.Exists(onnxPath) && File.Exists(sidecarPath))
            {
                var onnx = await File.ReadAllBytesAsync(onnxPath, ct);
                if (UniteBrainStore.HashMatches(onnx, brain.PolicySha256))
                    return (onnx, await File.ReadAllBytesAsync(sidecarPath, ct));
            }
        }

        // 3. Fallback to private Azure brain store (stpobrains).
        if (UniteBrainStore.BlobName(brain.Blob, brain.OnnxFile) is { } onnxBlob
            && UniteBrainStore.BlobName(brain.Blob, brain.SidecarFile) is { } sidecarBlob)
        {
            var onnx = await brainStore.GetAsync(onnxBlob, ct);
            var sidecar = await brainStore.GetAsync(sidecarBlob, ct);
            if (onnx is not null && sidecar is not null && UniteBrainStore.HashMatches(onnx, brain.PolicySha256))
                return (onnx, sidecar);
        }

        return (null, null);
    }

    private PlaygroundManifestDto ReadManifestUnsafe()
    {
        if (!File.Exists(ManifestPath))
            return new PlaygroundManifestDto();
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(ManifestPath), GlobalJsonContext.Default.PlaygroundManifestDto)
                ?? new PlaygroundManifestDto();
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            logger.LogWarning(ex, "Could not read Playground manifest; starting fresh");
            return new PlaygroundManifestDto();
        }
    }

    private void WriteManifestUnsafe(PlaygroundManifestDto manifest)
    {
        Directory.CreateDirectory(RootDir);
        File.WriteAllText(ManifestPath, JsonSerializer.Serialize(manifest, GlobalJsonContext.Default.PlaygroundManifestDto));
    }

    private static string SanitizeName(string name) =>
        new([.. name.Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')]);

    private static string FriendlyModelName(string id) => id switch
    {
        "unitree_r1_a5" => "Unitree R1",
        "worm3" => "Worm3",
        _ => string.Join(' ', id.Split('_', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..])),
    };
}
