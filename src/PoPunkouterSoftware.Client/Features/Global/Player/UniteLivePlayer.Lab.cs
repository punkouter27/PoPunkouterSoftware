using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

public partial class UniteLivePlayer
{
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

}
