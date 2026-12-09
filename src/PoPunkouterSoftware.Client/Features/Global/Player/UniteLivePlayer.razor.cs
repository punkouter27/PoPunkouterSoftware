using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>
/// Code-behind for <see cref="UniteLivePlayer"/> (Step 5 3D player + opt-in Lab tools).
/// </summary>
public partial class UniteLivePlayer
{
    [Inject] private PortfolioApiClient Api { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;

    [Parameter] public string BehaviourId { get; set; } = "";
    [Parameter, EditorRequired] public string PolicySha256 { get; set; } = "";
    [Parameter] public string? CreatureId { get; set; }
    [Parameter] public string? Corner { get; set; }
    [Parameter] public string Title { get; set; } = "Finished behaviour";

    private sealed record ArenaOption(string Value, string Text);
    private sealed record PushRayView(double AngleDeg, string Sector, double MaxMps, bool PassesR37);
    private sealed record SaliencySlotView(string Label, double SharePct);

    private static readonly IReadOnlyList<ArenaOption> ArenaOptions =
    [
        new("lab", "Lab (Nominal)"),
        new("court", "Court (MegaLights + Glass)"),
        new("track", "Track (PoRaceUnreal)"),
        new("stairs", "Stairs & Curbs (PCG)"),
        new("soft_mat", "Soft Gym Mat (Compliant)"),
        new("night_glare", "Night / Glare (Wet + Haze)"),
    ];

    private static readonly IReadOnlyList<ArenaOption> CameraOptions =
    [
        new("orbit", "Orbit (Single view)"),
        new("pip_feet", "PiP: Feet & Ground"),
        new("pip_overhead", "PiP: Overhead ZMP"),
        new("split_side", "Split: Side Profile"),
    ];

    private GlobalUniteGalleryDto? _gallery;
    private GlobalUniteGalleryBrainDto? _brain;
    private string _creatureId = GlobalBrainStore.DefaultCreature;
    private string? _loadedKey;
    private string? _appliedCorner;
    private ElementReference _canvas;
    private IJSObjectReference? _module;
    private DotNetObjectReference<UniteLivePlayer>? _self;
    private int? _player;
    private bool _ready;
    private bool _playing;

    /// <summary>Start playing as soon as the brain is loaded (Step 5 opens it running); off elsewhere.</summary>
    [Parameter] public bool AutoPlay { get; set; }
    private bool _startPending;
    private bool _disposed;
    private CancellationTokenSource? _loadCts;
    private string _progress = "Loading…";
    private string? _error;
    private string? _refused;
    private double _time;
    private int? _fellAtStep;
    private int _fallFrameIndex = -1;
    private double _controlDt;
    private string _posture = "standing";
    private List<(string Label, double[] Cmd)> _presets = [];
    private int _activePreset;
    private UniteConditions _conditions = UniteConditions.Nominal;

    private static readonly HashSet<string> GantryCorners = ["nominal", "payload_hi", "motor_weak", "latency_max", "sensor_noise"];
    private static readonly HashSet<string> SupineCorners = ["nominal", "friction_lo", "friction_hi", "payload_hi", "motor_weak", "latency_max", "sensor_noise"];

    private IReadOnlyDictionary<string, Dictionary<string, JsonElement>> ApplicableCorners =>
        _gallery is null ? new Dictionary<string, Dictionary<string, JsonElement>>()
        : _posture == "gantry" ? _gallery.Corners.Where(kv => GantryCorners.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value)
        : _posture == "supine" ? _gallery.Corners.Where(kv => SupineCorners.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value)
        : _gallery.Corners;

    private bool? _skinLoaded;
    private string? _skinNote;
    private bool _showSkin = true;
    private bool _showPhysics;

    private bool _labTools;
    private int _activeTab;
    private string _arena = "lab";
    private string _cameraMode = "orbit";
    private bool _showBio;
    private bool _strainOverlay;
    private bool _simAudio;
    private bool _sling;
    private bool _dragPush;
    private bool _r1Hardware;
    private bool _autonomyGuard;
    private bool _missionActive;
    private string _fsmState = "IdleStand";
    private int _marginMm;
    private double _fallRisk;
    private double _deadlineMissPct;
    private double? _cot;
    private double? _gaitSymmetryPct;
    private double _peakThermalC = 25.0;
    private bool _ghostSaved;
    private bool _ghostOn;
    private bool _recording;
    private double _timeScale = 1.0;
    private int _recordedFrames;
    private int _scrubFrame;
    private double _peakTorqueRatio;
    private double _jitter;
    private int _contacts;
    private string _ortProvider = "wasm";
    private double _ortP95Ms;

    private bool _evalBusy;
    private int _evalDone;
    private int _evalTotal;
    private bool _pushBusy;
    private int _pushDone;
    private int _pushTotal;
    private List<PushRayView> _pushRays = [];
    private double _pushMinMps;
    private double _pushMeanMps;
    private double _pushWeakAngleDeg;
    private string _pushWeakSector = "front";
    private bool _pushR37Pass;
    private bool _saliencyBusy;
    private List<SaliencySlotView> _saliencySlots = [];
    private string? _saliencyNote;
    private bool _canTuneReward;
    private bool _tuneBusy;
    private string? _statusBanner;
    private string _statusTone = "info";
    private Dictionary<string, bool> _candidateCorners = new(StringComparer.Ordinal);
    private Dictionary<string, bool> _browserEvalCorners = new(StringComparer.Ordinal);

    private GlobalUniteGalleryCreatureDto? Creature => _gallery?.Creatures.FirstOrDefault(c => c.Id == _creatureId);

    private double? FallTickPercent => _fallFrameIndex >= 0 && _recordedFrames > 1
        ? Math.Clamp((double)_fallFrameIndex / (_recordedFrames - 1) * 100.0, 2.0, 98.0)
        : null;

    private string PolarPolygonPoints
    {
        get
        {
            if (_pushRays.Count == 0) return "";
            const double cx = 70.0, cy = 70.0, maxR = 52.0, maxMps = 2.0;
            return string.Join(" ", _pushRays.Select(r =>
            {
                var rad = (r.AngleDeg - 90.0) * Math.PI / 180.0;
                var rr = Math.Min(maxR, Math.Max(4.0, r.MaxMps / maxMps * maxR));
                var x = cx + rr * Math.Cos(rad);
                var y = cy + rr * Math.Sin(rad);
                return $"{x.ToString("0.0", CultureInfo.InvariantCulture)},{y.ToString("0.0", CultureInfo.InvariantCulture)}";
            }));
        }
    }

    private static string ScaleXStyle(double ratio) =>
        $"transform:scaleX({ratio.ToString("0.###", CultureInfo.InvariantCulture)})";

    private void SetStatus(string text, string tone = "info")
    {
        _statusBanner = text;
        _statusTone = tone;
    }

    private void ToggleLabTools()
    {
        _labTools = !_labTools;
        if (!_labTools) _activeTab = 0;
    }

    private async Task OnTabKeyDown(KeyboardEventArgs e)
    {
        var next = e.Key switch
        {
            "ArrowRight" => (_activeTab + 1) % 3,
            "ArrowLeft" => (_activeTab + 2) % 3,
            "Home" => 0,
            "End" => 2,
            _ => _activeTab,
        };
        if (next == _activeTab)
            return;
        _activeTab = next;
        StateHasChanged();
        try
        {
            await JS.InvokeVoidAsync("appFocusSelector", $"#ul-tab-{_activeTab}");
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException) { }
    }

    protected override async Task OnParametersSetAsync()
    {
        var key = $"{BehaviourId}:{PolicySha256}";
        if (key != _loadedKey)
        {
            _loadedKey = key;
            _appliedCorner = Corner;
            await LoadAsync();
        }
        else if (Corner != _appliedCorner)
        {
            _appliedCorner = Corner;
            await OnConditionsChanged(ConditionsFor(Corner));
        }
    }

    private UniteConditions ConditionsFor(string? corner) =>
        corner is { Length: > 0 } && _gallery?.Corners.TryGetValue(corner, out var spec) == true
            ? UniteConditions.FromCorner(spec)
            : UniteConditions.Nominal;

    private async Task LoadAsync()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _loadCts = cts;
        var ct = cts.Token;

        _error = null;
        _refused = null;
        try
        {
            var gallery = await Api.GetGlobalUniteGalleryAsync(ct);
            if (ct.IsCancellationRequested || _disposed) return;
            if (gallery is null || gallery.Creatures.Count == 0)
            {
                _error = "No 3D models yet: run scripts/global/build_global_data.py --only gallery.";
                return;
            }

            if (string.IsNullOrWhiteSpace(BehaviourId))
            {
                // Published brain from the shared brain store (0 · UNITE Home inspector): stream from /api/global/unite/brains/{sha}/onnx|sidecar.
                var match = gallery.Creatures
                    .SelectMany(cr => cr.Brains.Select(b => (Creature: cr, Brain: b)))
                    .FirstOrDefault(x => string.Equals(x.Brain.PolicySha256, PolicySha256, StringComparison.OrdinalIgnoreCase));
                _creatureId = match.Creature?.Id
                    ?? (CreatureId is { Length: > 0 } cid ? cid : GlobalBrainStore.DefaultCreature);
                _canTuneReward = false;
                _candidateCorners = match.Brain?.Corners is { Count: > 0 } corners
                    ? corners.ToDictionary(kv => kv.Key, kv => kv.Value.Pass, StringComparer.Ordinal)
                    : new Dictionary<string, bool>(StringComparer.Ordinal);
                _browserEvalCorners.Clear();
                var encSha = Uri.EscapeDataString(PolicySha256);
                _brain = match.Brain is { } gb
                    ? new GlobalUniteGalleryBrainDto
                    {
                        Name = gb.Name,
                        App = gb.App,
                        Skill = gb.Skill,
                        Status = gb.Status,
                        Portable = gb.Portable,
                        PolicySha256 = gb.PolicySha256,
                        Ref = gb.Ref,
                        ContractMajor = gb.ContractMajor,
                        OnnxUrl = gb.OnnxUrl ?? $"/api/global/unite/brains/{encSha}/onnx",
                        SidecarUrl = gb.SidecarUrl ?? $"/api/global/unite/brains/{encSha}/sidecar",
                    }
                    : new GlobalUniteGalleryBrainDto
                    {
                        Name = Title,
                        App = "UNITE",
                        PolicySha256 = PolicySha256,
                        OnnxUrl = $"/api/global/unite/brains/{encSha}/onnx",
                        SidecarUrl = $"/api/global/unite/brains/{encSha}/sidecar",
                    };
            }
            else
            {
                var detail = await Api.GetBehaviourAsync(BehaviourId, ct);
                if (ct.IsCancellationRequested || _disposed) return;
                if (detail?.Candidates.FirstOrDefault(c => c.PolicySha256 == PolicySha256) is not { } c)
                {
                    _error = $"The brain {TextFormat.ShortSha(PolicySha256)} of this behaviour could not be found.";
                    return;
                }

                _creatureId = detail.Behaviour.Creature is { Length: > 0 } creature ? creature : GlobalBrainStore.DefaultCreature;
                _canTuneReward = detail.CanGenerateSkill && BehaviourSkills.NeedsCode(detail.Behaviour.Skill);
                _candidateCorners = new Dictionary<string, bool>(c.Corners, StringComparer.Ordinal);
                _browserEvalCorners.Clear();
                var shortSha = TextFormat.ShortSha(c.PolicySha256);
                var files = $"/api/global/behaviours/{Uri.EscapeDataString(BehaviourId)}/candidates/{Uri.EscapeDataString(c.PolicySha256)}";
                _brain = new GlobalUniteGalleryBrainDto
                {
                    Name = $"{detail.Behaviour.Title} · {shortSha} ({c.Tier})",
                    App = "UNITE",
                    Skill = detail.Behaviour.Skill,
                    Status = c.Tier,
                    Portable = c.Portable,
                    PolicySha256 = c.PolicySha256,
                    ContractMajor = c.ContractMajor,
                    OnnxUrl = $"{files}/onnx",
                    SidecarUrl = $"{files}/sidecar",
                };
            }
            _gallery = gallery;
            _conditions = ConditionsFor(Corner);
            if (Creature is not { } body)
            {
                _refused = $"The model {_creatureId} has no 3D build yet: run scripts/global/build_global_data.py --only gallery.";
                return;
            }
            if (UniteContractMajors.Problem(_brain.ContractMajor, body.ContractMajor) is { } why)
            {
                _refused = $"{_brain.Name}: {why}.";
                return;
            }
            _startPending = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Superseded by a newer parameter change or component disposal.
        }
        catch (Exception ex)
        {
            if (!_disposed) _error = FriendlyError.Describe(ex);
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_startPending && _gallery is not null)
        {
            _startPending = false;
            await StartPlayerAsync();
        }
    }

    private async Task StartPlayerAsync()
    {
        if (_disposed || Creature is not { } creature)
            return;
        await StopPlayerAsync();
        if (_disposed) return;
        _ready = false;
        _playing = false;
        _error = null;
        _time = 0;
        _fellAtStep = null;
        _fallFrameIndex = -1;
        _skinLoaded = null;
        _skinNote = null;
        _arena = "lab";
        _cameraMode = "orbit";
        _showBio = false;
        _strainOverlay = false;
        _sling = false;
        _dragPush = false;
        _r1Hardware = false;
        _autonomyGuard = false;
        _missionActive = false;
        _recording = false;
        _timeScale = 1.0;
        _recordedFrames = 0;
        _scrubFrame = 0;
        _peakTorqueRatio = 0;
        _jitter = 0;
        _contacts = 0;
        _marginMm = 0;
        _fallRisk = 0;
        _deadlineMissPct = 0;
        _cot = null;
        _gaitSymmetryPct = null;
        _peakThermalC = 25.0;
        _fsmState = "IdleStand";
        _evalBusy = false;
        _pushBusy = false;
        _pushRays = [];
        _saliencyBusy = false;
        _saliencySlots = [];
        _saliencyNote = null;
        _ghostSaved = false;
        _ghostOn = false;
        _simAudio = false;
        _statusBanner = null;
        _progress = "Starting the physics worker…";
        StateHasChanged();
        try
        {
            _module ??= await JS.InvokeAsync<IJSObjectReference>("import", "./js/unite/unite-live.js");
            if (_disposed) return;
            _self ??= DotNetObjectReference.Create(this);
            var id = await _module.InvokeAsync<int>("start", _canvas,
                new
                {
                    creature = creature.Id,
                    gallery = creature,
                    brain = _brain,
                    noiseStd = _gallery?.NoiseStd,
                    view = new { skin = _showSkin, physics = _showPhysics },
                }, _self);
            if (_disposed)
            {
                try { await _module.InvokeVoidAsync("dispose", id); }
                catch (JSDisconnectedException) { }
                return;
            }
            _player = id;
        }
        catch (JSException ex)
        {
            if (!_disposed) _error = $"The 3D player could not start: {ex.Message}";
        }
    }

    private async Task StopPlayerAsync()
    {
        if (_module is not null && _player is { } id)
        {
            try { await _module.InvokeVoidAsync("dispose", id); }
            catch (JSDisconnectedException) { }
        }
        _player = null;
    }

    private async Task TogglePlay()
    {
        if (_module is null || _player is not { } id) return;
        _playing = !_playing;
        await SafeJsInterop.TryInvokeVoidAsync(_module, _playing ? "play" : "pause", id);
    }

    private async Task Restart()
    {
        if (_module is null || _player is not { } id) return;
        _fellAtStep = null;
        _fallFrameIndex = -1;
        _recordedFrames = 0;
        _scrubFrame = 0;
        _missionActive = false;
        await SafeJsInterop.TryInvokeVoidAsync(_module, "reset", id);
    }

    private async Task OnConditionsChanged(UniteConditions next)
    {
        _conditions = next;
        _fellAtStep = null;
        _fallFrameIndex = -1;
        _recordedFrames = 0;
        _scrubFrame = 0;
        _missionActive = false;
        if (_module is not null && _player is { } id)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setConditions", id, next.ToJs());
    }

    private async Task ToggleSkin()
    {
        _showSkin = !_showSkin;
        if (!_showSkin) _showPhysics = true;
        await ApplyViewAsync();
    }

    private async Task TogglePhysics()
    {
        _showPhysics = !_showPhysics;
        if (!_showPhysics) _showSkin = true;
        await ApplyViewAsync();
    }

    private async Task ApplyViewAsync()
    {
        if (_module is not null && _player is { } id)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setView", id, new { skin = _showSkin, physics = _showPhysics });
    }

    private async Task Push(double speed)
    {
        if (_module is not null && _player is { } id)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "push", id, speed);
    }

    [JSInvokable]
    public void OnProgress(string text)
    {
        if (_disposed) return;
        _progress = text;
        StateHasChanged();
    }

    private async Task SelectPreset(int idx)
    {
        if (idx < 0 || idx >= _presets.Count || _module is null || _player is not { } id)
            return;
        _activePreset = idx;
        await SafeJsInterop.TryInvokeVoidAsync(_module, "setCommand", id, _presets[idx].Cmd);
    }

    [JSInvokable]
    public void OnReady(string json)
    {
        if (_disposed) return;
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        _controlDt = root.GetProperty("controlDt").GetDouble();
        if (root.TryGetProperty("ortProvider", out var ep) && ep.ValueKind == JsonValueKind.String)
            _ortProvider = ep.GetString() ?? "wasm";
        _posture = root.TryGetProperty("posture", out var pEl) && pEl.GetString() is { Length: > 0 } ps ? ps : "standing";
        _presets = [];
        _activePreset = 0;
        if (root.TryGetProperty("presets", out var prEl) && prEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in prEl.EnumerateArray())
            {
                var lbl = item.GetProperty("label").GetString() ?? "";
                var cmd = item.GetProperty("cmd").EnumerateArray().Select(x => x.GetDouble()).ToArray();
                _presets.Add((lbl, cmd));
            }
        }
        _ready = true;
        if (!_conditions.IsNominal && _module is not null && _player is { } id)
            _ = SafeJsInterop.TryInvokeVoidAsync(_module, "setConditions", id, _conditions.ToJs());
        if (AutoPlay && !_playing && _module is not null && _player is { } playId)
        {
            _playing = true;
            _ = SafeJsInterop.TryInvokeVoidAsync(_module, "play", playId);
        }
        StateHasChanged();
    }

    [JSInvokable]
    public void OnFrame(double time, int fellAtStep)
    {
        if (_disposed) return;
        _time = time;
        _fellAtStep = fellAtStep >= 0 ? fellAtStep : null;
        StateHasChanged();
    }

    [JSInvokable]
    public void OnTelemetry(string json)
    {
        if (_disposed) return;
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        _recordedFrames = r.GetProperty("frames").GetInt32();
        if (r.TryGetProperty("fallFrameIndex", out var ffi)) _fallFrameIndex = ffi.GetInt32();
        if (_playing) _scrubFrame = Math.Max(0, _recordedFrames - 1);
        _peakTorqueRatio = r.GetProperty("peakTorqueRatio").GetDouble();
        _jitter = r.GetProperty("jitter").GetDouble();
        _contacts = r.GetProperty("contacts").GetInt32();
        if (r.TryGetProperty("marginMm", out var mm)) _marginMm = mm.GetInt32();
        if (r.TryGetProperty("fallRisk", out var fr)) _fallRisk = fr.GetDouble();
        if (r.TryGetProperty("fsmState", out var fsm) && fsm.ValueKind == JsonValueKind.String) _fsmState = fsm.GetString() ?? _fsmState;
        if (r.TryGetProperty("deadlineMissPct", out var dm)) _deadlineMissPct = dm.GetDouble();
        if (r.TryGetProperty("cot", out var cotEl)) _cot = cotEl.ValueKind == JsonValueKind.Number ? cotEl.GetDouble() : null;
        if (r.TryGetProperty("gaitSymmetryPct", out var symEl)) _gaitSymmetryPct = symEl.ValueKind == JsonValueKind.Number ? symEl.GetDouble() : null;
        if (r.TryGetProperty("peakThermalC", out var thermEl) && thermEl.ValueKind == JsonValueKind.Number) _peakThermalC = thermEl.GetDouble();
        if (r.TryGetProperty("missionLabel", out var ml) && ml.ValueKind == JsonValueKind.String && ml.GetString() is { Length: > 0 } label)
        {
            if (label == "Mission complete" && _missionActive)
            {
                _missionActive = false;
                SetStatus("Arena Mission BT completed.", "good");
            }
        }
        if (r.TryGetProperty("ort", out var ort) && ort.ValueKind == JsonValueKind.Object)
        {
            _ortProvider = ort.GetProperty("provider").GetString() ?? _ortProvider;
            _ortP95Ms = ort.GetProperty("p95Ms").GetDouble();
        }
        StateHasChanged();
    }

    [JSInvokable]
    public void OnCornerProgress(string json)
    {
        if (_disposed) return;
        using var doc = JsonDocument.Parse(json);
        _evalDone = doc.RootElement.GetProperty("done").GetInt32();
        _evalTotal = doc.RootElement.GetProperty("total").GetInt32();
        StateHasChanged();
    }

    [JSInvokable]
    public void OnPushSweepProgress(string json)
    {
        if (_disposed) return;
        using var doc = JsonDocument.Parse(json);
        _pushDone = doc.RootElement.GetProperty("done").GetInt32();
        _pushTotal = doc.RootElement.GetProperty("total").GetInt32();
        StateHasChanged();
    }

    [JSInvokable]
    public void OnSkin(bool loaded, string? note)
    {
        if (_disposed) return;
        _skinLoaded = loaded;
        _skinNote = note;
        StateHasChanged();
    }

    [JSInvokable]
    public void OnError(string text)
    {
        if (_disposed) return;
        _error = text;
        StateHasChanged();
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        await StopPlayerAsync();
        if (_module is not null)
        {
            try { await _module.DisposeAsync(); }
            catch (JSDisconnectedException) { }
        }
        _self?.Dispose();
        GC.SuppressFinalize(this);
    }
}
