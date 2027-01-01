using System.Text;
using System.Text.Json;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Generates and smoke-tests UNITE reward plug-ins on demand from a behaviour's plain-English
/// description using the app's single Azure AI Foundry client (<see cref="AiTriageService"/>).
/// On the PC (when <c>unite/tools/validate_skill_plugin.py</c> and Python are available),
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

    private string? FastDeploymentOverride =>
        config["BehaviourGenerator:FastDeployment"] is { Length: > 0 } fast
            ? fast
            : config["AzureOpenAI:FastDeployment"] is { Length: > 0 } shared
                ? shared
                : AiTriageService.DefaultDeployment;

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

            // Two-tier AI routing: cheap/fast Azure deployment on attempt 1; escalate to reasoning deployment on retry.
            var deployment = attempt == 1 ? FastDeploymentOverride : (DeploymentOverride ?? FastDeploymentOverride);
            var tokenBudget = attempt == 1 && !string.Equals(deployment, DeploymentOverride, StringComparison.OrdinalIgnoreCase)
                ? 4500
                : MaxCompletionTokens;
            var completion = await ai.CompleteAsync(SystemPrompt, attemptPrompt, maxCompletionTokens: tokenBudget,
                deployment, validKeyframe, bypassCache: true, ct: ct);
            if (!completion.Available || string.IsNullOrWhiteSpace(completion.Summary))
                return (null, AiTriageService.FormatConfigError(completion.Reason, "reward"));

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

    /// <summary>Validates and MuJoCo/GPU smoke-tests owner-edited Python code for an existing AI-generated skill.</summary>
    public async Task<(UniteGeneratedSkillRecord? Skill, string? Message)> ValidateEditedCodeAsync(
        UniteBehaviourRecord behaviour,
        UniteGeneratedSkillRecord existing,
        string rawCode,
        CancellationToken ct = default)
    {
        var code = rawCode.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();
        if (code.Length > 0)
            code += "\n";
        if (SkillPluginValidator.ValidateCode(code) is { } validationError)
            return (null, validationError);

        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(code))).ToLowerInvariant();
        var candidate = existing with
        {
            Code = code,
            CodeSha256 = sha,
            SmokeVerified = false,
            SmokeTerms = [],
            UpdatedAt = clock.GetUtcNow(),
        };

        var creature = UniteCreatures.OrDefault(behaviour.Creature);
        var (smokeRan, smokeOk, smokeTerms, smokeError) = await TrySmokeTestAsync(creature, candidate, ct);
        if (smokeRan && !smokeOk)
            return (null, smokeError ?? "MuJoCo smoke check failed.");

        var finalRecord = candidate with
        {
            SmokeVerified = smokeRan && smokeOk,
            SmokeTerms = smokeTerms,
        };
        var note = finalRecord.SmokeVerified
            ? $"Saved '{finalRecord.SkillId}' — verified in MuJoCo (and reward_torch when present) on {creature} ({string.Join(", ", smokeTerms)})."
            : $"Saved '{finalRecord.SkillId}' — AST safety checks passed (MuJoCo smoke check runs at training start).";
        return (finalRecord, note);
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
                    var axis = j.TryGetProperty("axis", out var ax) && ax.ValueKind == JsonValueKind.Array && ax.GetArrayLength() == 3
                        ? $"[{ax[0].GetDouble():0.##}, {ax[1].GetDouble():0.##}, {ax[2].GetDouble():0.##}]"
                        : "[-]";
                    var rng = j.TryGetProperty("range", out var rg) && rg.ValueKind == JsonValueKind.Array && rg.GetArrayLength() == 2
                        ? $"[{rg[0].GetDouble():0.##}, {rg[1].GetDouble():0.##}]"
                        : "[-]";
                    joints.Add($"{(string.IsNullOrEmpty(role) ? $"(unmapped:{name})" : role)} axis={axis} default={def:0.##} range={rng}");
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
        if (!string.IsNullOrWhiteSpace(behaviour.ParentSkill) && !BehaviourInheritance.IsExplicitScratch(behaviour.ParentSkill))
            sb.AppendLine(inv, $"Preferred parent/base skill to inherit from: {behaviour.ParentSkill} (use \"base\": \"{behaviour.ParentSkill}\" when it is a supported standing base).");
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

        var tmpDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "unite-skill-smoke", Guid.NewGuid().ToString("N")[..12])).FullName;
        try
        {
            var pyFile = $"{skill.SkillId}.py";
            // No BOM: Encoding.UTF8 writes one, and Python's json.load rejects it.
            var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            await File.WriteAllTextAsync(Path.Combine(tmpDir, pyFile), skill.Code, utf8, ct);
            var specPath = Path.Combine(tmpDir, $"{skill.SkillId}.json");
            await File.WriteAllTextAsync(specPath, skill.ToTrainerSpecJson(pyFile), utf8, ct);

            var run = await UniteToolRunner.RunJsonLineAsync(
                repoRoot,
                toolsDir,
                [validator, "--smoke", "--creature", creature, "--skill", skill.SkillId, "--spec", specPath, "--json"],
                UniteToolRunner.SkillSmokePackages,
                ct);
            if (!run.Started)
                return (false, false, [], null);
            if (run.TimedOut)
                return (true, false, [], "MuJoCo smoke check timed out after 45 s.");
            if (run.JsonLine is not null)
            {
                using var doc = JsonDocument.Parse(run.JsonLine);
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

            return (true, false, [], $"Smoke check exited {run.ExitCode}: {TextFormat.Truncate(string.IsNullOrEmpty(run.Stderr) ? run.Stdout : run.Stderr, 400)}");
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
          "base": "stand" | "walk" | "footwork" | "hold_centre",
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
        9. Heading-frame velocity (REQUIRED for locomotion): `qvel[0:2]` is in WORLD frame while `cmd[0:2]` is in the robot's heading frame, and episodes reset at random yaw `[-pi, pi]`. Always rotate `qvel[0:2]` by root yaw before comparing against `cmd[0:2]`:
           - numpy: `qw, qx, qy, qz = root_quat; yaw = math.atan2(2.0*(qw*qz + qx*qy), 1.0 - 2.0*(qy*qy + qz*qz)); c, s = math.cos(yaw), math.sin(yaw); vx_b, vy_b = c*vx_w + s*vy_w, -s*vx_w + c*vy_w`
           - torch: `yaw = torch.atan2(2.0*(qw*qz + qx*qy), 1.0 - 2.0*(qy*qy + qz*qz)); c, s = torch.cos(yaw), torch.sin(yaw); vx_b = c*vx_w + s*vy_w; vy_b = -s*vx_w + c*vy_w`
        10. No static-pose reward hacks on locomotion skills (`base` = `"walk"` or `"footwork"`): NEVER add unconditional upright/level, neutral-hip symmetry, or static `|thigh - default|` bonuses that pay a stationary or crouching robot (total reward at `vx=0` must stay <= 1.0/step, and moving at commanded speed must beat standing/crouching still by >= 0.25/step). Gate every gait/style bonus by `speed_gate = clip(vx_b / max(cmd_vx, 0.3), 0.0, 1.0)`.
        11. Non-vanishing gradient from rest & joint axes: for fast forward locomotion, include a linear progress term `clip(vx_b / max(cmd_vx, 0.3), -0.5, 1.0)` or keep `command.vx[0] <= 0.5` so PPO gets gradient from `vx=0`. Check each joint's `axis=[x, y, z]` in the contract summary (e.g. quadruped `*_hip` joints with `axis=[1, 0, 0]` are lateral roll/abduction, while `*_thigh`/`*_calf` with `axis=[0, 1, 0]` drive sagittal stride swing).
        12. Omnidirectional movement & turning (REQUIRED for ALL locomotion skills): every locomotion skill (`base` = `"walk"` or `"footwork"`, or any walking/running/racing/navigation skill) MUST train omnidirectional movement in all directions AND left/right turning (`command.vy` at least `[-0.35, 0.35]`, `command.wz` at least `[-0.8, 0.8]`). NEVER penalize `vy_b` or `wz` toward zero when `cmd[1]` or `cmd[2]` is non-zero — always track `(vy_b - cmd[1])` and `(qvel[5] - cmd[2])` so the policy can steer around curves and move in every direction.
        """;
}
