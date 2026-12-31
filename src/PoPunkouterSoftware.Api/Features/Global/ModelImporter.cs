using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>What the factory does with an uploaded mesh once it is a model: train it, and close the request it answers.</summary>
public sealed record MeshHandover(bool Train, string? Request);

/// <summary>
/// Step 1 · Add a model (RULES.md C1): an uploaded rigged skinned mesh goes through the UNITE pipeline on this PC —
/// <c>unite/tools/unite_import.py</c> (read the rig, work out bodies/joints/masses/roles, bind the skin), then
/// <c>check_creatures.py</c> and <c>build_skin.py --check</c>, then the crawl's <c>--only unite</c> step so the model
/// shows on Step 1. Only when this app runs on the PC (Development, the repo beside it): the importer needs Python,
/// Blender for FBX and write access to <c>unite/creatures</c>. One import at a time; jobs live in memory.
/// Every process gets its arguments as a list (no shell), and the model id is validated before it reaches one.
/// On the Azure site (owner, 2026-12-09) a model made from code (preset or AI/custom MJCF) is built by the UNITE tools
/// service (<see cref="UniteToolsClient"/>) into the blob store (<see cref="UniteCloudCreatures"/>); this class only
/// follows its job so the page reads the same steps and log either way. An uploaded rigged mesh goes the same way
/// (phase 5): the site stages the file in its own blob store (<see cref="UniteUploadStaging"/>) and the service, which
/// has Blender, runs <c>unite_import.py</c> on it.
/// </summary>
public sealed partial class ModelImporter(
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

    /// <summary>The largest mesh file this PC takes.</summary>
    public const int LocalMaxMegabytes = 500;
    private const int CloudMaxMegabytes = 200;
    private const int LogLines = 60;
    private const string Uv = "uv";
    private static readonly string[] ToolPackages = ["mujoco==4.2.0", "numpy==2.5.5", "pyyaml==6.0.4", "pillow==13.0.0"];

    /// <summary>unite_gallery.py also needs onnxruntime: without it the script prints "Skipped" and exits 0, so a new model
    /// never reaches gallery.json and its 3D player says "no 3D build yet".</summary>
    private static readonly string[] GalleryPackages = [.. ToolPackages, "onnxruntime==1.32.0"];

    private readonly ConcurrentDictionary<string, Job> _jobs = new();
    private readonly SemaphoreSlim _one = new(1, 1);

    private string? ToolsDir => local.RepoRoot is { } root ? UnitePaths.ToolsDir(root) : null;

    /// <summary>True when the UNITE tools run on this PC (Development with the repo); otherwise the tools service runs them.</summary>
    public bool IsLocal => env.IsDevelopment() && local.RepoRoot is not null && !tools.UseOnPc;

    private int MaxMegabytes => IsLocal ? LocalMaxMegabytes : CloudMaxMegabytes;

    /// <summary>Null when a rigged mesh can be uploaded here, else why not (plain words for the page).</summary>
    public string? Unavailable =>
        !IsLocal
            ? tools.IsConfigured && staging.IsAvailable
                ? null
                : "Uploading a rigged mesh needs the UNITE tools service and the site's blob store, which are not set up on this host."
            : !File.Exists(Path.Combine(ToolsDir!, "unite_import.py"))
                ? "The UNITE importer (unite/tools/unite_import.py) is not in this copy of the repo yet: pull the latest master."
                : null;

    /// <summary>Null when a model can be made from code (preset or MJCF) here or through the tools service, else why not.</summary>
    public string? PrimitiveUnavailable =>
        IsLocal
            ? File.Exists(Path.Combine(ToolsDir!, "unite_primitive.py"))
                ? null
                : "The UNITE creature generator (unite/tools/unite_primitive.py) is not in this copy of the repo yet: pull the latest master."
            : tools.IsConfigured
                ? null
                : "Adding a model needs the UNITE tools service, which is not set up on this host (UniteTools:BaseUrl, UniteTools:ApiKey).";

    public ModelImportStatusDto Status(bool aiAvailable = false, string? aiReason = null) => new()
    {
        Available = PrimitiveUnavailable is null,
        AiAvailable = aiAvailable,
        AiReason = aiReason,
        Reason = PrimitiveUnavailable,
        UploadAvailable = Unavailable is null,
        UploadReason = Unavailable,
        BlenderAvailable = !IsLocal || HasBlender(),
        Cloud = !IsLocal,
        MaxMegabytes = MaxMegabytes,
        Jobs = _jobs.Values.Select(j => j.Snapshot()).OrderByDescending(j => j.StartedAt).Take(10).ToList(),
    };

    /// <summary>Status merged with recent jobs persisted in Table Storage (survives Azure F1 recycles).</summary>
    public async Task<ModelImportStatusDto> StatusAsync(bool aiAvailable = false, string? aiReason = null, CancellationToken ct = default)
    {
        var status = Status(aiAvailable, aiReason);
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
                    return $"A model called '{id}' already exists. Pick another id, or tick 'Replace a model that already has this id' under Advanced.";
            }
        }
        return null;
    }

    /// <summary>Collects all known UNITE model ids (catalogue, cloud store, and local creature contracts).</summary>
    private HashSet<string> KnownModelIds()
    {
        var ids = data.LoadUnite().Creatures
            .Select(c => c.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var c in cloud.Current.Unite)
        {
            if (!string.IsNullOrWhiteSpace(c.Id))
                ids.Add(c.Id);
        }
        if (IsLocal && local.RepoRoot is { } root)
        {
            var creaturesRoot = UnitePaths.CreaturesRoot(root);
            if (creaturesRoot is not null && Directory.Exists(creaturesRoot))
            {
                foreach (var dir in Directory.EnumerateDirectories(creaturesRoot))
                {
                    if (File.Exists(Path.Combine(dir, "contract.json")))
                        ids.Add(Path.GetFileName(dir));
                }
            }
        }
        return ids;
    }

    /// <summary>Enforces <see cref="UniteLimits.MaxModels"/> for new models while still allowing replacing an existing id.</summary>
    private string? CheckModelLimit(string id, bool force)
    {
        var existing = KnownModelIds();
        if (force && existing.Contains(id))
            return null;
        return existing.Count >= UniteLimits.MaxModels
            ? $"The maximum of {UniteLimits.MaxModels} models has been reached. Delete a model on UNITE Home before adding another."
            : null;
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

    private const string NoBlender = "Importing an .fbx requires Blender on this PC (not found in Program Files, PATH or BLENDER env var). Install Blender or export as .glb.";

    /// <summary>Saves the upload and starts the pipeline in the background; the page polls <see cref="Get"/>.</summary>
    public async Task<(ModelImportJobDto? Job, string? Problem)> StartAsync(IFormFile file, string id, double? heightM, double? massKg,
        string convention, string forward = "auto", bool force = false, bool neutralPose = false,
        MeshHandover? handover = null, CancellationToken ct = default)
    {
        if (Unavailable is { } why)
            return (null, why);
        if (ValidateId(id, force) is { } bad)
            return (null, bad);
        if (CheckModelLimit(id, force) is { } limit)
            return (null, limit);
        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (!ModelImportFields.Extensions.Contains(ext) && !(ext == ModelImportFields.Zip && IsLocal))
            return (null, IsLocal ? "Upload a rigged mesh as .glb, .fbx or a .zip of one." : "Upload a rigged mesh as .glb or .fbx.");
        if (handover?.Request is { } asked && IsLocal
            && (!FactoryCharacters.IsValidRequestId(asked) || FactoryStatusReader.ReadFile(local.RepoRoot).Requests.All(r => r.Id != asked)))
            return (null, "The request this mesh was for is not on the Training page any more. Open Add model without it.");
        if (ext == ".fbx" && IsLocal && !HasBlender())
            return (null, NoBlender);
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
            _ = Task.Run(() => RunAsync(job, path, heightM, massKg, convention, forward, force, neutralPose, handover), CancellationToken.None);
            return (job.Snapshot(), null);
        }
        catch (Exception ex)
        {
            _one.Release();
            logger.LogWarning(ex, "Model upload {Id} failed", id);
            return (null, $"The upload could not be saved: {ex.Message}");
        }
    }

    /// Makes a non-skinned creature or object from a built-in preset (<c>unite_primitive.py</c>): writes its MuJoCo shapes,
    /// joints and motors with no rig and no skin, then the same checks and catalogue step as an upload.
    /// </summary>
    public async Task<(ModelImportJobDto? Job, string? Problem)> StartPrimitiveAsync(ModelPrimitiveRequest request, CancellationToken ct = default)
    {
        if (PrimitiveUnavailable is { } why)
            return (null, why);
        if (ValidateId(request.Id, request.Force) is { } bad)
            return (null, bad);
        if (CheckModelLimit(request.Id, request.Force) is { } limit)
            return (null, limit);
        if (!await _one.WaitAsync(0, ct))
            return (null, "Another model is being added. Wait for it to finish.");

        var label = request.Kind switch
        {
            ModelPrimitives.Worm => $"{request.Segments}-segment worm (made from code)",
            ModelPrimitives.Spider => $"{request.Legs}-legged spider (made from code)",
            ModelPrimitives.Chair => $"{(request.Passive ? "rigid " : "jointed ")}{(request.Armrests ? "armchair" : "chair")} (made from code)",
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
    /// Saves a custom/AI-generated programmatic MJCF model into <c>unite/creatures/&lt;id&gt;</c> via
    /// <c>unite_primitive.py custom</c> (no rig, no skin), then runs the UNITE checks and refreshes the catalogue.
    /// </summary>
    public async Task<(ModelImportJobDto? Job, string? Problem)> StartCustomPrimitiveAsync(ModelCustomCreateRequest request, CancellationToken ct = default)
    {
        if (PrimitiveUnavailable is { } why)
            return (null, why);
        if (ValidateId(request.Id, request.Force) is { } bad)
            return (null, bad);
        if (CheckModelLimit(request.Id, request.Force) is { } limit)
            return (null, limit);
        if (request.GenerateMesh && IsLocal && !HasBlender())
            return (null, "Generating a skinned mesh requires Blender on this PC (not found in Program Files, PATH or BLENDER env var). Uncheck 'Generate skinned mesh' or install Blender.");
        if (!await _one.WaitAsync(0, ct))
            return (null, "Another model is being added. Wait for it to finish.");

        var meshNote = request.GenerateMesh ? "skinned mesh (Blender)" : "no mesh";
        var label = string.IsNullOrWhiteSpace(request.AiModel)
            ? $"Custom programmatic {request.Category} ({meshNote})"
            : $"AI-generated {request.Category} ({request.AiModel}, {meshNote})";
        var steps = request.GenerateMesh ? ModelImportSteps.CustomSkinned : ModelImportSteps.Primitive;
        var job = new Job(Guid.NewGuid().ToString("N")[..12], request.Id, label, request.Mjcf.Length, clock.GetUtcNow(),
            steps, primitive: !request.GenerateMesh);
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
                generateMesh = request.GenerateMesh,
            }), CancellationToken.None);
        return (job.Snapshot(), null);
    }

    /// <summary>
    /// Progressively generates or adds detail to a model's skinned mesh (<c>skin.glb</c>) via headless Blender
    /// (<c>unite_blender_skin.py --refine</c>). Each run increments <c>detail_level</c> (0 → 1 → 2 → 3 → …) without
    /// altering physics or invalidating trained brains.
    /// </summary>
    public async Task<(ModelImportJobDto? Job, string? Problem)> StartRefineMeshAsync(string id, CancellationToken ct = default)
    {
        if (!ModelPrimitives.IsValidModelId(id))
            return (null, "Invalid model id.");
        if (string.Equals(id, UniteCreatures.R1, StringComparison.Ordinal))
            return (null, "Unitree R1 uses its official Unitree CAD meshes; Blender mesh refinement is disabled for unitree_r1_a5.");

        var hasLocalContract = IsLocal && local.RepoRoot is { } localRoot
            && File.Exists(Path.Combine(UnitePaths.CreatureDir(localRoot, id), "contract.json"));

        if (!IsLocal || (!hasLocalContract && tools.IsConfigured && cloud.Current.Has(id)))
        {
            if (!tools.IsConfigured)
                return (null, "Adding mesh detail in Azure needs the UNITE tools service (UniteTools:BaseUrl and UniteTools:ApiKey are not set).");
            if (!await _one.WaitAsync(0, ct))
                return (null, "Another model build or mesh refinement is already running. Wait for it to finish.");

            var remoteJob = new Job(Guid.NewGuid().ToString("N")[..12], id, $"Refine {id} mesh (Blender)", 0, clock.GetUtcNow(),
                ModelImportSteps.RefineMesh, primitive: false);
            _jobs[remoteJob.Id] = remoteJob;
            await PersistAsync(remoteJob, ct);
            _ = Task.Run(() => RunRemoteAsync(remoteJob, new { mode = "refine", id }), CancellationToken.None);
            return (remoteJob.Snapshot(), null);
        }
        if (local.RepoRoot is not { } root)
            return (null, "Adding Blender mesh detail runs on your PC (localhost:8000).");
        if (!HasBlender())
            return (null, "Adding mesh detail requires Blender on this PC (not found in Program Files, PATH or BLENDER env var).");
        var contractPath = Path.Combine(UnitePaths.CreatureDir(root, id), "contract.json");
        if (!File.Exists(contractPath))
            return (null, $"Model '{id}' does not have a local UNITE contract under unite/creatures/{id}.");
        if (!File.Exists(Path.Combine(ToolsDir!, "unite_blender_skin.py")))
            return (null, "The Blender mesh detail tool (unite/tools/unite_blender_skin.py) is missing.");
        if (!await _one.WaitAsync(0, ct))
            return (null, "Another model build or mesh refinement is already running. Wait for it to finish.");

        var job = new Job(Guid.NewGuid().ToString("N")[..12], id, $"Refine {id} mesh (Blender)", 0, clock.GetUtcNow(),
            ModelImportSteps.RefineMesh, primitive: false);
        _jobs[job.Id] = job;
        await PersistAsync(job, ct);
        _ = Task.Run(() => RunRefineMeshAsync(job), CancellationToken.None);
        return (job.Snapshot(), null);
    }

    /// <summary>
    /// Pulls a cloud-refined visual mesh overlay (<c>skin.glb</c>, <c>source.blend</c>, metadata) from
    /// <c>stpobrains/creatures/&lt;id&gt;/files/</c> into the local repo copy and refreshes the local catalogue.
    /// </summary>
    public async Task<(MeshSyncResultDto? Result, string? Problem)> SyncCloudMeshToLocalAsync(string id, CancellationToken ct = default)
    {
        if (!ModelPrimitives.IsValidModelId(id))
            return (null, "Invalid model id.");
        if (string.Equals(id, UniteCreatures.R1, StringComparison.Ordinal))
            return (null, "Unitree R1 uses its official Unitree CAD meshes.");
        if (!IsLocal || local.RepoRoot is not { } root)
            return (null, "Syncing a cloud mesh to git runs only on your PC (localhost:8000).");

        var creatureDir = UnitePaths.CreatureDir(root, id);
        if (!File.Exists(Path.Combine(creatureDir, "contract.json")))
            return (null, $"Model '{id}' is not in local unite/creatures/{id}.");

        var synced = await cloud.DownloadMeshOverlayAsync(id, creatureDir, ct);
        if (synced == 0)
            return (null, $"No cloud-refined mesh files were found in stpobrains for '{id}'.");

        var overlay = await store.GetMeshOverlayAsync(id, ct);
        var localLevel = UniteInventoryService.ReadSkinDetailLevel(root, id);
        var level = Math.Max(localLevel, overlay?.DetailLevel ?? 0);

        // Best-effort refresh of local turntable & unite.json so localhost UI reflects the pulled mesh immediately.
        var gallery = Path.Combine(root, "scripts", "global", "unite_gallery.py");
        if (File.Exists(gallery))
            await ProcessRunner.RunAsync(Uv, [.. UniteToolRunner.UvArgs(GalleryPackages), gallery, "--creature", id], root, TimeSpan.FromMinutes(3), ct: ct);
        var crawl = Path.Combine(root, "scripts", "global", "build_global_data.py");
        if (File.Exists(crawl))
            await ProcessRunner.RunAsync("python", ["-X", "utf8", crawl, "--only", "unite"], root, TimeSpan.FromMinutes(2), ct: ct);

        return (new MeshSyncResultDto
        {
            ModelId = id,
            DetailLevel = level,
            FilesSynced = synced,
            Message = $"Synced {synced} mesh file(s) for {id} (Lv {level}) into unite/creatures/{id}.",
        }, null);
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
