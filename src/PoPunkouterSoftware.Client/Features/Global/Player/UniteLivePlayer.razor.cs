using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>
/// Code-behind for <see cref="UniteLivePlayer"/> (3D simulation playback + 10-corner test conditions).
/// </summary>
public partial class UniteLivePlayer
{
    [Inject] private PortfolioApiClient Api { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;

    [Parameter] public string BehaviourId { get; set; } = "";
    [Parameter, EditorRequired] public string PolicySha256 { get; set; } = "";
    [Parameter] public string? CreatureId { get; set; }
    [Parameter] public string? Corner { get; set; }
    [Parameter] public string Title { get; set; } = "Finished behavior";
    [Parameter] public bool AutoPlay { get; set; }
    [Parameter] public IReadOnlyDictionary<string, bool>? CornerResults { get; set; }

    private static readonly HashSet<string> GantryCorners = ["nominal", "payload_hi", "motor_weak", "latency_max", "sensor_noise"];
    private static readonly HashSet<string> SupineCorners = ["nominal", "friction_lo", "friction_hi", "payload_hi", "motor_weak", "latency_max", "sensor_noise"];
    private static readonly Dictionary<string, Dictionary<string, JsonElement>> VirtualHumanoidCorners = BuildVirtualCorners(0.8);
    private static readonly Dictionary<string, Dictionary<string, JsonElement>> VirtualSmallCreatureCorners = BuildVirtualCorners(0.35);

    private static Dictionary<string, Dictionary<string, JsonElement>> BuildVirtualCorners(double pushMps)
    {
        static JsonElement Num(double v)
        {
            using var doc = JsonDocument.Parse(v.ToString(CultureInfo.InvariantCulture));
            return doc.RootElement.Clone();
        }
        return new(StringComparer.Ordinal)
        {
            ["nominal"] = new(StringComparer.Ordinal),
            ["friction_lo"] = new(StringComparer.Ordinal) { ["floor_friction"] = Num(0.4) },
            ["push"] = new(StringComparer.Ordinal) { ["push_max_mps"] = Num(pushMps) },
            ["slope"] = new(StringComparer.Ordinal) { ["terrain_slope_max_deg"] = Num(5.0) },
            ["rough"] = new(StringComparer.Ordinal) { ["terrain_rough_max_m"] = Num(0.02) },
        };
    }

    private bool IsPhysicalRobot =>
        string.Equals(_creatureId, GlobalBrainStore.DefaultCreature, StringComparison.OrdinalIgnoreCase);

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
    private bool _disposed;
    private CancellationTokenSource? _loadCts;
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
    private bool? _skinLoaded;
    private bool _showSkin = true;
    private bool _showPhysics;
    private GlobalCreatureDto? _creatureMeta;
    private Dictionary<string, bool> _candidateCorners = new(StringComparer.Ordinal);

    private bool IsLegacyHumanoidRig =>
        !IsPhysicalRobot
        && _creatureMeta is { Hardware: false, Joints: > 0 and < 34 }
        && string.Equals(_creatureMeta.Kind, "humanoid", StringComparison.OrdinalIgnoreCase)
        && _creatureMeta.Skinned.Count > 0;

    private GlobalUniteGalleryCreatureDto? Creature => _gallery?.Creatures.FirstOrDefault(c => c.Id == _creatureId);

    private IReadOnlyDictionary<string, bool>? EffectiveCornerResults =>
        CornerResults is { Count: > 0 } ? CornerResults : (_candidateCorners.Count > 0 ? _candidateCorners : null);

    private IReadOnlyDictionary<string, Dictionary<string, JsonElement>> ApplicableCorners
    {
        get
        {
            if (_gallery is null)
                return new Dictionary<string, Dictionary<string, JsonElement>>();
            if (_posture == "gantry")
                return _gallery.Corners.Where(kv => GantryCorners.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
            if (_posture == "supine")
                return _gallery.Corners.Where(kv => SupineCorners.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
            if (!IsPhysicalRobot)
            {
                var isHumanoid = string.IsNullOrEmpty(Creature?.Kind)
                    || string.Equals(Creature.Kind, "humanoid", StringComparison.OrdinalIgnoreCase);
                var virtualFive = isHumanoid ? VirtualHumanoidCorners : VirtualSmallCreatureCorners;
                var merged = new Dictionary<string, Dictionary<string, JsonElement>>(virtualFive, StringComparer.Ordinal);
                foreach (var kv in _gallery.Corners)
                    merged.TryAdd(kv.Key, kv.Value);
                return merged;
            }

            return _gallery.Corners;
        }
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
        corner is { Length: > 0 } && ApplicableCorners.TryGetValue(corner, out var spec)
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
                var match = gallery.Creatures
                    .SelectMany(cr => cr.Brains.Select(b => (Creature: cr, Brain: b)))
                    .FirstOrDefault(x => string.Equals(x.Brain.PolicySha256, PolicySha256, StringComparison.OrdinalIgnoreCase));
                _creatureId = match.Creature?.Id
                    ?? (CreatureId is { Length: > 0 } cid ? cid : GlobalBrainStore.DefaultCreature);
                _candidateCorners = match.Brain?.Corners is { Count: > 0 } corners
                    ? corners.ToDictionary(kv => kv.Key, kv => kv.Value.Pass, StringComparer.Ordinal)
                    : new Dictionary<string, bool>(StringComparer.Ordinal);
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
                _candidateCorners = new Dictionary<string, bool>(c.Corners, StringComparer.Ordinal);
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
            try
            {
                var unite = await Api.GetGlobalUniteAsync(ct);
                _creatureMeta = unite?.Creatures.FirstOrDefault(c => string.Equals(c.Id, _creatureId, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                _creatureMeta = null;
            }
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
        _skinLoaded = null;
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
        _time = 0;
        _fellAtStep = null;
        await SafeJsInterop.TryInvokeVoidAsync(_module, "reset", id);
    }

    private async Task OnConditionsChanged(UniteConditions next)
    {
        _conditions = next;
        _time = 0;
        _fellAtStep = null;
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

    private async Task SelectPreset(int idx)
    {
        if (idx < 0 || idx >= _presets.Count || _module is null || _player is not { } id)
            return;
        _activePreset = idx;
        await SafeJsInterop.TryInvokeVoidAsync(_module, "setCommand", id, _presets[idx].Cmd);
    }

    /// <summary>Captures a compact JPEG data URL of the current 3D viewport for AI reward tuning.</summary>
    public async Task<string?> CaptureKeyframeAsync()
    {
        if (_disposed || !_ready || _module is null || _player is not { } id)
            return null;
        try
        {
            return await _module.InvokeAsync<string?>("captureKeyframe", id);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Plain-English rollout telemetry summary of the active 3D test session for AI reward tuning.</summary>
    public string DescribeRolloutTelemetry()
    {
        var parts = new List<string>
        {
            $"creature={_creatureId}",
            $"posture={_posture}",
            $"sim_time={_time.ToString("0.00", CultureInfo.InvariantCulture)}s",
            _fellAtStep is { } fell && _controlDt > 0
                ? $"fell_at={(fell * _controlDt).ToString("0.00", CultureInfo.InvariantCulture)}s"
                : "upright=true",
        };
        if (!_conditions.IsNominal)
        {
            parts.Add($"conditions=friction:{(_conditions.Friction?.ToString("0.00", CultureInfo.InvariantCulture) ?? "nominal")},payloadFrac:{_conditions.PayloadMassFrac:0.00},motor:{_conditions.MotorScale:0.00},slope:{_conditions.SlopeDeg:0.0}deg,latencyMs:{_conditions.LatencyMs:0},noise:{_conditions.Noise}");
        }
        if (EffectiveCornerResults is { Count: > 0 } corners)
        {
            var failed = corners.Where(kv => !kv.Value).Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
            parts.Add(failed.Count == 0
                ? $"corners={corners.Count}/{corners.Count} passed"
                : $"corners={corners.Count - failed.Count}/{corners.Count} passed; failed=[{string.Join(",", failed)}]");
        }
        return string.Join("; ", parts);
    }

    [JSInvokable]
    public void OnProgress(string text)
    {
        if (_disposed) return;
        _progress = text;
        StateHasChanged();
    }

    [JSInvokable]
    public void OnReady(string json)
    {
        if (_disposed) return;
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        _controlDt = root.GetProperty("controlDt").GetDouble();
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
    public void OnSkin(bool loaded, string? note)
    {
        if (_disposed) return;
        _skinLoaded = loaded;
        StateHasChanged();
    }

    [JSInvokable]
    public void OnError(string? text)
    {
        if (_disposed) return;
        _error = string.IsNullOrWhiteSpace(text) ? null : text;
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
