using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.JSInterop;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

public partial class ModelImportPanel
{
    /// <summary>Raised when a model finished importing or building, so UNITE Home reloads its list.</summary>
    [Parameter] public EventCallback<string> OnImported { get; set; }

    [Parameter] public EventCallback OnClose { get; set; }

    /// <summary>
    /// Raised when a build starts (its job id and model id). This panel follows the build only while it is on screen;
    /// the page takes over if the drawer is closed first.
    /// </summary>
    [Parameter] public EventCallback<(string JobId, string ModelId)> OnBuildStarted { get; set; }

    /// <summary>Raised when a build failed: there is nothing left for the page to follow.</summary>
    [Parameter] public EventCallback OnBuildFailed { get; set; }

    /// <summary>"Add a behaviour" on the finished model (its id): the next step after adding a model.</summary>
    [Parameter] public EventCallback<string> OnAddBehaviour { get; set; }

    /// <summary>Opens on the mesh upload (a link from one of the factory's requests) instead of the description.</summary>
    [Parameter] public bool StartWithUpload { get; set; }

    /// <summary>The description to start with.</summary>
    [Parameter] public string? StartText { get; set; }

    /// <summary>The factory request the mesh is for; it closes once the model is built.</summary>
    [Parameter] public string? RequestId { get; set; }

    private FactoryRequestDto? _request;

    /// <summary>The local PC unpacks .zip meshes and hands off local mesh requests.</summary>
    private bool CanHandOver => _status is { Cloud: false };

    /// <summary>Software Factory queue mutations (<c>POST /api/global/factory/restart</c>) are Azure-only.</summary>
    private bool CanQueueInCloudFactory => _status is { Cloud: true };
    private bool _train = true;

    private sealed record Choice(string Value, string Text);
    private sealed record ModeChoice(string Value, string Text, string Hint);
    private sealed record IntChoice(int Value, string Text);
    private sealed record ExamplePrompt(string Label, string Prompt, string MotionMode, string Kind);

    private static readonly Choice[] Forwards =
    [
        new("auto", "Auto-detect"),
        new("+z", "glTF +Z (standard)"),
        new("-z", "glTF -Z"),
        new("+x", "glTF +X"),
        new("-x", "glTF -X"),
        new("+y", "glTF +Y"),
        new("-y", "glTF -Y"),
    ];

    private const string ModeDescribe = "describe";
    private const string ModePrimitive = "primitive";
    private const string ModeUpload = "upload";

    private static readonly ModeChoice[] Modes =
    [
        new(ModeDescribe, "Describe it (AI)", "Describe a creature or object in words; AI builds it and starts training in one click"),
        new(ModePrimitive, "Pick a preset", "Instant ready-made humanoid, worm, spider, chair or cabinet"),
        new(ModeUpload, "Upload a rigged mesh", "Your own .glb or .fbx with a skeleton, or a .zip of it with its textures"),
    ];

    private static readonly Choice[] PrimitiveKinds =
    [
        new(ModelPrimitives.Humanoid, "Humanoid (bipedal, 18 motors)"),
        new(ModelPrimitives.Worm, "Worm (capsule segments)"),
        new(ModelPrimitives.Spider, "Spider (articulated legs)"),
        new(ModelPrimitives.Chair, "Chair (jointed legs, 8 motors)"),
        new(ModelPrimitives.Cabinet, "Cabinet (hinged doors + drawer)"),
    ];

    private static readonly IntChoice[] SpiderLegChoices =
    [
        new(8, "8 legs (arachnid socket)"),
        new(6, "6 legs (insect / free socket)"),
        new(4, "4 legs (free socket)"),
    ];

    private static readonly IntChoice[] CabinetDoorChoices =
    [
        new(2, "2 hinged doors + drawer"),
        new(1, "1 hinged door + drawer"),
    ];

    private static readonly Choice[] MotionModes =
    [
        new("auto", "Let AI decide (jointed & motorized by default)"),
        new("motorized_creature", "Motorized creature (joints + actuators)"),
        new("articulated_object", "Jointed household item (joints + motors to move)"),
        new("rigid_object", "Rigid object (0 joints, static furniture/prop)"),
    ];

    private static readonly Choice[] Archetypes =
    [
        new("auto", "Auto-detect"),
        new("humanoid", "Humanoid (bipedal, 2 legs)"),
        new("free", "Free (any joints / object)"),
        new("arachnid", "Arachnid (8 legs, 24 joints)"),
        new("worm", "Worm (segmented crawler)"),
        new("quadruped", "Quadruped (4 legs, 12 joints)"),
        new("wheeled", "Wheeled rover / cart"),
    ];

    private static readonly ExamplePrompt[] ExamplePrompts =
    [
        new("Walking humanoid", "Bipedal humanoid robot with articulated torso, head, arms, hips, knees, and ankles built for stable upright walking.", "motorized_creature", "humanoid"),
        new("8-legged spider", "A black widow spider with an ellipsoid thorax and abdomen, red stripe, 4 red eyes, and 8 articulated three-segment legs.", "motorized_creature", "arachnid"),
        new("4-segment worm", "A bright teal 4-segment segmented worm with two eyes and pitch/yaw motors between segments.", "motorized_creature", "worm"),
        new("Dining chair", "A sturdy wooden dining chair with 4 articulated legs (hip and knee hinges), padded slate-blue seat cushion, and slatted backrest so it can walk and move around.", "articulated_object", "free"),
        new("Storage cabinet", "A wooden storage cabinet with two hinged front doors, metal handles, interior shelves, and a sliding top drawer.", "articulated_object", "free"),
    ];

    private string _mode = ModeDescribe;
    private string _primitiveKind = ModelPrimitives.Humanoid;
    private int _segments = ModelPrimitives.DefaultSegments;
    private int _legs = ModelPrimitives.DefaultLegs;
    private bool _armrests;
    private int _doors = ModelPrimitives.DefaultDoors;
    private bool _passive;

    private string _prompt = "";
    private string _motionMode = "auto";
    private string _genKind = "auto";
    private bool _generateMesh;
    private string _feedback = "";
    private ModelGeneratePreviewDto? _preview;
    private ElementReference _previewCanvas;
    private IJSObjectReference? _previewModule;
    private int _previewViewerId;
    private bool _previewDirty;
    private bool _previewBusy;

    private ModelImportStatusDto? _status;
    private ModelImportJobDto? _job;
    private IBrowserFile? _file;
    private string _id = "";
    private string _forward = "auto";
    private bool _neutralPose;
    private double? _heightM;
    private double? _massKg;
    private bool _busy;
    private bool _startingStarter;
    private string? _starterStatus;
    private string? _problem;
    private string? _error;
    private bool _advancedOpen;
    private readonly Dictionary<string, bool> _starterOverrides = new(StringComparer.Ordinal);
    private string _customStarterText = "";
    private readonly CancellationTokenSource _stop = new();
    private Task? _poll;

    private sealed record StarterChipOption(string Key, string Label, string? BuiltInSkill, string? CustomPrompt, bool DefaultOn);

    private string EffectiveStarterKind => _mode switch
    {
        ModeDescribe => !string.IsNullOrWhiteSpace(_preview?.Kind) ? _preview!.Kind!
            : _genKind != "auto" ? _genKind
            : _prompt.Contains("humanoid", StringComparison.OrdinalIgnoreCase) || _prompt.Contains("biped", StringComparison.OrdinalIgnoreCase) ? "humanoid"
            : _prompt.Contains("spider", StringComparison.OrdinalIgnoreCase) ? "arachnid"
            : _prompt.Contains("worm", StringComparison.OrdinalIgnoreCase) ? "worm"
            : "free",
        ModePrimitive => _primitiveKind switch
        {
            ModelPrimitives.Humanoid => "humanoid",
            ModelPrimitives.Worm => "worm",
            ModelPrimitives.Spider => "arachnid",
            _ => "free",
        },
        _ => "humanoid",
    };

    private bool IsEffectiveRigid => _mode switch
    {
        ModeDescribe => _motionMode == "rigid_object" || (_preview is not null && _preview.Joints == 0),
        ModePrimitive => _passive && _primitiveKind is ModelPrimitives.Chair or ModelPrimitives.Cabinet,
        _ => false,
    };

    private List<StarterChipOption> StarterChipOptions
    {
        get
        {
            if (IsEffectiveRigid)
                return [];

            var kind = EffectiveStarterKind;
            var opts = new List<StarterChipOption>();
            switch (kind)
            {
                case "quadruped":
                case "humanoid":
                    opts.Add(new("skill:walk", "Walk (built-in)", "walk", null, DefaultOn: true));
                    opts.Add(new("skill:stand", "Stand (built-in)", "stand", null, DefaultOn: false));
                    break;
                case "worm":
                    opts.Add(new("skill:crawl_patrol", "Crawl patrol (built-in)", "crawl_patrol", null, DefaultOn: true));
                    break;
                case "arachnid":
                    opts.Add(new("skill:walk", "Walk / scuttle (built-in)", "walk", null, DefaultOn: true));
                    opts.Add(new("skill:stand", "Stand (built-in)", "stand", null, DefaultOn: false));
                    break;
                case "wheeled":
                    opts.Add(new("skill:walk", "Drive forward (built-in)", "walk", null, DefaultOn: true));
                    break;
                default:
                    opts.Add(new("skill:walk", "Walk (built-in)", "walk", null, DefaultOn: true));
                    opts.Add(new("skill:stand", "Stand (built-in)", "stand", null, DefaultOn: false));
                    break;
            }

            if (_mode == ModeDescribe && !string.IsNullOrWhiteSpace(_prompt))
            {
                var defaultCustom = opts.All(o => !o.DefaultOn);
                opts.Add(new("from:prompt", "From description (AI)", null, _prompt.Trim(), DefaultOn: defaultCustom));
            }
            return opts;
        }
    }

    private bool HasSelectedStarter =>
        !IsEffectiveRigid && (StarterChipOptions.Any(IsStarterSelected) || !string.IsNullOrWhiteSpace(_customStarterText));

    private bool IsStarterSelected(StarterChipOption opt) =>
        _starterOverrides.TryGetValue(opt.Key, out var on) ? on : opt.DefaultOn;

    private void ToggleStarter(StarterChipOption opt) =>
        _starterOverrides[opt.Key] = !IsStarterSelected(opt);

    private string IdHint => _status is { Cloud: true }
        ? $"2–32 lowercase letters, digits or _ (no -); kept in the cloud model store as creatures/{(string.IsNullOrEmpty(_id) ? "<id>" : _id)}"
        : $"2–32 lowercase letters, digits or _ (no -); becomes unite/creatures/{(string.IsNullOrEmpty(_id) ? "<id>" : _id)}";

    protected override async Task OnInitializedAsync()
    {
        try
        {
            _status = await Api.GetModelImportsAsync(_stop.Token);
            _prompt = StartText ?? "";
            if (StartWithUpload)
                _mode = ModeUpload;
            else if (_status is { AiAvailable: false })
                _mode = ModePrimitive;
            if (RequestId is { Length: > 0 })
                await LoadRequestAsync(RequestId);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException)
        {
            _error = $"Could not check whether models can be added here: {FriendlyError.Describe(ex)}";
        }
    }

    private async Task LoadRequestAsync(string id)
    {
        try
        {
            _request = (await Api.GetFactoryAsync(_stop.Token))?.Requests.FirstOrDefault(r => r.Id == id && r.IsOpen);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException)
        {
            _request = null; // the mesh can still be added, only not for the request
        }
    }

    private async Task OnModeChangedAsync(string next)
    {
        if (next == _mode)
            return;
        await DisposePreviewViewerAsync();
        _preview = null;
        _problem = null;
        _advancedOpen = false;
        _starterOverrides.Clear();
        _customStarterText = "";
        _id = "";
        _file = null; // the file input is made anew, empty
        _mode = next;
    }

    private async Task FollowAsync(ModelImportJobDto job)
    {
        _job = job;
        _advancedOpen = false;
        await OnBuildStarted.InvokeAsync((job.Id, job.ModelId));
        _poll = PollAsync(job.Id);
    }

    private void IdProblem(string example)
    {
        _problem = $"The model id must be 2 to 32 lowercase letters, digits or _ (no -), starting with a letter, like {example}.";
        _advancedOpen = true;
    }

    private void OnPresetKindChanged(object? value)
    {
        if (_id == SuggestedPresetId())
            _id = "";
        _primitiveKind = value?.ToString() ?? ModelPrimitives.Worm;
        _passive = false;
        _starterOverrides.Clear();
        _problem = null;
    }

    private string SuggestedPresetId() => _primitiveKind switch
    {
        ModelPrimitives.Humanoid => "humanoid",
        ModelPrimitives.Worm => $"worm{_segments}",
        ModelPrimitives.Spider => $"spider{_legs}",
        ModelPrimitives.Chair => _armrests ? "armchair" : "wood_chair",
        ModelPrimitives.Cabinet => $"cabinet_{_doors}d",
        _ => "custom_model",
    };

    private void OnFile(InputFileChangeEventArgs e)
    {
        _file = e.File;
        _problem = null;
        if (string.IsNullOrEmpty(_id))
            _id = _request?.Character is { Length: > 0 } character ? character : ModelImportNames.SuggestId(_file.Name);
    }

    /// <summary>A .zip is unpacked on the PC only.</summary>
    private string[] Accept => CanHandOver ? [.. ModelImportFields.Extensions, ModelImportFields.Zip] : ModelImportFields.Extensions;

    private async Task StartAsync()
    {
        _problem = null;
        if (_file is null)
        {
            _problem = "Choose a mesh file.";
            return;
        }
        var ext = Path.GetExtension(_file.Name).ToLowerInvariant();
        if (!Accept.Contains(ext))
        {
            _problem = $"Upload a rigged mesh as {string.Join(", ", Accept)}.";
            return;
        }
        if (!ModelPrimitives.IsValidModelId(_id))
        {
            IdProblem("my_robot");
            return;
        }
        var max = (_status?.MaxMegabytes ?? 200) * 1024L * 1024L;
        if (_file.Size > max)
        {
            _problem = $"The file is larger than {_status?.MaxMegabytes ?? 200} MB.";
            return;
        }
        _busy = true;
        try
        {
            var (job, problem) = await UploadAsync();
            if (job is null)
            {
                Refused(problem);
                return;
            }
            await FollowAsync(job);
        }
        catch (Exception ex) when (ex is JSException or System.Text.Json.JsonException)
        {
            _problem = $"The upload failed: {FriendlyError.Describe(ex)}";
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task StartPrimitiveAsync()
    {
        _problem = null;
        if (string.IsNullOrWhiteSpace(_id))
            _id = SuggestedPresetId();
        if (!ModelPrimitives.IsValidModelId(_id))
        {
            IdProblem("worm3 or wood_chair");
            return;
        }
        if (_primitiveKind == ModelPrimitives.Worm && _segments is < ModelPrimitives.MinSegments or > ModelPrimitives.MaxSegments)
        {
            _problem = $"A worm has {ModelPrimitives.MinSegments} to {ModelPrimitives.MaxSegments} segments.";
            return;
        }
        _busy = true;
        try
        {
            var (job, problem) = await Api.StartModelPrimitiveAsync(new ModelPrimitiveRequest
            {
                Id = _id.Trim(),
                Kind = _primitiveKind,
                Segments = _segments,
                Legs = _legs,
                Armrests = _armrests,
                Doors = _doors,
                Passive = _passive,
                Force = true,
            }, _stop.Token);
            if (job is null)
            {
                Refused(problem);
                return;
            }
            await DisposePreviewViewerAsync();
            await FollowAsync(job);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException)
        {
            _problem = $"The model could not be made: {FriendlyError.Describe(ex)}";
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task PollAsync(string id)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (_job is { State: ModelImportStates.Running } && await timer.WaitForNextTickAsync(_stop.Token))
            {
                try
                {
                    _job = await Api.GetModelImportAsync(id, _stop.Token) ?? _job;
                    _error = null;
                }
                catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException)
                {
                    _error = $"Lost track of the build for a moment: {FriendlyError.Describe(ex)}";
                }
                await InvokeAsync(StateHasChanged);
            }
            if (_job is { State: ModelImportStates.Done } done)
            {
                var selected = StarterChipOptions.Where(IsStarterSelected).ToList();
                var custom = _customStarterText.Trim();
                if ((selected.Count > 0 || custom.Length > 0) && _starterStatus is null)
                    await InvokeAsync(() => AutoCreateSelectedStartersAsync(done.ModelId, selected, custom));
                else
                    await InvokeAsync(() => OnImported.InvokeAsync(done.ModelId));
            }
            else if (_job is { State: ModelImportStates.Failed })
                await InvokeAsync(() => OnBuildFailed.InvokeAsync());
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private void Refused(string? problem)
    {
        _problem = problem ?? "The build could not be started.";
        if (_problem.Contains(" id", StringComparison.OrdinalIgnoreCase) || _problem.Contains("exists", StringComparison.OrdinalIgnoreCase))
            _advancedOpen = true;
    }

    private async Task Reset()
    {
        await DisposePreviewViewerAsync();
        _job = null;
        _file = null;
        _problem = null;
        if (_preview is not null)
            _previewDirty = true;
    }

    private async Task StartAnotherAsync()
    {
        await Reset();
        _preview = null;
        _previewDirty = false;
        _id = "";
        _prompt = "";
        _generateMesh = false;
        _feedback = "";
        _starterStatus = null;
        _starterOverrides.Clear();
        _customStarterText = "";
        _advancedOpen = false;
        _request = null;
    }

    private async Task AutoCreateSelectedStartersAsync(string modelId, List<StarterChipOption> selected, string customPrompt)
    {
        if (_startingStarter)
            return;
        _startingStarter = true;
        var created = new List<string>();
        var queued = 0;
        var notes = new List<string>();
        try
        {
            var modelName = UniteStepper.ModelName(modelId);
            var tasks = new List<(string? BuiltInSkill, string Title, string Requirements)>();
            foreach (var opt in selected)
            {
                if (!string.IsNullOrWhiteSpace(opt.BuiltInSkill))
                {
                    var label = BehaviourSkills.Label(opt.BuiltInSkill);
                    tasks.Add((opt.BuiltInSkill, $"{modelName}: {label}", $"Starter {label.ToLowerInvariant()} behaviour for {modelName}."));
                }
                else if (!string.IsNullOrWhiteSpace(opt.CustomPrompt))
                {
                    tasks.Add((null, $"{modelName} behavior", opt.CustomPrompt));
                }
            }
            if (!string.IsNullOrWhiteSpace(customPrompt))
                tasks.Add((null, $"{modelName}: {GlobalFormat.Shorten(customPrompt, 42)}", customPrompt));

            var startedLocal = false;
            foreach (var (builtIn, title, reqText) in tasks)
            {
                var isCustom = string.IsNullOrWhiteSpace(builtIn);
                var skill = isCustom ? BehaviourSkills.NewSkillId(title, modelId) : builtIn!;
                var req = new UniteBehaviourEditRequest
                {
                    Id = BehaviourSkills.MakeId(modelId, isCustom ? title : builtIn!),
                    Creature = modelId,
                    Skill = skill,
                    Title = GlobalFormat.Shorten(title, UniteBehaviourEditRequestValidator.MaxTitle),
                    Requirements = GlobalFormat.Shorten(reqText, UniteBehaviourEditRequestValidator.MaxRequirements),
                    Importance = 5,
                    Queued = true,
                };
                var (saved, problem) = await Api.SaveBehaviourAsync(req, isNew: true, _stop.Token);
                if (saved is null)
                {
                    notes.Add(problem ?? $"Could not create {title}.");
                    continue;
                }
                if (isCustom && saved.NeedsCode)
                {
                    var gen = await Api.GenerateBehaviourSkillAsync(saved.Id, ct: _stop.Token);
                    if (!gen.Ok)
                        notes.Add($"{saved.Title} saved as request ({gen.Message ?? "AI reward pending"}).");
                }
                if (CanQueueInCloudFactory)
                {
                    var (factoryStatus, queueProblem) = await Api.RestartFactoryBehaviourAsync(saved.Id, ct: _stop.Token);
                    if (factoryStatus is not null)
                        queued++;
                    else if (!string.IsNullOrWhiteSpace(queueProblem))
                        notes.Add($"{saved.Title} queue warning: {queueProblem}");
                }
                else if (!startedLocal && !saved.NeedsCode)
                {
                    var trainResp = await Api.TrainBehaviourAsync(saved.Id, new BehaviourTrainRequest
                    {
                        Target = TrainingTargets.Laptop,
                        Quick = true,
                    }, _stop.Token);
                    if (trainResp.Ok)
                    {
                        startedLocal = true;
                        queued++;
                    }
                    else if (!string.IsNullOrWhiteSpace(trainResp.Output))
                    {
                        notes.Add(GlobalFormat.FirstLine(trainResp.Output));
                    }
                }
                created.Add(saved.Title);
            }

            if (created.Count > 0)
            {
                var prefix = startedLocal ? "Started local training for" : queued > 0 ? "Auto-queued" : "Created";
                _starterStatus = $"{prefix} {string.Join(", ", created)}"
                    + (CanQueueInCloudFactory ? " in" : ".")
                    + (notes.Count > 0 ? $" ({string.Join(" · ", notes)})" : "");
            }
            else if (notes.Count > 0)
            {
                _problem = string.Join(" · ", notes);
            }
            await OnImported.InvokeAsync(modelId);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException)
        {
            _problem = $"Could not auto-create starter behaviors: {FriendlyError.Describe(ex)}";
            await OnImported.InvokeAsync(modelId);
        }
        finally
        {
            _startingStarter = false;
        }
    }

    private static (string Skill, string Title) StarterBehaviour(ModelImportResultDto result) =>
        string.Equals(result.Kind, ModelPrimitives.Worm, StringComparison.OrdinalIgnoreCase)
            ? ("crawl_patrol", "Crawl patrol")
            : ("stand", "Stand");

    private async Task StartStarterBehaviourAsync(string modelId, ModelImportResultDto result)
    {
        if (_startingStarter)
            return;
        _startingStarter = true;
        _problem = null;
        try
        {
            var (skill, title) = StarterBehaviour(result);
            var id = $"{modelId}_{skill}";
            var req = new UniteBehaviourEditRequest
            {
                Id = id,
                Creature = modelId,
                Skill = skill,
                Title = $"{UniteStepper.ModelName(modelId)}: {title}",
                Requirements = $"Starter {title.ToLowerInvariant()} behaviour for {UniteStepper.ModelName(modelId)}.",
                Importance = 5,
            };
            var (saved, problem) = await Api.SaveBehaviourAsync(req, isNew: true, _stop.Token);
            if (saved is null)
            {
                _problem = problem ?? $"Could not create {title} behaviour.";
                return;
            }
            if (CanQueueInCloudFactory)
            {
                var (_, queueProblem) = await Api.RestartFactoryBehaviourAsync(saved.Id, ct: _stop.Token);
                _starterStatus = queueProblem is null
                    ? $"Created and queued {saved.Title} at #1 in"
                    : $"Created {saved.Title} (queue warning: {queueProblem}). Track it in";
            }
            else
            {
                var trainResp = await Api.TrainBehaviourAsync(saved.Id, new BehaviourTrainRequest
                {
                    Target = TrainingTargets.Laptop,
                    Quick = true,
                }, _stop.Token);
                _starterStatus = trainResp.Ok
                    ? $"Started local training for {saved.Title}. Follow progress on UNITE Home or"
                    : $"Created {saved.Title} ({GlobalFormat.FirstLine(trainResp.Output)}). Track it in";
            }
            await OnImported.InvokeAsync(modelId);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException)
        {
            _problem = $"Could not start starter behaviour: {FriendlyError.Describe(ex)}";
        }
        finally
        {
            _startingStarter = false;
        }
    }

    private static string Mark(string state) => state switch
    {
        ModelImportStates.Done => "✓",
        ModelImportStates.Running => "…",
        ModelImportStates.Failed => "✗",
        _ => "○",
    };

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_poll is not null)
        {
            try
            {
                await _poll;
            }
            catch (OperationCanceledException) { }
        }
        await DisposeUploadAsync();
        await DisposePreviewViewerAsync();
        if (_previewModule is not null)
        {
            try { await _previewModule.DisposeAsync(); }
            catch (Exception ex) when (ex is JSException or ObjectDisposedException) { }
        }
        _stop.Dispose();
        GC.SuppressFinalize(this);
    }
}
