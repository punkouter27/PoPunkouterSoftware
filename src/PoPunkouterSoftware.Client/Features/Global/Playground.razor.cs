using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

public partial class Playground
{
    private sealed record ZoneDef(string Id, string Label, double[] Spawn, double Yaw);

    private static readonly ZoneDef[] Zones =
    [
        new("flat", "Flat Plaza", [0, 0, 0.02], 0),
        new("stands", "Gantry Stands", [0, -6.7, 0.0], -Math.PI / 2),
        new("bumpy", "Bumpy Hills", [11.0, 0, 0.14], Math.PI),
        new("ramps", "8°–12° Ramps", [-11.8, 0, 0.62], 0),
        new("stairs", "Stairs & Curbs", [0, 12.2, 0.22], -Math.PI / 2),
        new("obstacles", "Obstacle Yard", [0, -10.5, 0.02], Math.PI / 2),
    ];

    // Stand-only (gantry) UNITE posture skills (docs/unite/postures.json); lined up side by side in the Gantry Stands bay.
    private static readonly HashSet<string> GantrySkills = new(StringComparer.OrdinalIgnoreCase)
    {
        "air_kick", "air_march", "air_squat", "air_step", "ankle_flex", "arm_reach", "arm_wave",
        "cheer", "elbow_curl", "gantry_hold", "head_look", "leg_swing", "waist_twist", "wrist_turn",
    };

    private const double StandRowY = -6.7;
    private const double StandRowSpacing = 1.35;
    private const double StandRowYaw = -Math.PI / 2;

    private static bool IsGantryBrain(PlaygroundBrainDto brain) => GantrySkills.Contains(brain.Skill);

    private (double[] Spawn, double Yaw) StandSlotFor(PlaygroundBrainDto brain)
    {
        var gantryBrains = (_manifest?.Brains ?? [])
            .Where(IsGantryBrain)
            .OrderBy(b => b.Skill, StringComparer.OrdinalIgnoreCase)
            .ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var index = gantryBrains.FindIndex(b => string.Equals(b.Name, brain.Name, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            index = gantryBrains.Count;
        var count = Math.Max(1, gantryBrains.Count);
        var x = (index - (count - 1) / 2.0) * StandRowSpacing;
        return ([x, StandRowY, 0.0], StandRowYaw);
    }

    public sealed class TelemetryRow
    {
        public string AgentId { get; set; } = "";
        public string BrainName { get; set; } = "";
        public string CreatureId { get; set; } = "";
        public string Skill { get; set; } = "";
        public string Posture { get; set; } = "standing";
        public string Zone { get; set; } = "Flat Plaza";
        public double Speed { get; set; }
        public bool Fell { get; set; }
        public bool Ready { get; set; }
        public string? Error { get; set; }
    }

    /// <summary>The brain to land on: "Watch it in The Playground" on UNITE Home (PlaygroundLinks.For).</summary>
    [SupplyParameterFromQuery(Name = "brain")] public string? BrainQuery { get; set; }

    private const string NeedsSelection = "Acts on the selected creature: spawn or click one first";

    private string? _missingBrain;
    private Dictionary<string, string> _behaviourTitles = new(StringComparer.Ordinal);

    private ElementReference _canvas;
    private IJSObjectReference? _module;
    private DotNetObjectReference<Playground>? _self;
    private int? _pgId;
    private bool _initializing;
    private bool _ready;
    private bool _disposed;

    private PlaygroundManifestDto? _manifest;
    private bool _loading = true;
    private bool _syncing;
    private string? _error;
    private string? _syncMessage;
    private bool _syncOk = true;

    private bool _playing = true;
    private string _cameraMode = "overview";
    private string _clickMode = "select";
    private string? _selectedAgentId;
    private readonly HashSet<string> _activeBrains = new(StringComparer.Ordinal);
    private List<TelemetryRow> _telemetry = [];
    private bool _initialSpawnDone;

    private double _gravityScale = 1.0;
    private double _friction = 1.0;
    private double _windMps;
    private double _motorScale = 1.0;
    private double _noiseScale;

    protected override async Task OnInitializedAsync() => await LoadAsync();

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_disposed || _loading || _error is not null || _pgId is not null || _initializing)
            return;

        _initializing = true;
        try
        {
            _module ??= await JS.InvokeAsync<IJSObjectReference>("import", "./js/unite/unite-playground.js");
            _self ??= DotNetObjectReference.Create(this);
            _pgId = await _module.InvokeAsync<int>("createPlayground", _canvas, _self);
            if (!_initialSpawnDone && _manifest is { Brains.Count: > 0 })
            {
                _initialSpawnDone = true;
                if (!await SpawnRequestedAsync())
                    await SpawnDefaultAgentsAsync();
            }
            else if (!_initialSpawnDone && !string.IsNullOrWhiteSpace(BrainQuery))
            {
                _missingBrain = BrainQuery;
            }
            _ready = true;
            StateHasChanged();
        }
        catch (Exception ex) when (!_disposed)
        {
            _error = FriendlyError.Describe(ex);
            StateHasChanged();
        }
        finally
        {
            _initializing = false;
        }
    }

    private async Task LoadAsync()
    {
        _loading = true;
        _error = null;
        try
        {
            var titles = LoadTitlesAsync();
            _manifest = await Api.GetPlaygroundAsync();
            _behaviourTitles = await titles;
        }
        catch (Exception ex)
        {
            _error = FriendlyError.Describe(ex);
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task<Dictionary<string, string>> LoadTitlesAsync()
    {
        try
        {
            var list = await Api.GetGlobalBehavioursAsync();
            return list?.Behaviours.ToDictionary(b => b.Id, b => b.Title, StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or TaskCanceledException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    private string DisplayName(string brainName) =>
        PlaygroundLinks.Behaviour(brainName) is { } parsed && _behaviourTitles.TryGetValue(parsed.BehaviourId, out var title)
            ? $"{title} v{parsed.Version}"
            : brainName;

    private bool IsRequested(string brainName) => string.Equals(brainName, BrainQuery, StringComparison.OrdinalIgnoreCase);

    private string? KnownBehaviour(string brainName) =>
        PlaygroundLinks.Behaviour(brainName) is { } parsed && _behaviourTitles.ContainsKey(parsed.BehaviourId) ? parsed.BehaviourId : null;

    private string HomeLinkFor(string brainName, string stage) =>
        KnownBehaviour(brainName) is { } behaviourId
            ? $"/global/home?behaviour={Uri.EscapeDataString(behaviourId)}&tab={stage}"
            : "/global/home";

    private async Task<bool> SpawnRequestedAsync()
    {
        if (string.IsNullOrWhiteSpace(BrainQuery) || _manifest is null)
            return false;
        var brain = _manifest.Brains.FirstOrDefault(b => string.Equals(b.Name, BrainQuery, StringComparison.OrdinalIgnoreCase));
        if (brain is null)
        {
            _missingBrain = BrainQuery;
            return false;
        }
        if (IsGantryBrain(brain))
        {
            var slot = StandSlotFor(brain);
            await SpawnBrainAsync(brain, slot.Spawn, slot.Yaw);
        }
        else
        {
            await SpawnBrainAsync(brain, Zones[0].Spawn, Zones[0].Yaw);
        }
        if (!_activeBrains.Contains(brain.Name))
            return false;
        await FollowAgentAsync(brain.Name);
        return true;
    }

    private async Task DeleteCopyAsync(PlaygroundBrainDto brain)
    {
        _syncing = true;
        _syncMessage = null;
        try
        {
            if (_activeBrains.Remove(brain.Name) && _module is not null && _pgId is { } id)
                await _module.InvokeVoidAsync("despawnAgent", id, brain.Name);
            await EnsureSelectionAsync();
            var resp = await Api.RemoveFromPlaygroundAsync(brain.Name);
            _syncOk = resp.Ok;
            _syncMessage = resp.Message;
            if (resp.Ok)
                _manifest = resp.Manifest;
        }
        catch (Exception ex)
        {
            _syncOk = false;
            _syncMessage = FriendlyError.Describe(ex);
        }
        finally
        {
            _syncing = false;
        }
    }

    private async Task SyncAsync()
    {
        _syncing = true;
        _syncMessage = null;
        try
        {
            var resp = await Api.SyncPlaygroundAsync();
            _syncOk = resp.Ok;
            _syncMessage = resp.Message;
            if (resp.Ok)
            {
                _manifest = resp.Manifest;
                if (_pgId is not null && _activeBrains.Count == 0 && _manifest.Brains.Count > 0)
                    await SpawnDefaultAgentsAsync();
            }
        }
        catch (Exception ex)
        {
            _syncOk = false;
            _syncMessage = FriendlyError.Describe(ex);
        }
        finally
        {
            _syncing = false;
        }
    }

    private async Task SpawnDefaultAgentsAsync()
    {
        if (_manifest is null || _pgId is null)
            return;

        // 1. Spawn the best free-roam brain per creature on Flat Plaza (walkers stay inside the blue ring).
        var freeRoamPicks = _manifest.Brains
            .Where(b => !IsGantryBrain(b))
            .GroupBy(b => b.CreatureId)
            .Select(g => g.OrderByDescending(b => b.Skill == "walk" ? 2 : b.Skill == "stand" ? 1 : 0)
                .ThenByDescending(b => b.CornersPassed)
                .First())
            .Take(4)
            .ToList();

        var roamZones = Zones.Where(z => z.Id != "stands").ToArray();
        for (var i = 0; i < freeRoamPicks.Count; i++)
        {
            var z = roamZones[i % roamZones.Length];
            await SpawnBrainAsync(freeRoamPicks[i], z.Spawn, z.Yaw);
        }

        // 2. Line up all stand-only (gantry) behaviors adjacent to each other on their stands.
        var gantryBrains = _manifest.Brains
            .Where(IsGantryBrain)
            .OrderBy(b => b.Skill, StringComparer.OrdinalIgnoreCase)
            .ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        for (var i = 0; i < gantryBrains.Count; i++)
        {
            var x = (i - (gantryBrains.Count - 1) / 2.0) * StandRowSpacing;
            await SpawnBrainAsync(gantryBrains[i], [x, StandRowY, 0.0], StandRowYaw);
        }

        // Auto-select the first spawned creature (keeping Overview camera) so Follow/Props/Shove/Teleport work immediately.
        await EnsureSelectionAsync();
    }

    private async Task EnsureSelectionAsync()
    {
        if (_pgId is null || _module is null)
            return;
        if (_selectedAgentId is not null && _activeBrains.Contains(_selectedAgentId))
            return;
        var next = _activeBrains.FirstOrDefault();
        _selectedAgentId = next;
        if (next is not null)
            await _module.InvokeVoidAsync("selectAgent", _pgId.Value, next, false);
    }

    private async Task ToggleBrainSpawnAsync(PlaygroundBrainDto brain)
    {
        if (_pgId is null || _module is null)
            return;
        if (_activeBrains.Contains(brain.Name))
        {
            _activeBrains.Remove(brain.Name);
            await _module.InvokeVoidAsync("despawnAgent", _pgId.Value, brain.Name);
            await EnsureSelectionAsync();
            return;
        }
        if (IsGantryBrain(brain))
        {
            var standSlot = StandSlotFor(brain);
            await SpawnBrainAsync(brain, standSlot.Spawn, standSlot.Yaw);
            await EnsureSelectionAsync();
            return;
        }
        var roamZones = Zones.Where(z => z.Id != "stands").ToArray();
        var slot = _activeBrains.Count;
        var zone = roamZones[slot % roamZones.Length];
        double[] pos = [zone.Spawn[0] + (slot / roamZones.Length) * 1.4, zone.Spawn[1] + (slot % 2) * 1.1, zone.Spawn[2]];
        await SpawnBrainAsync(brain, pos, zone.Yaw);
        await EnsureSelectionAsync();
    }

    private async Task SpawnBrainAsync(PlaygroundBrainDto brain, double[] spawnPos, double yaw)
    {
        if (_pgId is null || _module is null || _manifest is null)
            return;
        var model = _manifest.Models.FirstOrDefault(m => m.Id == brain.CreatureId);
        if (model is null)
            return;
        _activeBrains.Add(brain.Name);
        await _module.InvokeVoidAsync("spawnAgent", _pgId.Value, brain.Name, model, brain, spawnPos, yaw);
    }

    private async Task FollowAgentAsync(string agentId)
    {
        if (_pgId is null || _module is null)
            return;
        _selectedAgentId = agentId;
        _cameraMode = "follow";
        await _module.InvokeVoidAsync("selectAgent", _pgId.Value, agentId, true);
    }

    private async Task ZoomInAsync()
    {
        if (_pgId is null || _module is null || _selectedAgentId is null)
            return;
        if (await _module.InvokeAsync<bool>("zoomToSelected", _pgId.Value))
            _cameraMode = "follow";
    }

    private async Task SetCameraAsync(string mode)
    {
        _cameraMode = mode;
        if (_pgId is not null && _module is not null)
            await _module.InvokeVoidAsync("setCameraMode", _pgId.Value, mode);
    }

    private async Task SetClickModeAsync(string mode)
    {
        _clickMode = mode;
        if (_pgId is not null && _module is not null)
            await _module.InvokeVoidAsync("setClickMode", _pgId.Value, mode);
    }

    private async Task TogglePlayAsync()
    {
        _playing = !_playing;
        if (_pgId is not null && _module is not null)
            await _module.InvokeVoidAsync("setPlaying", _pgId.Value, _playing);
    }

    private async Task ResetAllAsync()
    {
        if (_pgId is not null && _module is not null)
            await _module.InvokeVoidAsync("resetAll", _pgId.Value);
    }

    private async Task TeleportAsync(string zoneId)
    {
        if (_pgId is not null && _module is not null)
            await _module.InvokeVoidAsync("teleportSelected", _pgId.Value, zoneId);
    }

    private async Task DropPropAsync(string kind)
    {
        if (_pgId is not null && _module is not null)
            await _module.InvokeVoidAsync("dropPropOnSelected", _pgId.Value, kind);
    }

    private async Task ShoveSelectedAsync()
    {
        if (_pgId is not null && _module is not null)
            await _module.InvokeVoidAsync("shoveSelected", _pgId.Value);
    }

    private async Task ApplyPresetAsync(string preset)
    {
        switch (preset)
        {
            case "ice":
                _gravityScale = 1.0; _friction = 0.35; _windMps = 0.0; _motorScale = 1.0; _noiseScale = 0.0;
                break;
            case "heavy":
                _gravityScale = 1.3; _friction = 1.0; _windMps = 0.0; _motorScale = 0.9; _noiseScale = 0.0;
                break;
            case "wind":
                _gravityScale = 1.0; _friction = 1.0; _windMps = 0.9; _motorScale = 1.0; _noiseScale = 0.0;
                break;
            case "weak":
                _gravityScale = 1.0; _friction = 0.85; _windMps = 0.3; _motorScale = 0.75; _noiseScale = 0.03;
                break;
            default:
                _gravityScale = 1.0; _friction = 1.0; _windMps = 0.0; _motorScale = 1.0; _noiseScale = 0.0;
                break;
        }
        await PushEnvironmentAsync();
    }

    private async Task OnEnvChangedAsync(double? gravity = null, double? friction = null, double? wind = null,
        double? motor = null, double? noise = null)
    {
        if (gravity is { } g) _gravityScale = g;
        if (friction is { } f) _friction = f;
        if (wind is { } w) _windMps = w;
        if (motor is { } m) _motorScale = m;
        if (noise is { } n) _noiseScale = n;
        await PushEnvironmentAsync();
    }

    private async Task PushEnvironmentAsync()
    {
        if (_pgId is null || _module is null)
            return;
        await _module.InvokeVoidAsync("setEnvironment", _pgId.Value, new
        {
            gravityScale = _gravityScale,
            friction = _friction,
            windMps = _windMps,
            motorScale = _motorScale,
            noiseScale = _noiseScale,
        });
    }

    [JSInvokable]
    public void OnPlaygroundTelemetry(string? selectedAgentId, string cameraMode, List<TelemetryRow> rows)
    {
        if (_disposed)
            return;
        _selectedAgentId = selectedAgentId;
        _cameraMode = cameraMode;
        _telemetry = rows;
        StateHasChanged();
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        if (_module is not null && _pgId is { } id)
        {
            try { await _module.InvokeVoidAsync("disposePlayground", id); } catch { /* ignore */ }
        }
        if (_module is not null)
        {
            try { await _module.DisposeAsync(); } catch { /* ignore */ }
        }
        _self?.Dispose();
        GC.SuppressFinalize(this);
    }
}
