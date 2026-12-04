using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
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

    private static readonly IReadOnlyList<ArenaOption> ArenaOptions =
    [
        new("lab", "Lab (Nominal)"),
        new("court", "Court (MegaLights + Glass)"),
        new("track", "Track (PoRaceUnreal)"),
        new("stairs", "Stairs & Curbs (PCG)"),
        new("soft_mat", "Soft Gym Mat (Compliant)"),
        new("night_glare", "Night / Glare (Wet + Haze)"),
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
    private bool _startPending;
    private string _progress = "Loading…";
    private string? _error;
    private string? _refused;
    private double _time;
    private int? _fellAtStep;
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
    private bool _showBio;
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
    private bool _canTuneReward;
    private bool _tuneBusy;
    private string? _statusBanner;
    private string _statusTone = "info";
    private Dictionary<string, bool> _candidateCorners = new(StringComparer.Ordinal);

    private GlobalUniteGalleryCreatureDto? Creature => _gallery?.Creatures.FirstOrDefault(c => c.Id == _creatureId);

    private double? FallTickPercent => _fellAtStep is { } f && _recordedFrames > 1
        ? Math.Clamp((double)f / (_recordedFrames - 1) * 100.0, 2.0, 98.0)
        : null;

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
        _error = null;
        _refused = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var gallery = await Api.GetGlobalUniteGalleryAsync(cts.Token);
            if (gallery is null || gallery.Creatures.Count == 0)
            {
                _error = "No 3D models yet: run scripts/global/build_global_data.py --only gallery.";
                return;
            }

            var detail = await Api.GetBehaviourAsync(BehaviourId, cts.Token);
            if (detail?.Candidates.FirstOrDefault(c => c.PolicySha256 == PolicySha256) is not { } c)
            {
                _error = $"The brain {PolicySha256[..Math.Min(12, PolicySha256.Length)]} of this behaviour could not be found.";
                return;
            }

            _creatureId = detail.Behaviour.Creature is { Length: > 0 } creature ? creature : GlobalBrainStore.DefaultCreature;
            _canTuneReward = detail.CanGenerateSkill && BehaviourSkills.NeedsCode(detail.Behaviour.Skill);
            _candidateCorners = new Dictionary<string, bool>(c.Corners, StringComparer.Ordinal);
            var files = $"/api/global/behaviours/{Uri.EscapeDataString(BehaviourId)}/candidates/{c.PolicySha256}";
            _brain = new GlobalUniteGalleryBrainDto
            {
                Name = $"{detail.Behaviour.Title} · {c.PolicySha256[..12]} ({c.Tier})",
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
        catch (Exception ex)
        {
            _error = FriendlyError.Describe(ex);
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
        if (Creature is not { } creature)
            return;
        await StopPlayerAsync();
        _ready = false;
        _playing = false;
        _error = null;
        _time = 0;
        _fellAtStep = null;
        _skinLoaded = null;
        _skinNote = null;
        _recordedFrames = 0;
        _ghostSaved = false;
        _ghostOn = false;
        _simAudio = false;
        _statusBanner = null;
        _progress = "Starting the physics worker…";
        StateHasChanged();
        try
        {
            _module ??= await JS.InvokeAsync<IJSObjectReference>("import", "./js/unite/unite-live.js");
            _self ??= DotNetObjectReference.Create(this);
            _player = await _module.InvokeAsync<int>("start", _canvas,
                new
                {
                    creature = creature.Id,
                    gallery = creature,
                    brain = _brain,
                    noiseStd = _gallery?.NoiseStd,
                    view = new { skin = _showSkin, physics = _showPhysics },
                }, _self);
        }
        catch (JSException ex)
        {
            _error = $"The 3D player could not start: {ex.Message}";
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
        _recordedFrames = 0;
        await SafeJsInterop.TryInvokeVoidAsync(_module, "reset", id);
    }

    private async Task OnConditionsChanged(UniteConditions next)
    {
        _conditions = next;
        _fellAtStep = null;
        _recordedFrames = 0;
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
        if (_module is not null && _player is { } id)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setArena", id, _arena);
    }

    private async Task ToggleBiomechanics()
    {
        _showBio = !_showBio;
        if (_module is not null && _player is { } id)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setBiomechanics", id, _showBio);
    }

    private async Task ToggleSimAudio()
    {
        if (_module is null || _player is not { } id) return;
        try
        {
            _simAudio = await _module.InvokeAsync<bool>("setSimAudio", id, !_simAudio);
            if (_simAudio)
                SetStatus($"Spatial procedural audio active for {UniteStepper.ModelName(_creatureId)}.", "info");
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
        var t = await _module.InvokeAsync<double>("scrubFrame", id, idx);
        if (t >= 0) _time = t;
    }

    private async Task DownloadMcap()
    {
        if (_module is null || _player is not { } id) return;
        await SafeJsInterop.TryInvokeVoidAsync(_module, "downloadMcap", id, $"{_creatureId}-{PolicySha256[..Math.Min(8, PolicySha256.Length)]}.mcap");
        SetStatus("Downloaded Foxglove MCAP v0 flight log.", "good");
    }

    private async Task OnRealMcapSelected(InputFileChangeEventArgs e)
    {
        if (_module is null || _player is not { } id) return;
        try
        {
            await using var stream = e.File.OpenReadStream(maxAllowedSize: 10 * 1024 * 1024);
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            var json = await _module.InvokeAsync<string>("compareRealMcap", id, Convert.ToBase64String(ms.ToArray()));
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.TryGetProperty("error", out var err))
            {
                SetStatus(err.GetString() ?? "MCAP error.", "warn");
                return;
            }
            var maxDeg = r.GetProperty("maxDeg").GetDouble();
            var meanDeg = r.GetProperty("meanDeg").GetDouble();
            var pass = r.GetProperty("passR43").GetBoolean();
            SetStatus($"MCAP R43 diff: max {maxDeg:0.00}°, mean {meanDeg:0.00}° ({(pass ? "PASS < 5°" : "FAIL ≥ 5°")}).", pass ? "good" : "warn");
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
                await _module.InvokeAsync<bool>("stopRecording", id, $"{_creatureId}-{PolicySha256[..Math.Min(8, PolicySha256.Length)]}.webm");
                SetStatus("Saved WebM rollout clip.", "good");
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
        SetStatus("Running parallel 10-corner browser evaluation…", "info");
        StateHasChanged();
        try
        {
            var cornersJson = JsonWriteHelpers.SerializeNestedJsonMap(_gallery.Corners);
            var outJson = await _module.InvokeAsync<string>("runAllCorners", id, cornersJson);
            using var doc = JsonDocument.Parse(outJson);
            var results = doc.RootElement.GetProperty("results");
            var held = 0;
            var total = results.GetArrayLength();
            foreach (var item in results.EnumerateArray())
            {
                var ok = item.GetProperty("held").GetBoolean();
                if (ok) held++;
                _candidateCorners[item.GetProperty("cornerName").GetString() ?? ""] = ok;
            }
            var worst = doc.RootElement.TryGetProperty("worstCorner", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : null;
            SetStatus($"Parallel eval: {held}/{total} held" + (worst is not null ? $" · loaded worst: {worst}." : "."), held == total ? "good" : "warn");
            if (worst is not null && _gallery.Corners.TryGetValue(worst, out var spec))
                await OnConditionsChanged(UniteConditions.FromCorner(spec));
        }
        catch (Exception ex)
        {
            SetStatus($"Parallel check failed: {FriendlyError.Describe(ex)}", "warn");
        }
        finally
        {
            _evalBusy = false;
        }
    }

    private async Task RunLocalTriageAsync()
    {
        if (_module is null || _player is not { } id) return;
        var json = await _module.InvokeAsync<string>("triageLocally", id, JsonWriteHelpers.SerializeBoolMap(_candidateCorners), "");
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        var engine = r.GetProperty("engine").GetString();
        var findings = string.Join(" ", r.GetProperty("findings").EnumerateArray().Select(x => x.GetString()));
        var next = string.Join(" ", r.GetProperty("suggestions").EnumerateArray().Select(x => x.GetString()));
        var sev = r.GetProperty("severity").GetString();
        SetStatus($"[{engine}] {findings} Next: {next}", sev == "low" ? "good" : "warn");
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
        StateHasChanged();
    }

    [JSInvokable]
    public void OnFrame(double time, int fellAtStep)
    {
        _time = time;
        _fellAtStep = fellAtStep >= 0 ? fellAtStep : null;
        StateHasChanged();
    }

    [JSInvokable]
    public void OnTelemetry(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        _recordedFrames = r.GetProperty("frames").GetInt32();
        if (_playing) _scrubFrame = Math.Max(0, _recordedFrames - 1);
        _peakTorqueRatio = r.GetProperty("peakTorqueRatio").GetDouble();
        _jitter = r.GetProperty("jitter").GetDouble();
        _contacts = r.GetProperty("contacts").GetInt32();
        if (r.TryGetProperty("marginMm", out var mm)) _marginMm = mm.GetInt32();
        if (r.TryGetProperty("fallRisk", out var fr)) _fallRisk = fr.GetDouble();
        if (r.TryGetProperty("fsmState", out var fsm) && fsm.ValueKind == JsonValueKind.String) _fsmState = fsm.GetString() ?? _fsmState;
        if (r.TryGetProperty("deadlineMissPct", out var dm)) _deadlineMissPct = dm.GetDouble();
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
        using var doc = JsonDocument.Parse(json);
        _evalDone = doc.RootElement.GetProperty("done").GetInt32();
        _evalTotal = doc.RootElement.GetProperty("total").GetInt32();
        StateHasChanged();
    }

    [JSInvokable]
    public void OnSkin(bool loaded, string? note)
    {
        _skinLoaded = loaded;
        _skinNote = note;
        StateHasChanged();
    }

    [JSInvokable]
    public void OnError(string text)
    {
        _error = text;
        StateHasChanged();
    }

    public async ValueTask DisposeAsync()
    {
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
