using System.Globalization;
using System.Text;
using System.Text.Json;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

public sealed partial class ModelImporter
{
    private async Task RunAsync(Job job, string path, double? heightM, double? massKg, string convention, string forward, bool force, bool neutralPose,
        MeshHandover? handover)
    {
        var upload = path;
        try
        {
            // 0. A .zip holds the mesh and its textures; the height may be in the file's name ("Grandma_163cm.fbx").
            job.Begin(ModelImportSteps.Convert);
            if (Path.GetExtension(path) == ModelImportFields.Zip)
            {
                var (mesh, problem) = MeshUploads.Unzip(path, Path.Combine(Path.GetDirectoryName(path)!, "unpacked"));
                if (mesh is null || (Path.GetExtension(mesh).Equals(".fbx", StringComparison.OrdinalIgnoreCase) && !HasBlender()))
                {
                    job.Fail(problem ?? NoBlender);
                    return;
                }
                path = mesh;
            }
            heightM ??= MeshUploads.HeightFromName(job.FileName) ?? MeshUploads.HeightFromName(Path.GetFileName(path));

            // 1. unite_import.py: convert, physics, skin (and its own checks), reported as "STEP: <name>" lines.
            var args = UniteToolRunner.UvArgs(ToolPackages);
            // --keep-textures: the uploaded mesh keeps its colour (unite_import caps the texture at 1024 px)
            args.AddRange(["unite_import.py", path, "--id", job.ModelId, "--convention", convention, "--forward", forward, "--keep-textures", "--json"]);
            if (heightM is { } h)
                args.AddRange(["--height-m", h.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            if (massKg is { } m)
                args.AddRange(["--mass-kg", m.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            if (force)
                args.Add("--force");
            if (neutralPose)
                args.Add("--neutral-pose");
            var (code, lastJson) = await RunProcessAsync(job, Uv, args, ToolsDir!, onStep: s => job.Begin(s));
            if (lastJson is { } json)
                job.Result = TryParse(json);
            if (code == 0 && heightM is null && job.Result is { Ok: true } odd && odd.Warnings.Any(w => w.Contains("unusual humanoid height", StringComparison.Ordinal)))
            {
                // The file's units look wrong (AccuRig exports read 1.14 m): import again at a typical adult height.
                args.AddRange(["--height-m", MeshUploads.DefaultHumanHeightM.ToString(CultureInfo.InvariantCulture)]);
                if (!force)
                    args.Add("--force");
                (code, lastJson) = await RunProcessAsync(job, Uv, args, ToolsDir!);
                job.Result = lastJson is { } again ? TryParse(again) : null;
                job.Result?.Warnings.Add("The file's own size looked wrong, so it was made 1.70 m tall. Set the height under Advanced to change it.");
            }
            if (code != 0 || job.Result is not { Ok: true })
            {
                job.Fail(job.Result?.Error ?? $"The importer stopped (exit {code}). See the log.");
                return;
            }
            foreach (var s in new[] { ModelImportSteps.Convert, ModelImportSteps.Physics, ModelImportSteps.Skin })
                job.Finish(s, ok: true);

            // 1b. Best-effort GLB optimization (unite_asset_opt.py: atomic builtin compaction, --no-cli so R47 build_skin.py stays compatible).
            var skinGlb = Path.Combine(UnitePaths.CreatureDir(local.RepoRoot!, job.ModelId), "skin.glb");
            var assetOpt = Path.Combine(ToolsDir!, "unite_asset_opt.py");
            if (File.Exists(skinGlb) && File.Exists(assetOpt))
            {
                var (optCode, _) = await RunProcessAsync(job, Uv, [.. UniteToolRunner.UvArgs(), "-X", "utf8", assetOpt, skinGlb, "--no-cli"], ToolsDir!);
                if (optCode != 0)
                    job.AddLog($"note: skin.glb optimization skipped (unite_asset_opt.py exited {optCode}).");
            }

            if (await CheckAndListAsync(job))
            {
                logger.LogInformation("Model {Id} imported from {File}", job.ModelId, job.FileName);
                // A worm cannot stand or walk; the other body plans can.
                if (handover is { } h2 && (h2.Train || h2.Request is not null))
                    FactoryCharacters.Add(local.RepoRoot!, job.ModelId, job.FileName, h2.Request, h2.Train && job.Result.Kind != "worm", clock.GetUtcNow());
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Model import {Id} failed", job.ModelId);
            job.Fail($"The import failed: {ex.Message}");
        }
        finally
        {
            job.EndedAt ??= clock.GetUtcNow();
            await PersistAsync(job, CancellationToken.None);
            TryDeleteTempUploadDir(upload);
            _one.Release();
        }
    }

    /// <summary>
    /// The end of every job, uploaded or made from code: the UNITE checks for the new model, then its turntable picture
    /// and the catalogue, so Step 1 lists it. False (and the job failed) when a check or the catalogue did not pass.
    /// </summary>
    private async Task<bool> CheckAndListAsync(Job job)
    {
        // Targeted UNITE checks for the new model (R4, R47), so it is held to the same bar without re-checking the whole fleet.
        job.Begin(ModelImportSteps.Checks);
        var checkArgs = UniteToolRunner.UvArgs(ToolPackages);
        if ((await RunProcessAsync(job, Uv, [.. checkArgs, "check_creatures.py", job.ModelId], ToolsDir!)).Code != 0
            || (await RunProcessAsync(job, Uv, [.. checkArgs, "build_skin.py", "--check", job.ModelId], ToolsDir!)).Code != 0)
        {
            job.Fail("The new model did not pass the UNITE checks. See the log.");
            return false;
        }
        job.Finish(ModelImportSteps.Checks, ok: true);

        // Best-effort turntable preview (unite_gallery.py) + refresh the catalogue (unite.json) so Step 1 lists it with a picture.
        job.Begin(ModelImportSteps.Catalogue);
        var gallery = Path.Combine(local.RepoRoot!, "scripts", "global", "unite_gallery.py");
        if (File.Exists(gallery))
        {
            var (galCode, _) = await RunProcessAsync(job, Uv, [.. UniteToolRunner.UvArgs(GalleryPackages), gallery, "--creature", job.ModelId], local.RepoRoot!);
            if (galCode != 0)
                job.AddLog($"note: preview turntable skipped (unite_gallery.py exited {galCode}); the model itself is ready.");
        }
        var crawl = Path.Combine(local.RepoRoot!, "scripts", "global", "build_global_data.py");
        if ((await RunProcessAsync(job, "python", ["-X", "utf8", crawl, "--only", "unite"], local.RepoRoot!)).Code != 0)
        {
            job.Fail("The model was built but the model list could not be refreshed. Run: python scripts/global/build_global_data.py --only unite");
            return false;
        }
        var mirrored = await cloud.UploadLocalPackageAsync(job.ModelId, UnitePaths.CreatureDir(local.RepoRoot!, job.ModelId), CancellationToken.None);
        job.AddLog(mirrored
            ? $"Mirrored model files to stpobrains/creatures/{job.ModelId}/files/ for Google Cloud training."
            : "note: could not mirror model files to stpobrains (commit & push git before cloud training).");
        job.Finish(ModelImportSteps.Catalogue, ok: true);
        job.Done(clock.GetUtcNow());
        return true;
    }

    /// <summary>
    private async Task RunPrimitiveAsync(Job job, ModelPrimitiveRequest request)
    {
        try
        {
            var (exe, args) = ModelPrimitiveGenerator.ResolvePython(local.RepoRoot!, ToolsDir!);
            args.AddRange(["unite_primitive.py", request.Kind, "--id", job.ModelId, "--json"]);
            if (request.Kind == ModelPrimitives.Worm)
                args.AddRange(["--segments", request.Segments.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            else if (request.Kind == ModelPrimitives.Spider)
                args.AddRange(["--legs", request.Legs.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            else if (request.Kind == ModelPrimitives.Chair)
            {
                if (request.Armrests)
                    args.Add("--armrests");
                if (request.Passive)
                    args.Add("--passive");
            }
            else if (request.Kind == ModelPrimitives.Cabinet)
            {
                args.AddRange(["--doors", request.Doors.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
                if (request.Passive)
                    args.Add("--passive");
            }
            if (request.Force)
                args.Add("--force");
            job.Begin(ModelImportSteps.Physics);
            var (code, lastJson) = await RunProcessAsync(job, exe, args, ToolsDir!, onStep: s => job.Begin(s));
            if (lastJson is { } json)
                job.Result = TryParse(json);
            if (code != 0 || job.Result is not { Ok: true })
            {
                job.Fail(job.Result?.Error ?? $"The generator stopped (exit {code}). See the log.");
                return;
            }
            job.Finish(ModelImportSteps.Physics, ok: true);
            if (await CheckAndListAsync(job))
                logger.LogInformation("Model {Id} made from code ({Kind})", job.ModelId, request.Kind);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Making model {Id} from code failed", job.ModelId);
            job.Fail($"The model could not be made: {ex.Message}");
        }
        finally
        {
            job.EndedAt ??= clock.GetUtcNow();
            await PersistAsync(job, CancellationToken.None);
            _one.Release();
        }
    }

    private async Task RunCustomPrimitiveAsync(Job job, ModelCustomCreateRequest request)
    {
        var tmpDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "unite-primitive-custom", job.Id)).FullName;
        var xmlPath = Path.Combine(tmpDir, $"{job.ModelId}.xml");
        try
        {
            await File.WriteAllTextAsync(xmlPath, request.Mjcf, System.Text.Encoding.UTF8);
            var (exe, args) = ModelPrimitiveGenerator.ResolvePython(local.RepoRoot!, ToolsDir!);
            args.AddRange([
                "unite_primitive.py", "custom",
                "--id", job.ModelId,
                "--mjcf", xmlPath,
                "--contract-kind", request.Kind,
                "--category", request.Category,
                "--json",
            ]);
            if (!string.IsNullOrWhiteSpace(request.Description))
                args.AddRange(["--description", request.Description.Trim()]);
            if (!string.IsNullOrWhiteSpace(request.AiModel))
                args.AddRange(["--ai-model", request.AiModel.Trim()]);
            if (request.Force)
                args.Add("--force");

            job.Begin(ModelImportSteps.Physics);
            var (code, lastJson) = await RunProcessAsync(job, exe, args, ToolsDir!, onStep: s => job.Begin(s));
            if (lastJson is { } json)
                job.Result = TryParse(json);
            if (code != 0 || job.Result is not { Ok: true })
            {
                job.Fail(job.Result?.Error ?? $"The generator stopped (exit {code}). See the log.");
                return;
            }
            job.Finish(ModelImportSteps.Physics, ok: true);

            if (request.GenerateMesh)
            {
                job.Begin(ModelImportSteps.Skin);
                var (skinExe, skinArgs) = ModelPrimitiveGenerator.ResolvePython(local.RepoRoot!, ToolsDir!);
                skinArgs.AddRange(["unite_blender_skin.py", job.ModelId, "--json"]);
                var (skinCode, skinJson) = await RunProcessAsync(job, skinExe, skinArgs, ToolsDir!);
                if (skinCode != 0)
                {
                    var skinErr = skinJson is not null ? TryParse(skinJson)?.Error : null;
                    job.Fail(skinErr ?? $"Blender skin generation failed (exit {skinCode}). See the log.");
                    return;
                }
                var skinGlb = Path.Combine(UnitePaths.CreatureDir(local.RepoRoot!, job.ModelId), "skin.glb");
                var assetOpt = Path.Combine(ToolsDir!, "unite_asset_opt.py");
                if (File.Exists(skinGlb) && File.Exists(assetOpt))
                {
                    var (optCode, _) = await RunProcessAsync(job, Uv, [.. UniteToolRunner.UvArgs(), "-X", "utf8", assetOpt, skinGlb, "--no-cli"], ToolsDir!);
                    if (optCode != 0)
                        job.AddLog($"note: skin.glb optimization skipped (unite_asset_opt.py exited {optCode}).");
                }
                job.Finish(ModelImportSteps.Skin, ok: true);
            }

            if (await CheckAndListAsync(job))
                logger.LogInformation("Custom programmatic model {Id} built ({Category}/{Kind}, mesh={GenerateMesh})", job.ModelId, request.Category, request.Kind, request.GenerateMesh);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Building custom programmatic model {Id} failed", job.ModelId);
            job.Fail($"The model could not be built: {ex.Message}");
        }
        finally
        {
            job.EndedAt ??= clock.GetUtcNow();
            await PersistAsync(job, CancellationToken.None);
            TryDeleteTempUploadDir(xmlPath);
            _one.Release();
        }
    }

    private async Task RunRefineMeshAsync(Job job)
    {
        try
        {
            job.Begin(ModelImportSteps.Skin);
            var creatureDir = UnitePaths.CreatureDir(local.RepoRoot!, job.ModelId);
            var localLevel = UniteInventoryService.ReadSkinDetailLevel(local.RepoRoot!, job.ModelId);
            var cloudOverlay = await store.GetMeshOverlayAsync(job.ModelId, CancellationToken.None);
            if (cloudOverlay is { DetailLevel: > 0 } ov && ov.DetailLevel > localLevel)
            {
                var pulled = await cloud.DownloadMeshOverlayAsync(job.ModelId, creatureDir, CancellationToken.None);
                if (pulled > 0)
                    job.AddLog($"Synced cloud mesh Lv {ov.DetailLevel} ({pulled} file(s)) before refining locally.");
            }

            var (skinExe, skinArgs) = ModelPrimitiveGenerator.ResolvePython(local.RepoRoot!, ToolsDir!);
            skinArgs.AddRange(["unite_blender_skin.py", job.ModelId, "--refine", "--json"]);
            var (code, lastJson) = await RunProcessAsync(job, skinExe, skinArgs, ToolsDir!);
            if (lastJson is { } json)
                job.Result = TryParse(json);
            if (code != 0 || job.Result is not { Ok: true })
            {
                job.Fail(job.Result?.Error ?? $"Blender mesh refinement stopped (exit {code}). See the log.");
                return;
            }
            var skinGlb = Path.Combine(creatureDir, "skin.glb");
            var assetOpt = Path.Combine(ToolsDir!, "unite_asset_opt.py");
            if (File.Exists(skinGlb) && File.Exists(assetOpt))
            {
                var (optCode, _) = await RunProcessAsync(job, Uv, [.. UniteToolRunner.UvArgs(), "-X", "utf8", assetOpt, skinGlb, "--no-cli"], ToolsDir!);
                if (optCode != 0)
                    job.AddLog($"note: skin.glb optimization skipped (unite_asset_opt.py exited {optCode}).");
            }
            job.Finish(ModelImportSteps.Skin, ok: true);
            if (await CheckAndListAsync(job))
            {
                var galleryDir = Path.Combine(local.RepoRoot!, "src", "PoPunkouterSoftware.Api", "App_Data", "global", "unite_gallery");
                await cloud.UploadMeshOverlayAsync(job.ModelId, creatureDir, galleryDir, CancellationToken.None);
                var newLevel = job.Result?.DetailLevel is { } dl && dl > 0
                    ? dl
                    : UniteInventoryService.ReadSkinDetailLevel(local.RepoRoot!, job.ModelId);
                if (newLevel > 0)
                {
                    await store.SaveMeshOverlayAsync(new UniteMeshOverlayRecord
                    {
                        ModelId = job.ModelId,
                        DetailLevel = newLevel,
                        Verts = job.Result?.Verts,
                        Tris = job.Result?.Tris,
                        HasBlend = File.Exists(Path.Combine(creatureDir, "source.blend")),
                        UpdatedAt = clock.GetUtcNow(),
                        UpdatedBy = "local",
                    }, CancellationToken.None);
                }
                logger.LogInformation("Refined mesh for {Id} to Lv {Level} ({Tris} tris)", job.ModelId, newLevel, job.Result?.Tris);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Refining mesh for {Id} failed", job.ModelId);
            job.Fail($"Could not refine mesh: {ex.Message}");
        }
        finally
        {
            job.EndedAt ??= clock.GetUtcNow();
            await PersistAsync(job, CancellationToken.None);
            _one.Release();
        }
    }

    private static async Task<bool> HasExpectedMagicHeaderAsync(IFormFile file, string ext, CancellationToken ct)
    {
        var header = new byte[24];
        await using var stream = file.OpenReadStream();
        var read = await stream.ReadAsync(header.AsMemory(0, header.Length), ct);
        if (ext == ".glb")
            return read >= 4 && header[0] == (byte)'g' && header[1] == (byte)'l' && header[2] == (byte)'T' && header[3] == (byte)'F';
        if (ext == ModelImportFields.Zip)
            return read >= 4 && header[0] == (byte)'P' && header[1] == (byte)'K';
        if (ext == ".fbx")
        {
            var text = System.Text.Encoding.ASCII.GetString(header, 0, read);
            return text.StartsWith("Kaydara FBX Binary", StringComparison.Ordinal) || text.TrimStart().StartsWith(';');
        }
        return false;
    }

    private static void TryDeleteTempUploadDir(string uploadedFilePath)
    {
        try
        {
            if (Path.GetDirectoryName(uploadedFilePath) is { } dir && Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort temp cleanup.
        }
    }

    private static ModelImportResultDto? TryParse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<ModelImportResultDto>(json, SnakeCase);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Runs one process with an argument list; every output line goes to the job log; returns the exit code
    /// and the last stdout line that is a JSON object (the importer's summary).</summary>
    private static async Task<(int Code, string? LastJson)> RunProcessAsync(Job job, string exe, IReadOnlyList<string> args, string cwd,
        Action<string>? onStep = null)
    {
        string? lastJson = null;
        void Line(string line, bool stdout)
        {
            if (string.IsNullOrWhiteSpace(line))
                return;
            var t = line.Trim();
            if (stdout && t.StartsWith('{') && t.EndsWith('}'))
                lastJson = t;
            else if (t.StartsWith("STEP:", StringComparison.Ordinal) && onStep is not null
                     && ModelImportSteps.All.Contains(t[5..].Trim()))
                onStep(t[5..].Trim());
            job.AddLog(t);
        }
        var env = new Dictionary<string, string> { ["PYTHONUTF8"] = "1" };
        var result = await ProcessRunner.RunStreamingAsync(
            exe,
            args,
            Line,
            workingDirectory: cwd,
            timeout: TimeSpan.FromMinutes(20),
            environment: env);
        if (!result.Started)
            throw new InvalidOperationException($"{exe} did not start.");
        if (result.TimedOut)
        {
            job.AddLog("Stopped: took longer than 20 minutes.");
            return (124, lastJson);
        }
        return (result.ExitCode, lastJson);
    }
}
