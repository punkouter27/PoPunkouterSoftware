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
        new("stairs", "Stairs & Curbs", [0, 6.4, 0.02], Math.PI / 2),
        new("obstacles", "Obstacle Yard", [0, -10.5, 0.02], Math.PI / 2),
    ];

    private const double StandRowY = -6.7;
    private const double StandRowSpacing = 1.35;
    private const double StandRowYaw = -Math.PI / 2;

    // Stand-only (gantry) brains are lined up side by side in the Gantry Stands bay.
    private static bool IsGantryBrain(PlaygroundBrainDto brain) => UnitePostures.Of(brain.Skill) == UnitePostures.Gantry;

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

    /// <summary>Comma-separated brains to spawn side-by-side in a lineup (e.g. an 8-way RL Matrix).</summary>
    [SupplyParameterFromQuery(Name = "brains")] public string? BrainsQuery { get; set; }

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
    private bool _parkBusy;
    private bool _deletingAllPlayground;

    private PlaygroundManifestDto? _manifest;
    private bool _loading = true;
    private string? _error;
    private string? _webglError;

    private bool _playing = true;
    private string _cameraMode = "overview";
    private string? _selectedAgentId;
    private readonly HashSet<string> _activeBrains = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedModels = new(StringComparer.OrdinalIgnoreCase);
    private List<TelemetryRow> _telemetry = [];
    private bool _initialSpawnDone;
    private DateTimeOffset? _factorySyncedAt;
    private string _rosterSearch = "";
    private bool _activeOnly;
    private string _steerMode = "auto";
    private string _envPresetId = "nominal";
    private string? _compareBrainA;
    private string? _compareBrainB;
    private List<BrainChoice> _compareBrainChoices = [];
    private Dictionary<string, string> _displayNameCache = new(StringComparer.Ordinal);

    private sealed record BrainChoice(string Name, string Label);
    private sealed record EnvPreset(string Id, string Label, double GravityScale, double Friction, double WindMps, double NoiseScale, double MotorScale);

    private static readonly EnvPreset[] EnvPresets =
    [
        new("nominal", "Nominal", 1.0, 1.0, 0.0, 0.0, 1.0),
        new("slippery", "Slippery ice", 1.0, 0.18, 0.0, 0.0, 1.0),
        new("weak_motors", "Weak motors (75%)", 1.0, 1.0, 0.0, 0.0, 0.75),
        new("wind", "Wind gusts", 1.0, 1.0, 1.15, 0.0, 1.0),
        new("noise", "Sensor noise", 1.0, 1.0, 0.0, 1.0, 1.0),
        new("heavy", "Heavy gravity (1.45×)", 1.45, 1.0, 0.0, 0.0, 1.0),
    ];

    private string ActiveEnvLabel => EnvPresets.FirstOrDefault(p => p.Id == _envPresetId)?.Label ?? "Nominal";

    private IReadOnlyList<BrainChoice> CompareBrainChoices => _compareBrainChoices;

    private List<IGrouping<string, PlaygroundBrainDto>> FilteredCreatureGroups()
    {
        if (_manifest is null)
            return [];
        IEnumerable<PlaygroundBrainDto> brains = _manifest.Brains;
        if (_activeOnly)
            brains = brains.Where(b => _activeBrains.Contains(b.Name));
        if (!string.IsNullOrWhiteSpace(_rosterSearch))
        {
            var term = _rosterSearch.Trim();
            brains = brains.Where(b =>
            {
                var model = _manifest.Models.FirstOrDefault(m => m.Id == b.CreatureId);
                return (model?.Name.Contains(term, StringComparison.OrdinalIgnoreCase) == true)
                    || b.CreatureId.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || b.Skill.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || b.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || DisplayName(b.Name).Contains(term, StringComparison.OrdinalIgnoreCase);
            });
        }
        return brains
            .GroupBy(b => b.CreatureId)
            .OrderByDescending(g => g.Any(b => IsRequested(b.Name)))
            .ToList();
    }

    private string SelectedPosture
    {
        get
        {
            if (_selectedAgentId is null)
                return "standing";
            if (_telemetry.FirstOrDefault(t => string.Equals(t.AgentId, _selectedAgentId, StringComparison.Ordinal)) is { Posture.Length: > 0 } tel)
                return tel.Posture;
            var brain = _manifest?.Brains.FirstOrDefault(b => string.Equals(b.Name, _selectedAgentId, StringComparison.Ordinal));
            return brain is not null ? (UnitePostures.Of(brain.Skill) ?? "standing") : "standing";
        }
    }

    private bool IsFixedPosture => SelectedPosture is "gantry" or "supine";

    private static bool IsSlopedZone(string zoneId) => zoneId is "bumpy" or "ramps" or "stairs";

    private static bool IsLocomotionSkill(string? skill) =>
        skill is "walk" or "walk_slow" or "base_walk" or "trotting_pace" or "trot" or "run" or "sprint"
            or "race_sprint" or "move_forward" or "crawl" or "crawl_patrol" or "footwork" or "scuttle";

    private static double[] SafeSpawnForZone(ZoneDef zone, int slot)
    {
        if (zone.Id == "ramps")
        {
            var y = ((slot % 3) - 1) * 1.6;
            var x = -12.0 + ((slot / 3) % 2 == 0 ? 0.0 : -0.6);
            return [Math.Clamp(x, -12.8, -11.0), Math.Clamp(y, -2.4, 2.4), zone.Spawn[2]];
        }
        if (zone.Id == "stairs")
        {
            var x = ((slot % 3) - 1) * 1.8;
            return [Math.Clamp(x, -3.0, 3.0), 12.2, zone.Spawn[2]];
        }
        if (zone.Id == "flat")
        {
            if (slot == 0)
                return [0.0, 0.0, zone.Spawn[2]];
            var ring = (slot - 1) / 6;
            var posInRing = (slot - 1) % 6;
            var angle = posInRing * (Math.PI * 2.0 / 6.0) + ring * (Math.PI / 6.0);
            var radius = 1.7 + ring * 1.5;
            return [Math.Round(Math.Cos(angle) * radius, 2), Math.Round(Math.Sin(angle) * radius, 2), zone.Spawn[2]];
        }
        return [zone.Spawn[0] + ((slot / 3) % 2) * 1.2, zone.Spawn[1] + (slot % 2) * 1.1, zone.Spawn[2]];
    }

    private string ShoveTitle => _selectedAgentId is null
        ? NeedsSelection
        : IsFixedPosture
            ? $"Shove is disabled for {SelectedPosture} creatures (fixed to their {(SelectedPosture == "gantry" ? "gantry stand" : "supine mat")})."
            : "Push the selected creature sideways";

    private string TeleportTitle(ZoneDef z) => _selectedAgentId is null
        ? NeedsSelection
        : IsFixedPosture && IsSlopedZone(z.Id)
            ? $"{z.Label} is disabled for {SelectedPosture} creatures (requires flat ground)."
            : $"Move the selected creature to {z.Label}";

    private bool IsModelExpanded(string creatureId) => _expandedModels.Contains(creatureId);

    private bool AllModelsExpanded =>
        _manifest is { Brains.Count: > 0 }
        && _manifest.Brains.Select(b => b.CreatureId).Distinct(StringComparer.OrdinalIgnoreCase).All(_expandedModels.Contains);

    private void ToggleModelExpanded(string creatureId)
    {
        if (!_expandedModels.Add(creatureId))
            _expandedModels.Remove(creatureId);
    }

    private void ToggleExpandAllModels()
    {
        if (_manifest is null)
            return;
        if (AllModelsExpanded)
        {
            _expandedModels.Clear();
            return;
        }
        foreach (var id in _manifest.Brains.Select(b => b.CreatureId).Distinct(StringComparer.OrdinalIgnoreCase))
            _expandedModels.Add(id);
    }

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
            else if (!_initialSpawnDone && (!string.IsNullOrWhiteSpace(BrainQuery) || !string.IsNullOrWhiteSpace(BrainsQuery)))
            {
                _missingBrain = !string.IsNullOrWhiteSpace(BrainQuery) ? BrainQuery : BrainsQuery;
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
            var syncTask = LoadFactorySyncAsync();
            _manifest = await Api.GetPlaygroundAsync();
            _behaviourTitles = await titles;
            _factorySyncedAt = await syncTask;
            RebuildBrainLabelCaches();
            if (_manifest is { Brains.Count: >= 2 })
            {
                // Prefer two healthy, high-passing standing locomotion/stand rivals instead of alphabetical first two.
                var rankedCompare = _manifest.Brains
                    .Where(b => !IsGantryBrain(b) && !b.Skill.Contains("crouch", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(b => IsLocomotionSkill(b.Skill) ? 2 : b.Skill == "stand" ? 1 : 0)
                    .ThenByDescending(b => b.CornersPassed)
                    .ThenByDescending(b => b.CreatureId is "unitree_r1_a5" or "audience_spider8" or "go2" ? 1 : 0)
                    .ToList();
                var fallbackA = rankedCompare.ElementAtOrDefault(0)?.Name ?? _manifest.Brains[0].Name;
                var fallbackB = rankedCompare.FirstOrDefault(b =>
                        !string.Equals(b.Name, fallbackA, StringComparison.Ordinal)
                        && !string.Equals(b.CreatureId, rankedCompare[0].CreatureId, StringComparison.OrdinalIgnoreCase))?.Name
                    ?? rankedCompare.ElementAtOrDefault(1)?.Name
                    ?? _manifest.Brains[1].Name;
                _compareBrainA ??= fallbackA;
                _compareBrainB ??= fallbackB;
            }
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

    private async Task<DateTimeOffset?> LoadFactorySyncAsync()
    {
        try
        {
            var status = await Api.GetFactoryAsync();
            return status is { HasRun: true } ? status.GeneratedAt : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or TaskCanceledException)
        {
            return null;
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

    private void RebuildBrainLabelCaches()
    {
        _displayNameCache = new(StringComparer.Ordinal);
        if (_manifest is null)
        {
            _compareBrainChoices = [];
            return;
        }
        var choices = new List<BrainChoice>(_manifest.Brains.Count);
        foreach (var b in _manifest.Brains)
        {
            var display = ComputeDisplayName(b.Name, b);
            _displayNameCache[b.Name] = display;
            var modelLabel = _manifest.Models.FirstOrDefault(m => m.Id == b.CreatureId)?.Name ?? UniteStepper.ModelName(b.CreatureId);
            var choiceLabel = display.StartsWith(modelLabel, StringComparison.OrdinalIgnoreCase)
                ? display
                : $"{modelLabel} · {display}";
            choices.Add(new BrainChoice(b.Name, choiceLabel));
        }
        _compareBrainChoices = choices;
    }

    private string DisplayName(string brainName)
    {
        if (_displayNameCache.TryGetValue(brainName, out var cached))
            return cached;
        var brain = _manifest?.Brains.FirstOrDefault(b => string.Equals(b.Name, brainName, StringComparison.Ordinal));
        var computed = ComputeDisplayName(brainName, brain);
        _displayNameCache[brainName] = computed;
        return computed;
    }

    private string ComputeDisplayName(string brainName, PlaygroundBrainDto? brain)
    {
        if (brain is { Label.Length: > 0 } labeled)
            return labeled.Label;
        if (PlaygroundLinks.Behaviour(brainName) is { } parsed && _behaviourTitles.TryGetValue(parsed.BehaviourId, out var title))
            return parsed.Version > 0 ? $"{title} v{parsed.Version}" : title;
        return HumanizeBrainName(brainName, brain);
    }

    private string HumanizeBrainName(string brainName, PlaygroundBrainDto? brain)
    {
        if (string.IsNullOrWhiteSpace(brainName))
            return brainName;
        var modelName = brain is not null
            ? (_manifest?.Models.FirstOrDefault(m => m.Id == brain.CreatureId)?.Name ?? UniteStepper.ModelName(brain.CreatureId))
            : null;
        var skillLabel = brain is { Skill.Length: > 0 }
            ? BehaviourInheritance.FormatSkillLabel(brain.Skill)
            : null;
        var verMatch = System.Text.RegularExpressions.Regex.Match(brainName, @"(?:^|_)v(\d+)(?:$|_)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var verSuffix = verMatch.Success ? $" v{verMatch.Groups[1].Value}" : "";
        if (!string.IsNullOrWhiteSpace(modelName) && !string.IsNullOrWhiteSpace(skillLabel))
            return $"{modelName} · {skillLabel}{verSuffix}";
        var cleaned = System.Text.RegularExpressions.Regex.Replace(brainName, @"_(?:portable|q\d+[a-z]*)$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var words = cleaned.Split('_', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Length > 0 && char.IsLower(w[0]) && !(w.Length >= 2 && w[0] == 'v' && char.IsDigit(w[1]))
                ? char.ToUpperInvariant(w[0]) + w[1..]
                : w);
        return string.Join(' ', words);
    }

    private string OverheadLabel(string brainName)
    {
        var full = DisplayName(brainName);
        var open = full.IndexOf('[');
        var close = full.IndexOf(']');
        if (open >= 0 && close > open + 1)
            return full[(open + 1)..close].Trim();
        return full.Length <= 26 ? full : full[..25] + "…";
    }

    private sealed record MatrixGroup(string Key, string Label, string CreatureId, List<PlaygroundBrainDto> Brains);

    private List<MatrixGroup> DetectedMatrixGroups()
    {
        if (_manifest is null)
            return [];
        return _manifest.Brains
            .Where(b => UniteRlMatrix.GroupPrefix(b.Name) is not null)
            .GroupBy(b => UniteRlMatrix.GroupPrefix(b.Name)!, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() >= 2)
            .Select(g =>
            {
                var ordered = g.OrderBy(b => MatrixComboOrder(b.Name)).ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase).ToList();
                var cid = ordered[0].CreatureId;
                var modelName = _manifest.Models.FirstOrDefault(m => m.Id == cid)?.Name ?? UniteStepper.ModelName(cid);
                return new MatrixGroup(g.Key, $"{modelName} · {BehaviourInheritance.FormatSkillLabel(ordered[0].Skill)} ({ordered.Count}/8)", cid, ordered);
            })
            .ToList();
    }

    private static int MatrixComboOrder(string brainName)
    {
        for (var i = 0; i < UniteRlMatrix.Combos.Count; i++)
        {
            var token = $"_mx_{UniteRlMatrix.Combos[i].Slug}";
            if (brainName.Contains(token, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return 99;
    }

    private static double[] LineupSpawnFor(int index, int total)
    {
        if (total <= 1)
            return [0.0, 0.0, 0.02];
        var cols = total <= 4 ? total : (total + 1) / 2;
        var rows = (total + cols - 1) / cols;
        var col = index % cols;
        var row = index / cols;
        var x = Math.Round((col - (cols - 1) / 2.0) * 1.75, 2);
        var y = Math.Round(((rows - 1) / 2.0 - row) * 2.1, 2);
        return [x, y, 0.02];
    }

    private bool IsRequested(string brainName) =>
        string.Equals(brainName, BrainQuery, StringComparison.OrdinalIgnoreCase)
        || ParseBrainsQuery().Contains(brainName, StringComparer.OrdinalIgnoreCase);

    private List<string> ParseBrainsQuery() =>
        string.IsNullOrWhiteSpace(BrainsQuery)
            ? []
            : BrainsQuery.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(12)
                .ToList();

    private async Task<bool> SpawnRequestedAsync()
    {
        if (_manifest is null)
            return false;

        var requestedMany = ParseBrainsQuery();
        if (requestedMany.Count > 0)
        {
            var matched = new List<PlaygroundBrainDto>();
            var missing = new List<string>();
            foreach (var name in requestedMany)
            {
                var b = _manifest.Brains.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (b is not null)
                    matched.Add(b);
                else
                    missing.Add(name);
            }
            if (missing.Count > 0)
                _missingBrain = string.Join(", ", missing);
            if (matched.Count == 0)
                return false;
            await SpawnLineupAsync(matched);
            return true;
        }

        if (string.IsNullOrWhiteSpace(BrainQuery))
            return false;
        var brain = _manifest.Brains.FirstOrDefault(b => string.Equals(b.Name, BrainQuery, StringComparison.OrdinalIgnoreCase));
        if (brain is null)
        {
            _missingBrain = BrainQuery;
            return false;
        }
        _expandedModels.Add(brain.CreatureId);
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

    private async Task SpawnLineupAsync(IReadOnlyList<PlaygroundBrainDto> brains)
    {
        if (_pgId is null || _module is null || brains.Count == 0 || _parkBusy)
            return;
        _parkBusy = true;
        try
        {
            await ClearParkInternalAsync();
            await Task.Yield();
            var picks = brains.Take(10).ToList();
            for (var i = 0; i < picks.Count; i++)
            {
                var brain = picks[i];
                _expandedModels.Add(brain.CreatureId);
                if (IsGantryBrain(brain))
                {
                    var x = (i - (picks.Count - 1) / 2.0) * StandRowSpacing;
                    await SpawnBrainAsync(brain, [x, StandRowY, 0.0], StandRowYaw);
                }
                else
                {
                    await SpawnBrainAsync(brain, LineupSpawnFor(i, picks.Count), -Math.PI / 2);
                }
            }
            _selectedAgentId = picks[0].Name;
            await SafeJsInterop.TryInvokeVoidAsync(_module, "selectAgent", _pgId.Value, _selectedAgentId, false);
            await SetCameraAsync(picks.All(IsGantryBrain) ? "overview" : "lineup");
        }
        finally
        {
            _parkBusy = false;
        }
    }

    private async Task SpawnDefaultAgentsAsync()
    {
        if (_manifest is null || _pgId is null)
            return;

        // 1. Spawn up to 2 rock-solid free-roam walkers/quadrupeds on Flat Plaza so initial WASM memory stays <30 MB
        // and the opening scene shows upright, physically stable locomotion immediately.
        var freeRoamPicks = _manifest.Brains
            .Where(b => !IsGantryBrain(b))
            .GroupBy(b => b.CreatureId)
            .Select(g => g.OrderByDescending(b => b.Skill is "walk" or "crawl_patrol" or "trot" ? 3 : b.Skill == "stand" ? 2 : 0)
                .ThenByDescending(b => b.CornersPassed)
                .First())
            .OrderByDescending(b => b.CreatureId is "go2" or "unitree_r1_a5" or "audience_spider8" or "audience_worm3" ? 1 : 0)
            .ThenByDescending(b => b.CornersPassed)
            .Take(2)
            .ToList();

        var flatZone = Zones[0];
        for (var i = 0; i < freeRoamPicks.Count; i++)
        {
            await SpawnBrainAsync(freeRoamPicks[i], SafeSpawnForZone(flatZone, i), flatZone.Yaw);
        }

        // 2. Line up 2 stand-only (gantry) behaviors so auto-spawn stays well inside WASM heap limits.
        var gantryBrains = _manifest.Brains
            .Where(IsGantryBrain)
            .OrderBy(b => b.Skill, StringComparer.OrdinalIgnoreCase)
            .ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
            .Take(2)
            .ToList();
        for (var i = 0; i < gantryBrains.Count; i++)
        {
            var x = (i - (gantryBrains.Count - 1) / 2.0) * StandRowSpacing;
            await SpawnBrainAsync(gantryBrains[i], [x, StandRowY, 0.0], StandRowYaw);
        }

        // Keep Overview camera on initial load so all zones & active creatures are visible immediately.
        await EnsureSelectionAsync();
        await SetCameraAsync("overview");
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
            await SafeJsInterop.TryInvokeVoidAsync(_module, "selectAgent", _pgId.Value, next, false);
    }

    private async Task ToggleBrainSpawnAsync(PlaygroundBrainDto brain)
    {
        if (_pgId is null || _module is null)
            return;
        if (_activeBrains.Contains(brain.Name))
        {
            _activeBrains.Remove(brain.Name);
            await SafeJsInterop.TryInvokeVoidAsync(_module, "despawnAgent", _pgId.Value, brain.Name);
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
        var slot = _activeBrains.Count;
        var zone = IsLocomotionSkill(brain.Skill)
            ? Zones.Where(z => z.Id != "stands").ToArray()[slot % 4]
            : Zones[0];
        await SpawnBrainAsync(brain, SafeSpawnForZone(zone, slot), zone.Yaw);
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
        await SafeJsInterop.TryInvokeVoidAsync(_module, "spawnAgent", _pgId.Value, brain.Name, model, brain, spawnPos, yaw, OverheadLabel(brain.Name));
    }

    private async Task FollowAgentAsync(string agentId)
    {
        if (_pgId is null || _module is null)
            return;
        _selectedAgentId = agentId;
        _cameraMode = "follow";
        await SafeJsInterop.TryInvokeVoidAsync(_module, "selectAgent", _pgId.Value, agentId, true);
    }

    private async Task FocusSelectedAsync()
    {
        if (_pgId is null || _module is null || _selectedAgentId is null)
            return;
        _cameraMode = "follow";
        await SafeJsInterop.TryInvokeVoidAsync(_module, "zoomToSelected", _pgId.Value);
    }

    private async Task SoloSelectedAsync()
    {
        if (_pgId is null || _module is null || _selectedAgentId is null || _parkBusy)
            return;
        _parkBusy = true;
        try
        {
            var keep = _selectedAgentId;
            foreach (var id in _activeBrains.Where(id => !string.Equals(id, keep, StringComparison.Ordinal)).ToList())
            {
                _activeBrains.Remove(id);
                await SafeJsInterop.TryInvokeVoidAsync(_module, "despawnAgent", _pgId.Value, id);
            }
            await FocusSelectedAsync();
        }
        finally
        {
            _parkBusy = false;
        }
    }

    private async Task ClearParkAsync()
    {
        if (_pgId is null || _module is null || _parkBusy)
            return;
        _parkBusy = true;
        try
        {
            await ClearParkInternalAsync();
        }
        finally
        {
            _parkBusy = false;
        }
    }

    private async Task ClearParkInternalAsync()
    {
        if (_pgId is null || _module is null)
            return;
        _activeBrains.Clear();
        _selectedAgentId = null;
        _telemetry = [];
        await SafeJsInterop.TryInvokeVoidAsync(_module, "clearPark", _pgId.Value);
        await SetCameraAsync("overview");
    }

    private async Task DeleteAllPlaygroundAsync()
    {
        if (_deletingAllPlayground || _parkBusy)
            return;
        _deletingAllPlayground = true;
        _error = null;
        StateHasChanged();
        try
        {
            await ClearParkInternalAsync();
            var (result, problem) = await Api.ClearPlaygroundAsync();
            if (_disposed)
                return;
            if (problem is not null)
            {
                _error = problem;
                return;
            }
            _manifest = result?.Manifest ?? new PlaygroundManifestDto();
            _expandedModels.Clear();
            _compareBrainA = null;
            _compareBrainB = null;
            RebuildBrainLabelCaches();
            Api.InvalidateGlobal();
        }
        catch (Exception ex) when (!_disposed)
        {
            _error = FriendlyError.Describe(ex);
        }
        finally
        {
            _deletingAllPlayground = false;
            StateHasChanged();
        }
    }

    private async Task ResetAgentAsync(string agentId)
    {
        if (_pgId is null || _module is null)
            return;
        await SafeJsInterop.TryInvokeVoidAsync(_module, "resetAgent", _pgId.Value, agentId);
    }

    private async Task SetCameraAsync(string mode)
    {
        _cameraMode = mode;
        if (_pgId is not null && _module is not null)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setCameraMode", _pgId.Value, mode);
    }

    private async Task TogglePlayAsync()
    {
        _playing = !_playing;
        if (_pgId is not null && _module is not null)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setPlaying", _pgId.Value, _playing);
    }

    private async Task ResetAllAsync()
    {
        if (_pgId is not null && _module is not null)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "resetAll", _pgId.Value);
    }

    private async Task TeleportAsync(string zoneId)
    {
        if (_pgId is not null && _module is not null && !(IsFixedPosture && IsSlopedZone(zoneId)))
            await SafeJsInterop.TryInvokeVoidAsync(_module, "teleportSelected", _pgId.Value, zoneId);
    }

    private async Task DropPropAsync(string kind)
    {
        if (_pgId is not null && _module is not null)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "dropPropOnSelected", _pgId.Value, kind);
    }

    private async Task ShoveSelectedAsync()
    {
        if (_pgId is not null && _module is not null && !IsFixedPosture)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "shoveSelected", _pgId.Value);
    }

    private async Task ShoveAllAsync()
    {
        if (_pgId is not null && _module is not null)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "shoveAll", _pgId.Value);
    }

    private async Task SetSteerAsync(string mode, double vx, double vy, double wz, bool clear)
    {
        _steerMode = mode;
        if (_pgId is not null && _module is not null && _selectedAgentId is not null)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setAgentCommand", _pgId.Value, _selectedAgentId, vx, vy, wz, clear);
    }

    private async Task ApplyEnvPresetAsync(EnvPreset preset)
    {
        _envPresetId = preset.Id;
        if (_pgId is not null && _module is not null)
        {
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setEnvironment", _pgId.Value, new
            {
                gravityScale = preset.GravityScale,
                friction = preset.Friction,
                windMps = preset.WindMps,
                noiseScale = preset.NoiseScale,
                motorScale = preset.MotorScale,
            });
        }
    }

    private async Task CompareBrainsAsync()
    {
        if (_manifest is null || _pgId is null || _parkBusy || string.IsNullOrWhiteSpace(_compareBrainA) || string.IsNullOrWhiteSpace(_compareBrainB))
            return;
        var a = _manifest.Brains.FirstOrDefault(b => string.Equals(b.Name, _compareBrainA, StringComparison.Ordinal));
        var b = _manifest.Brains.FirstOrDefault(b => string.Equals(b.Name, _compareBrainB, StringComparison.Ordinal));
        if (a is null || b is null)
            return;
        _parkBusy = true;
        try
        {
            await ClearParkInternalAsync();
            await Task.Yield();
            var posA = IsGantryBrain(a) ? new[] { -StandRowSpacing * 0.5, StandRowY, 0.0 } : new[] { -1.05, 0.0, 0.02 };
            var yawA = IsGantryBrain(a) ? StandRowYaw : -Math.PI / 2;
            var posB = IsGantryBrain(b) ? new[] { StandRowSpacing * 0.5, StandRowY, 0.0 } : new[] { 1.05, 0.0, 0.02 };
            var yawB = IsGantryBrain(b) ? StandRowYaw : -Math.PI / 2;
            await SpawnBrainAsync(a, posA, yawA);
            await SpawnBrainAsync(b, posB, yawB);
            _selectedAgentId = a.Name;
            await SetCameraAsync("lineup");
        }
        finally
        {
            _parkBusy = false;
        }
    }

    [JSInvokable]
    public void OnWebGlContextLost(string message)
    {
        if (_disposed)
            return;
        _webglError = message;
        StateHasChanged();
    }

    [JSInvokable]
    public void OnWebGlContextRestored()
    {
        if (_disposed)
            return;
        _webglError = null;
        StateHasChanged();
    }

    private bool _showVfxBar;
    private bool _labOpen;
    private string _shaderMode = "pbr";
    private bool _audioEnabled;
    private bool _showHeatmap;
    private bool _showForces;
    private readonly List<double> _speedHistory = [];

    private int VfxActiveCount =>
        (_shaderMode != "pbr" ? 1 : 0) + (_showHeatmap ? 1 : 0) + (_showForces ? 1 : 0);

    private async Task SetShaderModeAsync(string mode)
    {
        _shaderMode = mode;
        if (_pgId is not null && _module is not null)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setShaderMode", _pgId.Value, mode);
    }

    private async Task ToggleAudioAsync()
    {
        if (_pgId is null || _module is null)
            return;
        var next = !_audioEnabled;
        _audioEnabled = await _module.InvokeAsync<bool>("setAudioEnabled", _pgId.Value, next);
    }

    private async Task ToggleHeatmapAsync()
    {
        _showHeatmap = !_showHeatmap;
        if (_pgId is not null && _module is not null)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setShowHeatmap", _pgId.Value, _showHeatmap);
    }

    private async Task ToggleForcesAsync()
    {
        _showForces = !_showForces;
        if (_pgId is not null && _module is not null)
            await SafeJsInterop.TryInvokeVoidAsync(_module, "setShowForces", _pgId.Value, _showForces);
    }

    private string SparklinePoints()
    {
        if (_speedHistory.Count < 2)
            return "0,20 120,20";
        var max = Math.Max(1.0, _speedHistory.Max());
        var pts = new List<string>(_speedHistory.Count);
        for (var i = 0; i < _speedHistory.Count; i++)
        {
            var x = i * (120.0 / Math.Max(1, _speedHistory.Count - 1));
            var y = 20.0 - Math.Clamp(_speedHistory[i] / max, 0, 1) * 18.0;
            pts.Add($"{x:0.#},{y:0.#}");
        }
        return string.Join(" ", pts);
    }

    [JSInvokable]
    public void OnPlaygroundTelemetry(string? selectedAgentId, string cameraMode, List<TelemetryRow> rows)
    {
        if (_disposed)
            return;
        _selectedAgentId = selectedAgentId;
        _cameraMode = cameraMode;
        _telemetry = rows;
        var selSpeed = selectedAgentId is not null
            ? rows.FirstOrDefault(r => string.Equals(r.AgentId, selectedAgentId, StringComparison.Ordinal))?.Speed ?? 0
            : rows.Count > 0 ? rows.Average(r => r.Speed) : 0;
        _speedHistory.Add(Math.Max(0, selSpeed));
        if (_speedHistory.Count > 28)
            _speedHistory.RemoveAt(0);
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
