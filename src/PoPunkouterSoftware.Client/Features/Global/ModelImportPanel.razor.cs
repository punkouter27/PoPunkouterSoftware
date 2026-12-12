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

    private sealed record Choice(string Value, string Text);
    private sealed record ModeChoice(string Value, string Text, string Hint);
    private sealed record IntChoice(int Value, string Text);
    private sealed record ExamplePrompt(string Label, string Prompt, string MotionMode, string Kind);

    private static readonly Choice[] Skeletons =
    [
        new("ue5", "UE5 Mannequin (humanoid)"),
        new("generic", "Custom rig (any other creature)"),
        new("mixamo", "Mixamo (older humanoid files)"),
        new("auto", "Detect automatically"),
    ];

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
    private const string ReplaceLabel = "Replace a model that already has this id";

    private static readonly ModeChoice[] Modes =
    [
        new(ModeDescribe, "Describe it (AI)", "Describe a creature or object in words; AI builds it from simple shapes"),
        new(ModePrimitive, "Pick a preset", "A ready-made worm, spider, chair or cabinet"),
        new(ModeUpload, "Upload a rigged mesh", "Your own .glb or .fbx with a skeleton"),
    ];

    private static readonly Choice[] PrimitiveKinds =
    [
        new(ModelPrimitives.Worm, "Worm (capsule segments)"),
        new(ModelPrimitives.Spider, "Spider (articulated legs)"),
        new(ModelPrimitives.Chair, "Chair (rigid object)"),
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
        new("auto", "Let AI decide (creature or object)"),
        new("motorized_creature", "Motorized creature (joints + actuators)"),
        new("articulated_object", "Articulated object (hinged doors / drawers)"),
        new("rigid_object", "Rigid object (0 joints, static furniture/prop)"),
    ];

    private static readonly Choice[] Archetypes =
    [
        new("auto", "Auto-detect"),
        new("free", "Free (any joints / object)"),
        new("arachnid", "Arachnid (8 legs, 24 joints)"),
        new("worm", "Worm (segmented crawler)"),
        new("quadruped", "Quadruped (4 legs, 12 joints)"),
        new("wheeled", "Wheeled rover / cart"),
    ];

    private static readonly ExamplePrompt[] ExamplePrompts =
    [
        new("8-legged spider", "A black widow spider with an ellipsoid thorax and abdomen, red stripe, 4 red eyes, and 8 articulated three-segment legs.", "motorized_creature", "arachnid"),
        new("4-segment worm", "A bright teal 4-segment segmented worm with two eyes and pitch/yaw motors between segments.", "motorized_creature", "worm"),
        new("Dining chair", "A sturdy wooden dining chair with 4 legs, cross stretchers, padded slate-blue seat cushion, and slatted backrest.", "rigid_object", "free"),
        new("Storage cabinet", "A wooden storage cabinet with two hinged front doors, metal handles, interior shelves, and a sliding top drawer.", "articulated_object", "free"),
    ];

    private string _mode = ModeDescribe;
    private string _primitiveKind = ModelPrimitives.Worm;
    private int _segments = ModelPrimitives.DefaultSegments;
    private int _legs = ModelPrimitives.DefaultLegs;
    private bool _armrests;
    private int _doors = ModelPrimitives.DefaultDoors;
    private bool _passive;

    private string _prompt = "";
    private string _motionMode = "auto";
    private string _genKind = "auto";
    private string _feedback = "";
    private string _editableMjcf = "";
    private ModelGeneratePreviewDto? _preview;
    private ElementReference _previewCanvas;
    private IJSObjectReference? _previewModule;
    private int _previewViewerId;
    private bool _previewDirty;
    private bool _previewBusy;
    private bool _spin = true;
    private bool _wireframe;

    private ModelImportStatusDto? _status;
    private ModelImportJobDto? _job;
    private IBrowserFile? _file;
    private string _id = "";
    private string _convention = "ue5";
    private string _forward = "auto";
    private bool _force;
    private bool _neutralPose;
    private double? _heightM;
    private double? _massKg;
    private bool _busy;
    private string? _problem;
    private string? _error;
    private bool _advancedOpen;
    private readonly CancellationTokenSource _stop = new();
    private Task? _poll;

    private string IdHint => _status is { Cloud: true }
        ? $"2–32 lowercase letters, digits or _ (no -); kept in the cloud model store as creatures/{(string.IsNullOrEmpty(_id) ? "<id>" : _id)}"
        : $"2–32 lowercase letters, digits or _ (no -); becomes docs/unite/creatures/{(string.IsNullOrEmpty(_id) ? "<id>" : _id)}";

    protected override async Task OnInitializedAsync()
    {
        try
        {
            _status = await Api.GetModelImportsAsync(_stop.Token);
            if (_status is { AiAvailable: false })
                _mode = ModePrimitive;
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException)
        {
            _error = $"Could not check whether models can be added here: {FriendlyError.Describe(ex)}";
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
        _id = "";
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
        _problem = null;
    }

    private string SuggestedPresetId() => _primitiveKind switch
    {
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
            _id = SuggestId(_file.Name);
    }

    /// <summary>"Kim_mixamo.fbx" → "kim_mixamo": lowercase, letters/digits/_ only, starting with a letter.</summary>
    internal static string SuggestId(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
        var chars = stem.Select(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) ? c : '_').ToArray();
        var id = new string(chars).Trim('_');
        while (id.Contains("__", StringComparison.Ordinal))
            id = id.Replace("__", "_", StringComparison.Ordinal);
        id = id.TrimStart('0', '1', '2', '3', '4', '5', '6', '7', '8', '9', '_');
        return id.Length > BehaviourIds.MaxLength ? id[..BehaviourIds.MaxLength] : id;
    }

    private async Task StartAsync()
    {
        _problem = null;
        if (_file is null)
        {
            _problem = "Choose a .glb or .fbx file.";
            return;
        }
        var ext = Path.GetExtension(_file.Name).ToLowerInvariant();
        if (!ModelImportFields.Extensions.Contains(ext))
        {
            _problem = "Upload a rigged mesh as .glb or .fbx.";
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
            await using var stream = _file.OpenReadStream(max, _stop.Token);
            var (job, problem) = await Api.StartModelImportAsync(stream, _file.Name, _id, _heightM, _massKg, _convention, _forward, _force, _neutralPose, _stop.Token);
            if (job is null)
            {
                Refused(problem);
                return;
            }
            await FollowAsync(job);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Text.Json.JsonException)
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
                Force = _force,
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
                await InvokeAsync(() => OnImported.InvokeAsync(done.ModelId));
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
        _feedback = "";
        _force = false;
        _advancedOpen = false;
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
