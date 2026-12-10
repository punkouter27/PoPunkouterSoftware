using System.Diagnostics;
using System.Text;
using System.Text.Json;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Generates and smoke-tests UNITE reward plug-ins on demand from a behaviour's plain-English
/// description using the app's single Azure AI Foundry client (<see cref="AiTriageService"/>).
/// On the PC (when <c>docs/unite/tools/validate_skill_plugin.py</c> and Python are available),
/// every generated plug-in is AST-checked and stepped for 20 MuJoCo steps on the target creature
/// before saving; failures trigger one automatic repair round with the exact traceback.
/// </summary>
public sealed class BehaviourSkillGenerator(
    AiTriageService ai,
    LocalTrainingService local,
    UniteToolsClient tools,
    UniteCloudCreatures cloudModels,
    IWebHostEnvironment env,
    IConfiguration config,
    TimeProvider clock,
    ILogger<BehaviourSkillGenerator> logger)
{
    private const int MaxAttempts = 2;

    // Reasoning deployments count hidden reasoning tokens against this cap; 2000 truncated the
    // plug-in JSON mid-string. Two attempts at the 120 s AI client timeout still fit the 5 min client call.
    private const int MaxCompletionTokens = 8000;

    public bool IsAvailable => ai.IsEnabled;

    private string? DeploymentOverride =>
        config["BehaviourGenerator:Deployment"] is { Length: > 0 } dep ? dep : null;

    /// <summary>
    /// Generates (or tunes with <paramref name="feedback"/>) the reward plug-in for <paramref name="behaviour"/>.
    /// Returns the validated record ready to save to <see cref="UniteBehaviourStore"/>, or an error message.
    /// </summary>
    public async Task<(UniteGeneratedSkillRecord? Skill, string? Message)> GenerateAsync(
        UniteBehaviourRecord behaviour,
        UniteGeneratedSkillRecord? existing,
        string? creatureKind,
        string? feedback,
        string? telemetrySummary = null,
        string? keyframeDataUrl = null,
        CancellationToken ct = default)
    {
        if (!IsAvailable)
            return (null, "AI skill generation is disabled (FeatureFlags:EnableAiSummary is false).");

        var creature = UniteCreatures.OrDefault(behaviour.Creature);
        var contractSummary = await ReadContractSummaryAsync(creature, creatureKind, ct);
        var validKeyframe = AiTriageService.IsValidImageDataUrl(keyframeDataUrl) ? keyframeDataUrl : null;
        var promptText = BuildUserPrompt(behaviour, existing, creature, creatureKind, contractSummary, feedback, telemetrySummary, validKeyframe);

        string? lastError = null;
        string? lastOutput = null;

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var attemptPrompt = lastError is null
                ? promptText
                : $"{promptText}\n\nPREVIOUS ATTEMPT FAILED VALIDATION/SMOKE TEST:\n{lastError}\n" +
                  "Remove that construct everywhere it appears, in BOTH reward(env) and reward_torch(state); " +
                  "read env attributes directly (env.home_z) and use `key in dict` / dict.get for optional keys.\n\n" +
                  $"Previous output (fix the issue and return the full corrected JSON):\n{TextFormat.Truncate(lastOutput ?? "", 2500)}";

            var completion = await ai.CompleteAsync(SystemPrompt, attemptPrompt, maxCompletionTokens: MaxCompletionTokens,
                DeploymentOverride, validKeyframe, bypassCache: true, ct: ct);
            if (!completion.Available || string.IsNullOrWhiteSpace(completion.Summary))
            {
                return (null, completion.Reason switch
                {
                    "no-credential" => "Azure AI credentials are not configured on this host (set StatusNarrator:ApiKey, AzureOpenAI:ApiKey or sign in with az login).",
                    "disabled" => "AI skill generation is disabled.",
                    _ => $"Azure AI could not generate the reward right now ({completion.Reason ?? "unavailable"}). Try again in a moment.",
                });
            }

            lastOutput = completion.Summary;
            var (candidate, parseError) = SkillPluginValidator.ParseAndValidate(
                completion.Summary,
                behaviour.Skill,
                behaviour.Title,
                creatureKind,
                prompt: string.IsNullOrWhiteSpace(feedback) ? behaviour.Requirements : $"{behaviour.Requirements}\nFeedback: {feedback.Trim()}",
                model: completion.Model ?? AiTriageService.DefaultDeployment,
                now: clock.GetUtcNow());

            if (candidate is null)
            {
                lastError = parseError;
                logger.LogInformation("AI skill generation attempt {Attempt} for {Skill} failed validation: {Error}",
                    attempt, behaviour.Skill, parseError);
                continue;
            }

            // On the PC, run the real Python AST check + 20-step MuJoCo smoke test on the target creature.
            var (smokeRan, smokeOk, smokeTerms, smokeError) = await TrySmokeTestAsync(creature, candidate, ct);
            if (smokeRan && !smokeOk)
            {
                lastError = smokeError;
                logger.LogInformation("AI skill generation attempt {Attempt} for {Skill} failed MuJoCo smoke test: {Error}",
                    attempt, behaviour.Skill, smokeError);
                continue;
            }

            var finalRecord = candidate with
            {
                SmokeVerified = smokeRan && smokeOk,
                SmokeTerms = smokeTerms,
            };

            var note = finalRecord.SmokeVerified
                ? $"Generated '{finalRecord.SkillId}' with {finalRecord.Model} and verified in MuJoCo on {creature} ({string.Join(", ", smokeTerms)})."
                : $"Generated '{finalRecord.SkillId}' with {finalRecord.Model} (AST safety checks passed; MuJoCo smoke check runs at training start).";
            return (finalRecord, note);
        }

        return (null, $"Could not produce a valid reward after {MaxAttempts} attempts: {lastError ?? "unknown error"}");
    }

    private async Task<string> ReadContractSummaryAsync(string creature, string? creatureKind, CancellationToken ct)
    {
        var root = UnitePaths.CreaturesRoot(env.ContentRootPath);
        var path = root is null || !BehaviourIds.IsValid(creature) ? null : Path.Combine(root, creature, "contract.json");
        string? raw = path is not null && File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : null;
        if (raw is null && BehaviourIds.IsValid(creature)
            && await cloudModels.GetFileAsync(creature, "files", "contract.json", ct) is { } cloudBytes)
        {
            raw = Encoding.UTF8.GetString(cloudBytes);
        }
        if (raw is null)
            return $"creature={creature}, kind={creatureKind ?? "humanoid"} (contract file not on this host; use standard UNITE roles and always guard with 'if role in env.jm[\"roles\"]:' and 'if idx in env.jm[\"qpos\"]:').";

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var r = doc.RootElement;
            var kind = r.TryGetProperty("kind", out var k) ? k.GetString() : creatureKind ?? "humanoid";
            var rootBody = r.TryGetProperty("morphology", out var morph) && morph.TryGetProperty("root_body", out var rb)
                ? rb.GetString()
                : "pelvis";
            var joints = new List<string>();
            if (r.TryGetProperty("morphology", out var m) && m.TryGetProperty("joints", out var js) && js.ValueKind == JsonValueKind.Array)
            {
                foreach (var j in js.EnumerateArray())
                {
                    var role = j.TryGetProperty("role", out var rl) && rl.ValueKind == JsonValueKind.String ? rl.GetString() : null;
                    var name = j.TryGetProperty("name", out var nm) ? nm.GetString() : null;
                    var def = j.TryGetProperty("default", out var df) && df.ValueKind == JsonValueKind.Number ? df.GetDouble() : 0.0;
                    var rng = j.TryGetProperty("range", out var rg) && rg.ValueKind == JsonValueKind.Array && rg.GetArrayLength() == 2
                        ? $"[{rg[0].GetDouble():0.##}, {rg[1].GetDouble():0.##}]"
                        : "[-]";
                    joints.Add($"{(string.IsNullOrEmpty(role) ? $"(unmapped:{name})" : role)} default={def:0.##} range={rng}");
                }
            }
            return $"creature={creature}, kind={kind}, root_body={rootBody}\nJoints ({joints.Count}):\n  " + string.Join("\n  ", joints);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return $"creature={creature}, kind={creatureKind ?? "humanoid"}";
        }
    }

    internal static string BuildUserPrompt(
        UniteBehaviourRecord behaviour,
        UniteGeneratedSkillRecord? existing,
        string creature,
        string? creatureKind,
        string contractSummary,
        string? feedback,
        string? telemetrySummary = null,
        string? keyframeDataUrl = null)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine(inv, $"Target skill id: {behaviour.Skill}");
        sb.AppendLine(inv, $"Behaviour title: {behaviour.Title}");
        sb.AppendLine(inv, $"Requirements (what the robot must learn): {behaviour.Requirements}");
        if (!string.IsNullOrWhiteSpace(behaviour.Description) && behaviour.Description != behaviour.Requirements)
            sb.AppendLine(inv, $"Additional description: {behaviour.Description}");
        sb.AppendLine();
        sb.AppendLine("Target model contract:");
        sb.AppendLine(contractSummary);
        if (!string.IsNullOrWhiteSpace(creatureKind))
            sb.AppendLine(inv, $"Include \"{creatureKind}\" in body_types.");

        if (existing is not null)
        {
            sb.AppendLine();
            sb.AppendLine("Existing reward code being refined:");
            sb.AppendLine(existing.Code);
        }

        if (!string.IsNullOrWhiteSpace(telemetrySummary))
        {
            sb.AppendLine();
            sb.AppendLine("Live Step 5 3D rollout telemetry & biomechanics critique context:");
            sb.AppendLine(TextFormat.Truncate(telemetrySummary.Trim(), 1200));
            if (AiTriageService.IsValidImageDataUrl(keyframeDataUrl))
                sb.AppendLine("A rollout keyframe image is attached in this message; use it alongside the telemetry to address posture, stability, and torque headroom.");
        }

        if (!string.IsNullOrWhiteSpace(feedback))
        {
            sb.AppendLine();
            sb.AppendLine(inv, $"Owner tuning feedback to apply now: {feedback.Trim()}");
        }

        sb.AppendLine();
        sb.AppendLine(inv, $"Design the reward plug-in for '{creature}' and return ONLY the JSON object.");
        return sb.ToString();
    }

    private async Task<(bool Ran, bool Ok, List<string> Terms, string? Error)> TrySmokeTestAsync(
        string creature, UniteGeneratedSkillRecord skill, CancellationToken ct)
    {
        // On the PC the repo's Python runs it; in Azure (or for a cloud model, which is not in the repo) the tools service does.
        var repoRoot = tools.UseOnPc ? null : local.RepoRoot;
        var toolsDir = repoRoot is null ? "" : UnitePaths.ToolsDir(repoRoot);
        var validator = Path.Combine(toolsDir, "validate_skill_plugin.py");
        if (repoRoot is null || !File.Exists(validator) || !File.Exists(Path.Combine(UnitePaths.CreatureDir(repoRoot, creature), "contract.json")))
        {
            return tools.IsConfigured
                ? await tools.SmokeSkillAsync(creature, skill.SkillId, skill.Code, skill.ToTrainerSpecJson($"{skill.SkillId}.py"), ct)
                : (false, false, [], null);
        }

        var venvPython = Path.Combine(toolsDir, ".venv", "Scripts", "python.exe");
        var unixVenvPython = Path.Combine(toolsDir, ".venv", "bin", "python");
        string exe;
        List<string> args;
        if (File.Exists(venvPython) && UniteToolRunner.HasMujoco(venvPython))
        {
            exe = venvPython;
            args = [validator];
        }
        else if (File.Exists(unixVenvPython) && UniteToolRunner.HasMujoco(unixVenvPython))
        {
            exe = unixVenvPython;
            args = [validator];
        }
        else
        {
            exe = "uv";
            args = UniteToolRunner.UvArgs("mujoco==4.1.0", "numpy==2.5.5");
            args.Add(validator);
        }

        var tmpDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "unite-skill-smoke", Guid.NewGuid().ToString("N")[..12])).FullName;
        try
        {
            var pyFile = $"{skill.SkillId}.py";
            // No BOM: Encoding.UTF8 writes one, and Python's json.load rejects it.
            var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            await File.WriteAllTextAsync(Path.Combine(tmpDir, pyFile), skill.Code, utf8, ct);
            var specPath = Path.Combine(tmpDir, $"{skill.SkillId}.json");
            await File.WriteAllTextAsync(specPath, skill.ToTrainerSpecJson(pyFile), utf8, ct);

            args.AddRange(["--smoke", "--creature", creature, "--skill", skill.SkillId, "--spec", specPath, "--json"]);
            var psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = toolsDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in args)
                psi.ArgumentList.Add(a);
            psi.Environment["PYTHONUTF8"] = "1";

            using var process = Process.Start(psi);
            if (process is null)
                return (false, false, [], null);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var stdout = (await stdoutTask).Trim();
            var stderr = (await stderrTask).Trim();

            var lastLine = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
            if (lastLine.StartsWith('{') && lastLine.EndsWith('}'))
            {
                using var doc = JsonDocument.Parse(lastLine);
                var ok = doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
                if (ok)
                {
                    var terms = doc.RootElement.TryGetProperty("terms", out var tEl) && tEl.ValueKind == JsonValueKind.Array
                        ? tEl.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                        : [];
                    return (true, true, terms, null);
                }
                var err = doc.RootElement.TryGetProperty("error", out var errEl) ? errEl.GetString() : "Smoke check failed.";
                return (true, false, [], err);
            }

            return (true, false, [], $"Smoke check exited {process.ExitCode}: {TextFormat.Truncate(string.IsNullOrEmpty(stderr) ? stdout : stderr, 400)}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (true, false, [], "MuJoCo smoke check timed out after 45 s.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not run local MuJoCo smoke check for {Skill}", skill.SkillId);
            return (false, false, [], null);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    private const string SystemPrompt =
        """
        You are an expert reinforcement learning reward engineer for UNITE (MuJoCo 4.1.0 physics robots and creatures).
        Given a behaviour description and a creature's UNITE contract, design a reward plug-in that extends a standing UNITE base task.

        Return ONLY a valid JSON object (no markdown fences, no commentary) with this exact shape:
        {
          "label": "short plain-English phrase (<= 80 chars)",
          "base": "stand" | "walk" | "footwork" | "crawl" | "hold_centre",
          "body_types": ["humanoid"],
          "words": ["keyword1", "keyword2"],
          "command": { "vx": [0.0, 0.0], "vy": [0.0, 0.0], "wz": [0.0, 0.0], "still_prob": 1.0 },
          "code": "import math\nimport numpy as np\n\ndef reward(env) -> dict[str, float]:\n    ..."
        }

        Strict rules for `code`:
        1. ONLY import `numpy`, `math`, `mujoco`, or `torch` (and optional `from __future__ import annotations`). NEVER import os, sys, pathlib, subprocess, or anything else.
        2. NEVER use eval, exec, open, getattr, setattr, hasattr, globals, locals, or any `.__` dunder attribute. No mutable module-level globals. No top-level function calls.
           Every `env` attribute and `state` key listed below ALWAYS exists: read it directly (`env.home_z`, `state["qpos"]`), never through a getattr/hasattr fallback — the validator rejects any getattr call.
        3. Always define top-level `def reward(env) -> dict[str, float]:` (for CPU/eval) AND also define top-level `def reward_torch(state) -> dict[str, "torch.Tensor"]:` (for MuJoCo Warp GPU training at 40k steps/s, using `state["qpos"]`, `state["qvel"]`, `state["cmd"]`, `state["gait_phase"]`, `state["home_z"]`, `state["jm"]`, `state["torch"]`, returning `(N,)` tensors clamped to `[-2.0, 2.0]`).
        4. `env` attributes available:
           - `env.m`, `env.d`: MuJoCo MjModel and MjData (`qpos`, `qvel`, `xpos`, `xquat`, `sensordata`).
           - `env.c`: creature contract dict.
           - `env.cmd`: numpy array `[vx, vy, wz]`.
           - `env.gait_phase`: float cycle clock in [0, 1).
           - `env.step_count`: int, `env.control_dt`: float (typically 0.02 s), `env.home_z`: float (standing pelvis height in metres), `env.spawn_xy`: numpy array `[x, y]`, `env.prev_act`: numpy array.
           - `env.jm`: joint map dict with `env.jm["roles"]` (list of canonical UNITE role names), `env.jm["qpos"]` (dict role_index -> qpos index), `env.jm["qvel"]` (dict role_index -> qvel index), `env.jm["default"]` (numpy array of default angles by role_index).
        5. Always access joints safely by UNITE role (so the skill works across every model of that body type):
           ```python
           def _joint_q(env, role):
               roles = env.jm["roles"]
               if role not in roles:
                   return None
               i = roles.index(role)
               if i not in env.jm["qpos"]:
                   return None
               return float(env.d.qpos[env.jm["qpos"][i]])
           ```
        6. Return 1 to 5 clearly named Python `float` terms (each gets a `task_` prefix automatically). Positive values reward the desired behaviour; negative values penalise mistakes.
        7. Keep EVERY term strictly finite and bounded between -2.0 and +2.0 per step (use `math.exp(-err / scale)` or `float(np.clip(..., -2.0, 2.0))`). Never divide by zero. Always return at least one term even if a role is missing.
        8. Remember the core standing/locomotion terms already reward staying upright, smooth actions, and low torque, so focus `reward(env)` cleanly on what distinguishes this specific behaviour.
        """;
}
