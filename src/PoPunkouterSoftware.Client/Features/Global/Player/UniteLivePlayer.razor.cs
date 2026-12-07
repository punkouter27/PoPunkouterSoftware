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

    [Parameter, EditorRequired] public string BehaviourId { get; set; } = "";
    [Parameter, EditorRequired] public string PolicySha256 { get; set; } = "";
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

            var detail = await Api.GetBehaviourAsync(BehaviourId, ct);
            if (ct.IsCancellationRequested || _disposed) return;
            if (detail?.Candidates.FirstOrDefault(c => c.PolicySha256 == PolicySha256) is not { } c)
            {
                _error = $"The brain {PolicySha256[..Math.Min(12, PolicySha256.Length)]} of this behaviour could not be found.";
                return;
            }

            _creatureId = detail.Behaviour.Creature is { Length: > 0 } creature ? creature : GlobalBrainStore.DefaultCreature;
            _canTuneReward = detail.CanGenerateSkill && BehaviourSkills.NeedsCode(detail.Behaviour.Skill);
            _candidateCorners = new Dictionary<string, bool>(c.Corners, StringComparer.Ordinal);
            _browserEvalCorners.Clear();
            var shortSha = c.PolicySha256[..Math.Min(12, c.PolicySha256.Length)];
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

    private async Task OnArenaChanged(object? value)
    {
        _arena = value as string ?? "lab";
        _fellAtStep = null;
        _fallFrameIndex = -1;
        _recordedFrames = 0;
        _scrubFrame = 0;
        _missionActive = false;
        if (_module is not null && _player is { } id)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setArena", id, _arena);
    }

    private async Task ToggleBiomechanicsBundleAsync()
    {
        var next = !(_showBio && _strainOverlay);
        _showBio = next;
        _strainOverlay = next;
        if (_module is not null && _player is { } id)
        {
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setBiomechanics", id, _showBio);
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setStrainOverlay", id, _strainOverlay);
        }
    }

    private async Task ToggleR1PreFlightAsync()
    {
        var next = !(_sling && _r1Hardware && _autonomyGuard);
        _sling = next;
        _r1Hardware = next;
        _autonomyGuard = next;
        if (_module is not null && _player is { } id)
        {
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setSling", id, _sling);
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setHardwareFidelity", id, _r1Hardware);
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setAutonomyGuard", id, _autonomyGuard);
        }
        SetStatus(next ? "R1 Pre-Flight active (Safety Sling + BEMF/backlash + Autonomy Safety Guard)." : "R1 Pre-Flight disabled.", "info");
    }

    private async Task ToggleBiomechanics()
    {
        _showBio = !_showBio;
        if (_module is not null && _player is { } id)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setBiomechanics", id, _showBio);
    }

    private async Task OnCameraModeChanged(object? value)
    {
        _cameraMode = value as string ?? "orbit";
        if (_module is not null && _player is { } id)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setCameraMode", id, _cameraMode);
    }

    private async Task ToggleStrainOverlay()
    {
        _strainOverlay = !_strainOverlay;
        if (_module is not null && _player is { } id)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setStrainOverlay", id, _strainOverlay);
    }

    private async Task RunPolarPushSweepAsync()
    {
        if (_module is null || _player is not { } id || _pushBusy) return;
        _pushBusy = true;
        _pushDone = 0;
        _pushTotal = 8;
        SetStatus("Running 360° parallel push-envelope sweep (8 angles)…", "info");
        StateHasChanged();
        try
        {
            var json = await _module.InvokeAsync<string>("runPolarPushEnvelope", id, 8);
            if (_disposed) return;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            _pushRays = [];
            if (root.TryGetProperty("rays", out var raysEl) && raysEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in raysEl.EnumerateArray())
                {
                    _pushRays.Add(new PushRayView(
                        item.GetProperty("angleDeg").GetDouble(),
                        item.GetProperty("sector").GetString() ?? "front",
                        item.GetProperty("maxSurvivableMps").GetDouble(),
                        item.GetProperty("passesR37").GetBoolean()));
                }
            }
            _pushMinMps = root.TryGetProperty("minMps", out var mn) ? mn.GetDouble() : 0;
            _pushMeanMps = root.TryGetProperty("meanMps", out var avg) ? avg.GetDouble() : 0;
            _pushWeakAngleDeg = root.TryGetProperty("weakestAngleDeg", out var wa) ? wa.GetDouble() : 0;
            _pushWeakSector = root.TryGetProperty("weakestSector", out var ws) && ws.ValueKind == JsonValueKind.String
                ? ws.GetString() ?? "front" : "front";
            _pushR37Pass = root.TryGetProperty("r37Pass", out var rp) && rp.GetBoolean();
            SetStatus(
                $"360° Push Rose: min {_pushMinMps:0.00} m/s ({_pushWeakSector}), mean {_pushMeanMps:0.00} m/s — {(_pushR37Pass ? "R37 PASS (≥ 0.8 m/s)" : "below R37 0.8 m/s")}.",
                _pushR37Pass ? "good" : "warn");
        }
        catch (Exception ex)
        {
            if (!_disposed) SetStatus($"Push sweep failed: {FriendlyError.Describe(ex)}", "warn");
        }
        finally
        {
            _pushBusy = false;
        }
    }

    private async Task TestWeakestPushAsync()
    {
        if (_module is null || _player is not { } id) return;
        var speed = Math.Clamp(_pushMinMps + 0.15, 0.5, 1.8);
        await SafeJsInterop.TryInvokeVoidAsync(_module, "pushDirection", id, _pushWeakAngleDeg, speed);
    }

    private async Task RunSaliencyProbeAsync()
    {
        if (_module is null || _player is not { } id || _saliencyBusy) return;
        _saliencyBusy = true;
        SetStatus("Probing 131-observation policy sensitivity…", "info");
        StateHasChanged();
        try
        {
            var json = await _module.InvokeAsync<string>("runSaliencyProbe", id);
            if (_disposed) return;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
            {
                var err = root.TryGetProperty("error", out var errEl) ? errEl.GetString() : "Saliency probe failed.";
                SetStatus(err ?? "Saliency probe failed.", "warn");
                return;
            }
            _saliencySlots = [];
            if (root.TryGetProperty("slots", out var slotsEl) && slotsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in slotsEl.EnumerateArray())
                {
                    _saliencySlots.Add(new SaliencySlotView(
                        s.GetProperty("label").GetString() ?? "",
                        s.GetProperty("sharePct").GetDouble()));
                }
            }
            _saliencyNote = root.TryGetProperty("warnings", out var warnEl) && warnEl.ValueKind == JsonValueKind.Array && warnEl.GetArrayLength() > 0
                ? warnEl[0].GetString()
                : null;
            var top = _saliencySlots.FirstOrDefault();
            SetStatus(
                top is not null
                    ? $"131-Obs Saliency: top driver {top.Label} ({top.SharePct:0.0}%). {_saliencyNote}"
                    : "131-Obs Saliency completed.",
                "info");
        }
        catch (Exception ex)
        {
            if (!_disposed) SetStatus($"Saliency probe failed: {FriendlyError.Describe(ex)}", "warn");
        }
        finally
        {
            _saliencyBusy = false;
        }
    }

    private async Task ToggleSimAudio()
    {
        if (_module is null || _player is not { } id) return;
        try
        {
            _simAudio = await _module.InvokeAsync<bool>("setSimAudio", id, !_simAudio);
            if (_simAudio)
                SetStatus($"Spatial procedural audio active for {UniteStepper.ModelName(_creatureId)}.", "info");
            else if (_statusBanner?.StartsWith("Spatial procedural audio", StringComparison.Ordinal) == true)
                _statusBanner = null;
        }
        catch (JSException ex)
        {
            _simAudio = false;
            SetStatus($"Sim audio unavailable: {ex.Message}", "warn");
        }
    }

    private async Task ToggleSling()
    {
        _sling = !_sling;
        if (_module is not null && _player is { } id)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setSling", id, _sling);
    }

    private async Task ToggleDragPush()
    {
        _dragPush = !_dragPush;
        if (_module is not null && _player is { } id)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setDragPush", id, _dragPush);
    }

    private async Task ToggleR1Hardware()
    {
        _r1Hardware = !_r1Hardware;
        if (_module is not null && _player is { } id)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setHardwareFidelity", id, _r1Hardware);
    }

    private async Task ToggleAutonomyGuard()
    {
        _autonomyGuard = !_autonomyGuard;
        if (_module is not null && _player is { } id)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setAutonomyGuard", id, _autonomyGuard);
        SetStatus(_autonomyGuard ? "Autonomy Safety Guard active (slew filter + 16 ms async stale watchdog)." : "Autonomy Safety Guard disabled (raw policy).", "info");
    }

    private async Task ToggleMission()
    {
        _missionActive = !_missionActive;
        if (_module is not null && _player is { } id)
        {
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setMission", id, _missionActive);
            if (_missionActive && !_playing)
            {
                _playing = true;
                await SafeJsInterop.TryInvokeVoidAsync(_module, "play", id);
            }
        }
        SetStatus(_missionActive ? "Arena Mission BT started (Stand → Walk → Brace Push → Return)." : "Arena Mission stopped.", "info");
    }

    private async Task ToggleGhost()
    {
        if (_module is null || _player is not { } id) return;
        try
        {
            if (!_ghostSaved)
            {
                var count = await _module.InvokeAsync<int>("snapshotGhost", id);
                if (count > 0)
                {
                    _ghostSaved = true;
                    _ghostOn = true;
                    SetStatus($"Saved {count}-frame holographic ghost baseline.", "good");
                }
            }
            else
            {
                _ghostOn = !_ghostOn;
                await SafeJsInterop.TryInvokeVoidAsync(_module, "setGhost", id, _ghostOn);
            }
        }
        catch (JSException ex)
        {
            SetStatus($"Ghost toggle failed: {ex.Message}", "warn");
        }
    }

    private async Task SetTimeScale(double scale)
    {
        _timeScale = scale;
        if (_module is not null && _player is { } id)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setTimeScale", id, scale);
    }

    private async Task OnScrubChanged(int idx)
    {
        if (_module is null || _player is not { } id)
            return;
        _playing = false;
        _scrubFrame = idx;
        try
        {
            var t = await _module.InvokeAsync<double>("scrubFrame", id, idx);
            if (t >= 0) _time = t;
        }
        catch (JSException) { }
    }

    private async Task DownloadMcap()
    {
        if (_module is null || _player is not { } id) return;
        try
        {
            var ok = await _module.InvokeAsync<bool>("downloadMcap", id, $"{_creatureId}-{PolicySha256[..Math.Min(8, PolicySha256.Length)]}.mcap");
            SetStatus(ok ? "Downloaded Foxglove MCAP v0 flight log." : "No recorded frames to export.", ok ? "good" : "warn");
        }
        catch (JSException ex)
        {
            SetStatus($"MCAP download failed: {ex.Message}", "warn");
        }
    }

    private async Task OnRealMcapSelected(InputFileChangeEventArgs e)
    {
        if (_module is null || _player is not { } id) return;
        try
        {
            await using var stream = e.File.OpenReadStream(maxAllowedSize: 10 * 1024 * 1024);
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            var json = await _module.InvokeAsync<string>("compareRealMcap", id, ms.ToArray());
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.TryGetProperty("error", out var err))
            {
                SetStatus(err.GetString() ?? "MCAP error.", "warn");
                return;
            }
            var maxDeg = r.GetProperty("maxDeg").GetDouble();
            var meanDeg = r.GetProperty("meanDeg").GetDouble();
            var steps = r.TryGetProperty("steps", out var st) ? st.GetInt32() : 0;
            var pass = r.GetProperty("passR43").GetBoolean();
            var reason = r.TryGetProperty("reason", out var rs) && rs.ValueKind == JsonValueKind.String ? rs.GetString() : null;
            var detail = pass ? "PASS < 5°" : (string.IsNullOrEmpty(reason) ? "FAIL ≥ 5°" : $"FAIL ({reason})");
            SetStatus($"MCAP R43 diff ({steps} frames): max {maxDeg:0.00}°, mean {meanDeg:0.00}° — {detail}.", pass ? "good" : "warn");
        }
        catch (Exception ex)
        {
            SetStatus($"Could not compare MCAP: {FriendlyError.Describe(ex)}", "warn");
        }
    }

    private async Task ToggleRecording()
    {
        if (_module is null || _player is not { } id) return;
        try
        {
            if (!_recording)
            {
                _recording = await _module.InvokeAsync<bool>("startRecording", id);
                if (_recording) SetStatus("Recording 60 FPS WebM clip…", "info");
            }
            else
            {
                _recording = false;
                var saved = await _module.InvokeAsync<bool>("stopRecording", id, $"{_creatureId}-{PolicySha256[..Math.Min(8, PolicySha256.Length)]}.webm");
                SetStatus(saved ? "Saved WebM rollout clip." : "No WebM video frames were recorded.", saved ? "good" : "warn");
            }
        }
        catch (JSException ex)
        {
            _recording = false;
            SetStatus($"WebM recording failed: {ex.Message}", "warn");
        }
    }

    private async Task RunAllCornersAsync()
    {
        if (_module is null || _player is not { } id || _gallery is null || _evalBusy) return;
        _evalBusy = true;
        _evalDone = 0;
        _evalTotal = _gallery.Corners.Count;
        SetStatus("Running parallel 10-corner browser quick-check…", "info");
        StateHasChanged();
        try
        {
            var cornersJson = JsonWriteHelpers.SerializeNestedJsonMap(_gallery.Corners);
            var outJson = await _module.InvokeAsync<string>("runAllCorners", id, cornersJson);
            if (_disposed) return;
            using var doc = JsonDocument.Parse(outJson);
            var results = doc.RootElement.GetProperty("results");
            var held = 0;
            var total = results.GetArrayLength();
            _browserEvalCorners.Clear();
            foreach (var item in results.EnumerateArray())
            {
                var ok = item.GetProperty("held").GetBoolean();
                if (ok) held++;
                _browserEvalCorners[item.GetProperty("cornerName").GetString() ?? ""] = ok;
            }
            var worst = doc.RootElement.TryGetProperty("worstCorner", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : null;
            if (total == 0)
            {
                SetStatus("Browser quick-check returned 0 corners (workers failed to initialize).", "warn");
            }
            else
            {
                var allHeld = held == total;
                var triageSuffix = "";
                try
                {
                    var triageJson = await _module.InvokeAsync<string>("triageLocally", id, JsonWriteHelpers.SerializeBoolMap(_browserEvalCorners), "");
                    using var tDoc = JsonDocument.Parse(triageJson);
                    var nextTip = string.Join(" ", tDoc.RootElement.GetProperty("suggestions").EnumerateArray().Select(x => x.GetString()));
                    if (!string.IsNullOrWhiteSpace(nextTip)) triageSuffix = $" {nextTip}";
                }
                catch (JSException) { }
                SetStatus($"Browser quick-check: {held}/{total} held (server R40 record preserved)" + (worst is not null ? $" · loaded worst: {worst}." : ".") + triageSuffix, allHeld ? "good" : "warn");
                if (worst is not null && _gallery.Corners.TryGetValue(worst, out var spec))
                    await OnConditionsChanged(UniteConditions.FromCorner(spec));
            }
        }
        catch (Exception ex)
        {
            if (!_disposed) SetStatus($"Parallel check failed: {FriendlyError.Describe(ex)}", "warn");
        }
        finally
        {
            _evalBusy = false;
        }
    }

    private async Task RunLocalTriageAsync()
    {
        if (_module is null || _player is not { } id) return;
        try
        {
            var cornersForTriage = _candidateCorners.Count > 0 ? _candidateCorners : _browserEvalCorners;
            var json = await _module.InvokeAsync<string>("triageLocally", id, JsonWriteHelpers.SerializeBoolMap(cornersForTriage), "");
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            var engine = r.GetProperty("engine").GetString();
            var findings = string.Join(" ", r.GetProperty("findings").EnumerateArray().Select(x => x.GetString()));
            var next = string.Join(" ", r.GetProperty("suggestions").EnumerateArray().Select(x => x.GetString()));
            var sev = r.GetProperty("severity").GetString();
            SetStatus($"[{engine}] {findings} Next: {next}", sev == "low" ? "good" : "warn");
        }
        catch (JSException ex)
        {
            SetStatus($"Offline triage failed: {ex.Message}", "warn");
        }
    }

    private async Task TuneRewardWithAiAsync()
    {
        if (_module is null || _player is not { } id || _tuneBusy) return;
        _tuneBusy = true;
        SetStatus("Capturing 3D keyframe & telemetry to tune reward plug-in…", "info");
        StateHasChanged();
        try
        {
            var keyframe = await _module.InvokeAsync<string>("captureKeyframe", id);
            var failed = _candidateCorners.Where(kv => !kv.Value).Select(kv => kv.Key).ToList();
            var telemetry = $"PeakTorque={_peakTorqueRatio:0.00}, Jitter={_jitter:0.00}, Contacts={_contacts}, " +
                $"FellAt={(_fellAtStep is { } f && _controlDt > 0 ? $"{f * _controlDt:0.00}s" : "none")}, " +
                $"FailedCorners=[{string.Join(", ", failed)}]";
            var resp = await Api.GenerateBehaviourSkillAsync(BehaviourId,
                feedback: "Tune the reward plug-in to fix the observed instability, actuator saturation, and failed eval corners.",
                telemetrySummary: telemetry,
                keyframeDataUrl: string.IsNullOrEmpty(keyframe) ? null : keyframe);
            SetStatus(resp.Message ?? (resp.Ok ? "Reward plug-in updated and smoke-verified." : "Could not tune reward."), resp.Ok ? "good" : "warn");
        }
        catch (Exception ex)
        {
            SetStatus(FriendlyError.Describe(ex), "warn");
        }
        finally
        {
            _tuneBusy = false;
        }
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
