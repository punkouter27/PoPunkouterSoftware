using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Step 1 · Add a model (RULES.md C1): an uploaded rigged skinned mesh goes through the UNITE pipeline on this PC —
/// <c>docs/unite/tools/unite_import.py</c> (read the rig, work out bodies/joints/masses/roles, bind the skin), then
/// <c>check_creatures.py</c> and <c>build_skin.py --check</c>, then the crawl's <c>--only unite</c> step so the model
/// shows on Step 1. Only when this app runs on the PC (Development, the repo beside it): the importer needs Python,
/// Blender for FBX and write access to <c>docs/unite/creatures</c>. One import at a time; jobs live in memory.
/// Every process gets its arguments as a list (no shell), and the model id is validated before it reaches one.
/// On the Azure site (owner, 2026-12-09) a model made from code (preset or AI/custom MJCF) is built by the UNITE tools
/// service (<see cref="UniteToolsClient"/>) into the blob store (<see cref="UniteCloudCreatures"/>); this class only
/// follows its job so the page reads the same steps and log either way. An uploaded rigged mesh goes the same way
/// (phase 5): the site stages the file in its own blob store (<see cref="UniteUploadStaging"/>) and the service, which
/// has Blender, runs <c>unite_import.py</c> on it.
/// </summary>
public sealed class ModelImporter(
    IWebHostEnvironment env,
    LocalTrainingService local,
    UniteToolsClient tools,
    UniteCloudCreatures cloud,
    UniteUploadStaging staging,
    GlobalDataStore data,
    UniteBehaviourStore store,
    TimeProvider clock,
    ILogger<ModelImporter> logger)
    : IDisposable
{
    private static readonly JsonSerializerOptions SnakeCase = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public const int MaxMegabytes = 200;
    private const int LogLines = 60;
    private const string Uv = "uv";
    private static readonly string[] ToolPackages = ["mujoco==4.1.0", "numpy==2.5.5", "pyyaml==6.0.4", "pillow==13.0.0"];

    /// <summary>unite_gallery.py also needs onnxruntime: without it the script prints "Skipped" and exits 0, so a new model
    /// never reaches gallery.json and its 3D player says "no 3D build yet".</summary>
    private static readonly string[] GalleryPackages = [.. ToolPackages, "onnxruntime==1.32.0"];

    private readonly ConcurrentDictionary<string, Job> _jobs = new();
    private readonly SemaphoreSlim _one = new(1, 1);

    private string? ToolsDir => local.RepoRoot is { } root ? UnitePaths.ToolsDir(root) : null;

    /// <summary>True when the UNITE tools run on this PC (Development with the repo); otherwise the tools service runs them.</summary>
    public bool IsLocal => env.IsDevelopment() && local.RepoRoot is not null && !tools.UseOnPc;

    /// <summary>Null when a rigged mesh can be uploaded here, else why not (plain words for the page).</summary>
    public string? Unavailable =>
        !IsLocal
            ? tools.IsConfigured && staging.IsAvailable
                ? null
                : "Uploading a rigged mesh needs the UNITE tools service and the site's blob store, which are not set up on this host."
            : !File.Exists(Path.Combine(ToolsDir!, "unite_import.py"))
                ? "The UNITE importer (docs/unite/tools/unite_import.py) is not in this copy of the repo yet: pull the latest master."
                : null;

    /// <summary>Null when a model can be made from code (preset or MJCF) here or through the tools service, else why not.</summary>
    public string? PrimitiveUnavailable =>
        IsLocal
            ? File.Exists(Path.Combine(ToolsDir!, "unite_primitive.py"))
                ? null
                : "The UNITE creature generator (docs/unite/tools/unite_primitive.py) is not in this copy of the repo yet: pull the latest master."
            : tools.IsConfigured
                ? null
                : "Adding a model needs the UNITE tools service, which is not set up on this host (UniteTools:BaseUrl, UniteTools:ApiKey).";

    public ModelImportStatusDto Status(bool aiAvailable = false) => new()
    {
        Available = PrimitiveUnavailable is null,
        AiAvailable = aiAvailable,
        Reason = PrimitiveUnavailable,
        UploadAvailable = Unavailable is null,
        UploadReason = Unavailable,
        Cloud = !IsLocal,
        MaxMegabytes = MaxMegabytes,
        Jobs = _jobs.Values.Select(j => j.Snapshot()).OrderByDescending(j => j.StartedAt).Take(10).ToList(),
    };

    /// <summary>Status merged with recent jobs persisted in Table Storage (survives Azure F1 recycles).</summary>
    public async Task<ModelImportStatusDto> StatusAsync(bool aiAvailable = false, CancellationToken ct = default)
    {
        var status = Status(aiAvailable);
        var byId = status.Jobs.ToDictionary(j => j.Id, StringComparer.Ordinal);
        foreach (var persisted in await store.ListModelImportJobsAsync(10, ct))
        {
            if (byId.ContainsKey(persisted.Id))
                continue;
            var latest = await RefreshPersistedJobAsync(persisted, ct);
            byId[latest.Id] = latest;
        }
        status.Jobs = [.. byId.Values.OrderByDescending(j => j.StartedAt).Take(10)];
        return status;
    }

    public ModelImportJobDto? Get(string id) => _jobs.TryGetValue(id, out var job) ? job.Snapshot() : null;

    /// <summary>Gets one job from memory or Table Storage, resuming remote polling on demand after an F1 recycle.</summary>
    public async Task<ModelImportJobDto?> GetAsync(string id, CancellationToken ct = default)
    {
        if (_jobs.TryGetValue(id, out var job))
            return job.Snapshot();
        if (await store.GetModelImportJobAsync(id, ct) is not { } persisted)
            return null;
        return await RefreshPersistedJobAsync(persisted, ct);
    }

    /// <summary>The model id rule (lowercase letters, digits or _, starting with a letter, 2–32 chars; matches the 3D live player and cloud store) plus: never the R1, never a built-in model, and existing only when <paramref name="force"/> is set.</summary>
    public string? ValidateId(string? id, bool force = false)
    {
        if (!ModelPrimitives.IsValidModelId(id))
            return "Use a short lowercase id like my_robot: 2–32 letters, digits or _ (no -), starting with a letter.";
        if (id == UniteCreatures.R1)
            return "The Unitree R1 keeps its measured physics; it is never imported from a mesh.";
        if (!IsLocal)
        {
            if (data.LoadUnite().Creatures.Any(c => c.Id == id && !c.Cloud))
                return $"'{id}' is a built-in model and cannot be replaced. Pick another id.";
            if (cloud.Current.Has(id!) && !force)
                return $"A model called '{id}' already exists. Pick another id or check 'Replace existing model'.";
            return null;
        }
        if (local.RepoRoot is { } root)
        {
            var cdir = UnitePaths.CreatureDir(root, id!);
            if (Directory.Exists(cdir))
            {
                var isImported = File.Exists(Path.Combine(cdir, "import", "import.json"));
                if (!isImported)
                    return $"'{id}' is a built-in model and cannot be replaced by mesh import. Pick another id.";
                if (!force)
                    return $"A model called '{id}' already exists. Pick another id or check 'Replace existing imported model'.";
            }
        }
        return null;
    }

    /// <summary>Checks whether Blender is available on this PC (required for .fbx conversion).</summary>
    public static bool HasBlender()
    {
        if (Environment.GetEnvironmentVariable("BLENDER") is { Length: > 0 } envPath && File.Exists(envPath))
            return true;
        var programFiles = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Blender Foundation");
        if (Directory.Exists(programFiles)
            && Directory.EnumerateDirectories(programFiles, "Blender *").Any(d => File.Exists(Path.Combine(d, "blender.exe"))))
            return true;
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var exeName = OperatingSystem.IsWindows() ? "blender.exe" : "blender";
        return pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir.Trim(), exeName)));
    }

    /// <summary>Saves the upload and starts the pipeline in the background; the page polls <see cref="Get"/>.</summary>
    public async Task<(ModelImportJobDto? Job, string? Problem)> StartAsync(IFormFile file, string id, double? heightM, double? massKg,
        string convention, string forward = "auto", bool force = false, bool neutralPose = false, CancellationToken ct = default)
    {
        if (Unavailable is { } why)
            return (null, why);
        if (ValidateId(id, force) is { } bad)
            return (null, bad);
        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (!ModelImportFields.Extensions.Contains(ext))
            return (null, "Upload a rigged mesh as .glb or .fbx.");
        if (ext == ".fbx" && IsLocal && !HasBlender())
            return (null, "Importing an .fbx requires Blender on this PC (not found in Program Files, PATH or BLENDER env var). Install Blender or export as .glb.");
        if (file.Length <= 0 || file.Length > MaxMegabytes * 1024L * 1024L)
            return (null, $"The file must be between 1 byte and {MaxMegabytes} MB.");
        if (!await HasExpectedMagicHeaderAsync(file, ext, ct))
            return (null, $"The uploaded file does not have a valid {ext} header.");
        if (!ModelImportFields.Conventions.Contains(convention))
            return (null, "Skeleton must be auto, mixamo, ue5 or generic.");
        if (!ModelImportFields.Forwards.Contains(forward))
            return (null, "Facing direction must be auto, +x, -x, +y, -y, +z or -z.");
        if (!await _one.WaitAsync(0, ct))
            return (null, "Another model is being imported. Wait for it to finish.");

        var job = new Job(Guid.NewGuid().ToString("N")[..12], id, Path.GetFileName(file.FileName), file.Length, clock.GetUtcNow());
        if (!IsLocal)
            return await StartRemoteUploadAsync(job, file, ext, heightM, massKg, convention, forward, force, neutralPose, ct);
        try
        {
            var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "unite-import", job.Id)).FullName;
            var path = Path.Combine(dir, $"{id}{ext}");
            job.Begin(ModelImportSteps.Upload);
            await using (var target = File.Create(path))
                await file.CopyToAsync(target, ct);
            job.Finish(ModelImportSteps.Upload, ok: true);
            _jobs[job.Id] = job;
            await PersistAsync(job, ct);
            // the import outlives the upload request on purpose: the page polls the job
            _ = Task.Run(() => RunAsync(job, path, heightM, massKg, convention, forward, force, neutralPose), CancellationToken.None);
            return (job.Snapshot(), null);
        }
        catch (Exception ex)
        {
            _one.Release();
            logger.LogWarning(ex, "Model upload {Id} failed", id);
            return (null, $"The upload could not be saved: {ex.Message}");
        }
    }

    /// <summary>
    /// The Azure site's upload: stage the file in the site's blob store, then follow the tools service's import of it
    /// (Blender for an .fbx, unite_import.py, the checks and the turntable) like a model made from code.
    /// </summary>
    private async Task<(ModelImportJobDto? Job, string? Problem)> StartRemoteUploadAsync(Job job, IFormFile file, string ext,
        double? heightM, double? massKg, string convention, string forward, bool force, bool neutralPose, CancellationToken ct)
    {
        string blob;
        Uri link;
        try
        {
            job.Begin(ModelImportSteps.Upload);
            await using (var content = file.OpenReadStream())
                (blob, link) = await staging.StageAsync(job.Id, $"{job.ModelId}{ext}", content, ct);
            job.Finish(ModelImportSteps.Upload, ok: true);
            _jobs[job.Id] = job;
            await PersistAsync(job, ct);
        }
        catch (Exception ex) when (ex is Azure.RequestFailedException or Azure.Identity.AuthenticationFailedException
                                       or InvalidOperationException or IOException)
        {
            _one.Release();
            logger.LogWarning(ex, "Staging the upload of {Id} failed", job.ModelId);
            return (null, "The upload could not be saved in the site's blob store. Try again in a minute.");
        }

        var body = new
        {
            mode = "upload",
            id = job.ModelId,
            force,
            url = link.ToString(),
            ext,
            convention,
            forward,
            heightM,
            massKg,
            neutralPose,
        };
        // the import outlives the upload request on purpose: the page polls the job
        _ = Task.Run(async () =>
        {
            try
            {
                await RunRemoteAsync(job, body);
            }
            finally
            {
                await staging.DeleteAsync(blob);
            }
        }, CancellationToken.None);
        return (job.Snapshot(), null);
    }

    private async Task RunAsync(Job job, string path, double? heightM, double? massKg, string convention, string forward, bool force, bool neutralPose)
    {
        try
        {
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
            job.Begin(ModelImportSteps.Convert);
            var (code, lastJson) = await RunProcessAsync(job, Uv, args, ToolsDir!, onStep: s => job.Begin(s));
            if (lastJson is { } json)
                job.Result = TryParse(json);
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
                logger.LogInformation("Model {Id} imported from {File}", job.ModelId, job.FileName);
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
            TryDeleteTempUploadDir(path);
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
        job.Finish(ModelImportSteps.Catalogue, ok: true);
        job.Done(clock.GetUtcNow());
        return true;
    }

    /// <summary>
    /// Makes a non-skinned creature or object from a built-in preset (<c>unite_primitive.py</c>): writes its MuJoCo shapes,
    /// joints and motors with no rig and no skin, then the same checks and catalogue step as an upload.
    /// </summary>
    public async Task<(ModelImportJobDto? Job, string? Problem)> StartPrimitiveAsync(ModelPrimitiveRequest request, CancellationToken ct = default)
    {
        if (PrimitiveUnavailable is { } why)
            return (null, why);
        if (ValidateId(request.Id, request.Force) is { } bad)
            return (null, bad);
        if (!await _one.WaitAsync(0, ct))
            return (null, "Another model is being added. Wait for it to finish.");

        var label = request.Kind switch
        {
            ModelPrimitives.Worm => $"{request.Segments}-segment worm (made from code)",
            ModelPrimitives.Spider => $"{request.Legs}-legged spider (made from code)",
            ModelPrimitives.Chair => request.Armrests ? "armchair (made from code)" : "chair (made from code)",
            ModelPrimitives.Cabinet => $"{request.Doors}-door {(request.Passive ? "passive " : "")}cabinet (made from code)",
            _ => $"{request.Kind} (made from code)",
        };
        var job = new Job(Guid.NewGuid().ToString("N")[..12], request.Id, label, 0, clock.GetUtcNow(), ModelImportSteps.Primitive, primitive: true);
        _jobs[job.Id] = job;
        await PersistAsync(job, ct);
        // the build outlives the request on purpose: the page polls the job
        _ = IsLocal
            ? Task.Run(() => RunPrimitiveAsync(job, request), CancellationToken.None)
            : Task.Run(() => RunRemoteAsync(job, new
            {
                mode = "preset",
                id = request.Id,
                force = request.Force,
                kind = request.Kind,
                segments = request.Segments,
                legs = request.Legs,
                armrests = request.Armrests,
                doors = request.Doors,
                passive = request.Passive,
            }), CancellationToken.None);
        return (job.Snapshot(), null);
    }

    /// <summary>
    /// Saves a custom/AI-generated programmatic MJCF model into <c>docs/unite/creatures/&lt;id&gt;</c> via
    /// <c>unite_primitive.py custom</c> (no rig, no skin), then runs the UNITE checks and refreshes the catalogue.
    /// </summary>
    public async Task<(ModelImportJobDto? Job, string? Problem)> StartCustomPrimitiveAsync(ModelCustomCreateRequest request, CancellationToken ct = default)
    {
        if (PrimitiveUnavailable is { } why)
            return (null, why);
        if (ValidateId(request.Id, request.Force) is { } bad)
            return (null, bad);
        if (!await _one.WaitAsync(0, ct))
            return (null, "Another model is being added. Wait for it to finish.");

        var label = string.IsNullOrWhiteSpace(request.AiModel)
            ? $"Custom programmatic {request.Category} (no mesh)"
            : $"AI-generated {request.Category} ({request.AiModel}, no mesh)";
        var job = new Job(Guid.NewGuid().ToString("N")[..12], request.Id, label, request.Mjcf.Length, clock.GetUtcNow(),
            ModelImportSteps.Primitive, primitive: true);
        _jobs[job.Id] = job;
        await PersistAsync(job, ct);
        _ = IsLocal
            ? Task.Run(() => RunCustomPrimitiveAsync(job, request), CancellationToken.None)
            : Task.Run(() => RunRemoteAsync(job, new
            {
                mode = "custom",
                id = request.Id,
                force = request.Force,
                mjcf = request.Mjcf,
                kind = request.Kind,
                category = request.Category,
                description = request.Description,
                aiModel = request.AiModel,
            }), CancellationToken.None);
        return (job.Snapshot(), null);
    }

    /// <summary>
    /// Follows a build on the UNITE tools service (the Azure site): mirrors its steps and log into <paramref name="job"/>
    /// every two seconds, then re-reads the cloud model list so Step 1 shows the new model at once.
    /// </summary>
    private async Task RunRemoteAsync(Job job, object body)
    {
        try
        {
            job.AddLog("Starting the UNITE tools service (the first build after a quiet spell takes about half a minute)...");
            var (remote, problem) = await tools.StartBuildAsync(body, CancellationToken.None);
            if (remote is null)
            {
                job.Fail(problem ?? "The UNITE tools service did not start the build.");
                return;
            }
            job.RemoteJobId = remote.Id;
            await PersistAsync(job, CancellationToken.None);

            var deadline = clock.GetUtcNow() + TimeSpan.FromMinutes(25);
            var misses = 0;
            var lastSaved = clock.GetUtcNow();
            while (clock.GetUtcNow() < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), clock);
                if (await tools.GetJobAsync(remote.Id, CancellationToken.None) is not { } now)
                {
                    // the container restarted (a new revision, or it scaled in): its in-memory job is gone
                    if (++misses >= 15)
                    {
                        job.Fail("Lost track of the build on the UNITE tools service. Check UNITE Home, then try again.");
                        return;
                    }
                    continue;
                }
                misses = 0;
                job.Mirror(now.Steps.Select(s => (s.Name, s.State)), now.Log);
                job.Result = now.ParsedResult ?? job.Result;
                if (now.State == ModelImportStates.Failed)
                {
                    job.Fail(now.Error ?? "The build failed. See the log.");
                    return;
                }
                if (now.State == ModelImportStates.Done)
                {
                    await cloud.RefreshAsync(CancellationToken.None);
                    job.AddLog($"Saved in the cloud model store (creatures/{job.ModelId}).");
                    job.Done(clock.GetUtcNow());
                    logger.LogInformation("Model {Id} built by the UNITE tools service", job.ModelId);
                    return;
                }
                if (clock.GetUtcNow() - lastSaved >= TimeSpan.FromSeconds(10))
                {
                    lastSaved = clock.GetUtcNow();
                    await PersistAsync(job, CancellationToken.None);
                }
            }
            job.Fail("The build took longer than 25 minutes.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Following the UNITE tools build of {Id} failed", job.ModelId);
            job.Fail($"The model could not be built: {ex.Message}");
        }
        finally
        {
            job.EndedAt ??= clock.GetUtcNow();
            await PersistAsync(job, CancellationToken.None);
            _one.Release();
        }
    }

    private async Task<ModelImportJobDto> RefreshPersistedJobAsync(ModelImportJobDto persisted, CancellationToken ct)
    {
        if (persisted.State != ModelImportStates.Running)
            return persisted;

        if (!string.IsNullOrWhiteSpace(persisted.RemoteJobId) && tools.IsConfigured)
        {
            if (await tools.GetJobAsync(persisted.RemoteJobId, ct) is { } now)
            {
                var stepMap = now.Steps.ToDictionary(s => s.Name, s => s.State, StringComparer.Ordinal);
                foreach (var step in persisted.Steps)
                    if (stepMap.TryGetValue(step.Name, out var st) && ModelImportStates.All.Contains(st))
                        step.State = st;
                persisted.Log = [.. now.Log.TakeLast(LogLines).Select(l => l.Length > 400 ? l[..400] + "…" : l)];
                persisted.Result = now.ParsedResult ?? persisted.Result;
                if (now.State == ModelImportStates.Failed)
                {
                    persisted.State = ModelImportStates.Failed;
                    persisted.Error = now.Error ?? "The build failed. See the log.";
                    persisted.EndedAt = clock.GetUtcNow();
                }
                else if (now.State == ModelImportStates.Done)
                {
                    await cloud.RefreshAsync(ct);
                    persisted.State = ModelImportStates.Done;
                    persisted.EndedAt = clock.GetUtcNow();
                    persisted.Log.Add($"Saved in the cloud model store (creatures/{persisted.ModelId}).");
                }
                await store.SaveModelImportJobAsync(persisted, ct);
                return persisted;
            }
        }

        // If the host recycled and the remote job is gone (or expired past 25 minutes), check whether the model landed in the cloud store.
        if (clock.GetUtcNow() - persisted.StartedAt > TimeSpan.FromMinutes(25)
            || (!string.IsNullOrWhiteSpace(persisted.RemoteJobId) && tools.IsConfigured))
        {
            await cloud.RefreshAsync(ct);
            if (cloud.Current.Has(persisted.ModelId))
            {
                foreach (var step in persisted.Steps)
                    step.State = ModelImportStates.Done;
                persisted.State = ModelImportStates.Done;
                persisted.EndedAt = clock.GetUtcNow();
                persisted.Log.Add($"Model '{persisted.ModelId}' is present in the cloud model store.");
            }
            else if (clock.GetUtcNow() - persisted.StartedAt > TimeSpan.FromMinutes(25))
            {
                persisted.State = ModelImportStates.Failed;
                persisted.Error = "The host restarted while this build was running and the build did not finish. Try again.";
                persisted.EndedAt = clock.GetUtcNow();
            }
            await store.SaveModelImportJobAsync(persisted, ct);
        }
        return persisted;
    }

    private Task PersistAsync(Job job, CancellationToken ct) =>
        store.SaveModelImportJobAsync(job.Snapshot(), ct);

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
            else if (request.Kind == ModelPrimitives.Chair && request.Armrests)
                args.Add("--armrests");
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
            if (await CheckAndListAsync(job))
                logger.LogInformation("Custom programmatic model {Id} built ({Category}/{Kind})", job.ModelId, request.Category, request.Kind);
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

    private static async Task<bool> HasExpectedMagicHeaderAsync(IFormFile file, string ext, CancellationToken ct)
    {
        var header = new byte[24];
        await using var stream = file.OpenReadStream();
        var read = await stream.ReadAsync(header.AsMemory(0, header.Length), ct);
        if (ext == ".glb")
            return read >= 4 && header[0] == (byte)'g' && header[1] == (byte)'l' && header[2] == (byte)'T' && header[3] == (byte)'F';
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
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        psi.Environment["PYTHONUTF8"] = "1";
        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"{exe} did not start.");
        string? lastJson = null;
        void Line(string? line, bool stdout)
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
        process.OutputDataReceived += (_, e) => Line(e.Data, stdout: true);
        process.ErrorDataReceived += (_, e) => Line(e.Data, stdout: false);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            job.AddLog("Stopped: took longer than 20 minutes.");
            return (124, lastJson);
        }
        return (process.ExitCode, lastJson);
    }

    public void Dispose() => _one.Dispose();

    private sealed class Job(string id, string modelId, string fileName, long bytes, DateTimeOffset started,
        string[]? steps = null, bool primitive = false)
    {
        /// <summary>This job's own steps: every one for an upload, fewer for a creature made from code.</summary>
        private readonly string[] _order = steps ?? ModelImportSteps.All;
        private readonly Lock _lock = new();
        private readonly Dictionary<string, string> _steps = (steps ?? ModelImportSteps.All).ToDictionary(s => s, _ => ModelImportStates.Pending);
        private readonly Queue<string> _log = new();
        private string _state = ModelImportStates.Running;
        private string? _error;

        public string Id { get; } = id;
        public string ModelId { get; } = modelId;
        public string FileName { get; } = fileName;
        public string? RemoteJobId { get; set; }
        public ModelImportResultDto? Result { get; set; }
        public DateTimeOffset? EndedAt { get; set; }

        /// <summary>Marks <paramref name="step"/> running and every earlier pending step done.</summary>
        public void Begin(string step)
        {
            lock (_lock)
            {
                // a step the tool reports that this job does not show (an upload's "skin" on a creature made from code)
                if (!_steps.ContainsKey(step))
                    return;
                foreach (var s in _order.TakeWhile(s => s != step))
                    if (_steps[s] is ModelImportStates.Pending or ModelImportStates.Running)
                        _steps[s] = ModelImportStates.Done;
                _steps[step] = ModelImportStates.Running;
            }
        }

        public void Finish(string step, bool ok)
        {
            lock (_lock)
                _steps[step] = ok ? ModelImportStates.Done : ModelImportStates.Failed;
        }

        public void Fail(string error)
        {
            lock (_lock)
            {
                foreach (var s in _order.Where(s => _steps[s] == ModelImportStates.Running))
                    _steps[s] = ModelImportStates.Failed;
                _state = ModelImportStates.Failed;
                _error = error;
            }
        }

        public void Done(DateTimeOffset at)
        {
            lock (_lock)
            {
                _state = ModelImportStates.Done;
                EndedAt = at;
            }
        }

        /// <summary>Copies a remote job's steps and log (the UNITE tools service) over this one's.</summary>
        public void Mirror(IEnumerable<(string Name, string State)> steps, IEnumerable<string> log)
        {
            lock (_lock)
            {
                foreach (var (name, state) in steps)
                    if (_steps.ContainsKey(name) && ModelImportStates.All.Contains(state))
                        _steps[name] = state;
                _log.Clear();
                foreach (var line in log.TakeLast(LogLines))
                    _log.Enqueue(line.Length > 400 ? line[..400] + "…" : line);
            }
        }

        public void AddLog(string line)
        {
            lock (_lock)
            {
                _log.Enqueue(line.Length > 400 ? line[..400] + "…" : line);
                while (_log.Count > LogLines)
                    _log.Dequeue();
            }
        }

        public ModelImportJobDto Snapshot()
        {
            lock (_lock)
            {
                return new ModelImportJobDto
                {
                    Id = Id,
                    ModelId = ModelId,
                    FileName = FileName,
                    Bytes = bytes,
                    Primitive = primitive,
                    RemoteJobId = RemoteJobId,
                    State = _state,
                    StartedAt = started,
                    EndedAt = EndedAt,
                    Steps = _order.Select(s => new ModelImportStepDto { Name = s, State = _steps[s] }).ToList(),
                    Log = [.. _log],
                    Result = Result,
                    Error = _error,
                };
            }
        }
    }
}
