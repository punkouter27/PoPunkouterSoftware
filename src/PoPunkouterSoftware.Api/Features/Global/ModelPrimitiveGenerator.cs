using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Generates, compiles, and previews non-skinned programmatic UNITE creatures and objects (worms, spiders, chairs,
/// cabinets, props, custom mechanisms) from plain-English descriptions using Azure AI Foundry (<see cref="AiTriageService"/>)
/// and verifies every draft in real MuJoCo 4.1.0 via <c>unite/tools/unite_primitive.py --preview-mjcf</c>.
/// Failures trigger one automatic repair attempt with the exact MuJoCo error.
/// </summary>
public sealed partial class ModelPrimitiveGenerator(
    AiTriageService ai,
    LocalTrainingService local,
    UniteToolsClient tools,
    IWebHostEnvironment env,
    IConfiguration config,
    ILogger<ModelPrimitiveGenerator> logger)
{
    private const int MaxAttempts = 3;
    private static readonly string[] ToolPackages = [UniteToolRunner.Mujoco, UniteToolRunner.Numpy, "pyyaml==6.0.4"];
    private static readonly JsonSerializerOptions SnakeCase = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public bool IsAiAvailable => ai.IsEnabled;

    /// <summary>Checks both feature flag and live credential readiness (60 s cached).</summary>
    public Task<(bool Ready, string? Reason)> CheckAiReadyAsync(CancellationToken ct = default) =>
        ai.CheckAuthReadyAsync(ct);

    /// <summary>True when MuJoCo runs on this PC (Development with the repo); otherwise the UNITE tools service runs it.</summary>
    public bool IsLocal => env.IsDevelopment() && local.RepoRoot is not null && !tools.UseOnPc;

    public string? PreviewUnavailable =>
        IsLocal
            ? !File.Exists(Path.Combine(UnitePaths.ToolsDir(local.RepoRoot!), "unite_primitive.py"))
                ? "The UNITE primitive generator (unite/tools/unite_primitive.py) is missing from this repo checkout."
                : null
            : tools.IsConfigured
                ? null
                : "Previewing and building models needs the UNITE tools service (UniteTools:BaseUrl and UniteTools:ApiKey are not set on this host).";

    private string? FastDeploymentOverride =>
        config["ModelGenerator:FastDeployment"] is { Length: > 0 } fast
            ? fast
            : config["AzureOpenAI:FastDeployment"] is { Length: > 0 } shared
                ? shared
                : AiTriageService.DefaultDeployment;

    private string? DeploymentOverride =>
        config["ModelGenerator:Deployment"] is { Length: > 0 } dep
            ? dep
            : config["BehaviourGenerator:Deployment"] is { Length: > 0 } bdep
                ? bdep
                : null;

    /// <summary>
    /// Generates (or refines) a programmatic non-skinned MJCF creature or object from plain English,
    /// validates and compiles it in MuJoCo, and returns the exact 3D preview payload.
    /// </summary>
    public async Task<(ModelGeneratePreviewDto? Preview, string? Problem)> GenerateAsync(
        ModelGenerateRequest request, CancellationToken ct = default)
    {
        if (PreviewUnavailable is { } why)
            return (null, why);
        if (!IsAiAvailable)
            return (null, "AI model generation is disabled (FeatureFlags:EnableAiSummary is false).");

        var userPrompt = BuildUserPrompt(request);
        string? lastError = null;
        string? lastOutput = null;

        var validImage = AiTriageService.IsValidImageDataUrl(request.ImageDataUrl) ? request.ImageDataUrl : null;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var attemptPrompt = lastError is null
                ? userPrompt
                : $"{userPrompt}\n\nPREVIOUS ATTEMPT FAILED MUJOCO VALIDATION / STABILITY CHECK:\n{lastError}\n\n" +
                  $"Fix the MJCF error and return ONLY the full corrected JSON object.\n" +
                  $"Previous output excerpt:\n{TextFormat.Truncate(lastOutput ?? "", 3000)}";

            // Two-tier AI routing (cost optimization): use fast/cheap deployment on attempt 1, escalating to the reasoning
            // deployment only when validation/MuJoCo repair is needed (attempt >= 2).
            var deployment = attempt == 1 ? FastDeploymentOverride : (DeploymentOverride ?? FastDeploymentOverride);
            var tokenBudget = attempt == 1 && !string.Equals(deployment, DeploymentOverride, StringComparison.OrdinalIgnoreCase)
                ? 4500
                : 8000;
            var completion = await ai.CompleteAsync(SystemPrompt, attemptPrompt, maxCompletionTokens: tokenBudget, deployment, imageDataUrl: validImage, ct: ct);
            if (!completion.Available || string.IsNullOrWhiteSpace(completion.Summary))
                return (null, AiTriageService.FormatConfigError(completion.Reason, "model"));

            lastOutput = completion.Summary;
            var (draft, parseError) = ParseAiResponse(completion.Summary);
            if (draft is null)
            {
                lastError = parseError;
                logger.LogInformation("AI model generation attempt {Attempt} failed parsing: {Error} | excerpt: {Excerpt}",
                    attempt, parseError, TextFormat.Truncate(completion.Summary, 250));
                continue;
            }

            var requestedKind = request.Kind != "auto" ? request.Kind : draft.Kind;
            var requestedCategory = request.Category != "auto" ? request.Category : draft.Category;
            var (preview, compileErr) = await CompileMjcfPreviewAsync(draft.Mjcf, requestedKind, requestedCategory, ct);
            if (preview is null)
            {
                lastError = compileErr;
                logger.LogInformation("AI model generation attempt {Attempt} failed MuJoCo check: {Error}", attempt, compileErr);
                continue;
            }

            if (ValidateGeneratedMotion(request, preview) is { } motionErr)
            {
                lastError = motionErr;
                logger.LogInformation("AI model generation attempt {Attempt} failed joint/actuator check: {Error}", attempt, motionErr);
                continue;
            }

            preview.SuggestedId = !string.IsNullOrWhiteSpace(request.Id)
                ? SanitizeId(request.Id)
                : SanitizeId(draft.Id, request.Prompt);
            preview.Title = string.IsNullOrWhiteSpace(draft.Title) ? preview.SuggestedId : draft.Title.Trim();
            preview.Summary = string.IsNullOrWhiteSpace(draft.Summary)
                ? $"{preview.Bodies} bodies, {preview.Joints} joints, {preview.Actuators} motors"
                : draft.Summary.Trim();
            preview.Description = request.Prompt.Trim();
            preview.Model = completion.Model ?? AiTriageService.DefaultDeployment;
            AppendWarnings(preview, AnalyzeMorphologyWarnings(request, preview));
            return (preview, null);
        }

        return (null, $"Could not produce a valid MuJoCo model after {MaxAttempts} attempts: {lastError ?? "unknown error"}");
    }

    /// <summary>Compiles &amp; validates raw/edited MJCF XML directly in MuJoCo and returns the 3D preview payload.</summary>
    public async Task<(ModelGeneratePreviewDto? Preview, string? Problem)> PreviewMjcfAsync(
        ModelPreviewMjcfRequest request, CancellationToken ct = default)
    {
        if (PreviewUnavailable is { } why)
            return (null, why);
        var (preview, err) = await CompileMjcfPreviewAsync(request.Mjcf, request.Kind, request.Category, ct);
        if (preview is not null)
            AppendWarnings(preview, AnalyzeMorphologyWarnings(null, preview));
        return (preview, err);
    }

    /// <summary>Compiles a built-in preset (worm, spider, chair, cabinet) in MuJoCo and returns the 3D preview payload.</summary>
    public async Task<(ModelGeneratePreviewDto? Preview, string? Problem)> PreviewPresetAsync(
        ModelPreviewPresetRequest request, CancellationToken ct = default)
    {
        if (PreviewUnavailable is { } why)
            return (null, why);
        if (!IsLocal)
        {
            var (remote, problem) = await tools.PreviewPresetAsync(request, ct);
            if (remote is not null)
                NamePreset(remote, request);
            return (remote, problem);
        }

        var args = new List<string> { "unite_primitive.py", "--preview-preset", request.Kind, "--json" };
        if (request.Kind == ModelPrimitives.Worm)
            args.AddRange(["--segments", request.Segments.ToString(CultureInfo.InvariantCulture)]);
        else if (request.Kind == ModelPrimitives.Spider)
            args.AddRange(["--legs", request.Legs.ToString(CultureInfo.InvariantCulture)]);
        else if (request.Kind == ModelPrimitives.Chair)
        {
            if (request.Armrests)
                args.Add("--armrests");
            if (request.Passive)
                args.Add("--passive");
        }
        else if (request.Kind == ModelPrimitives.Cabinet)
        {
            args.AddRange(["--doors", request.Doors.ToString(CultureInfo.InvariantCulture)]);
            if (request.Passive)
                args.Add("--passive");
        }

        var (preview, err) = await RunPreviewToolAsync(args, ct);
        if (preview is not null)
            NamePreset(preview, request);
        return (preview, err);
    }

    private static void NamePreset(ModelGeneratePreviewDto preview, ModelPreviewPresetRequest request)
    {
        preview.SuggestedId = request.Kind switch
        {
            ModelPrimitives.Humanoid => "humanoid",
            ModelPrimitives.Worm => $"worm{request.Segments}",
            ModelPrimitives.Spider => $"spider{request.Legs}",
            ModelPrimitives.Chair => request.Armrests ? "armchair" : "wood_chair",
            ModelPrimitives.Cabinet => $"cabinet_{request.Doors}d",
            _ => request.Kind,
        };
        preview.Title = preview.SuggestedId;
        preview.Summary = $"{preview.Bodies} bodies, {preview.Joints} joints, {preview.Actuators} motors";
    }

    private async Task<(ModelGeneratePreviewDto? Preview, string? Problem)> CompileMjcfPreviewAsync(
        string mjcf, string kind, string category, CancellationToken ct)
    {
        var safeKind = ModelPrimitives.SaveContractKinds.Contains(kind) ? kind : "free";
        var safeCat = ModelPrimitives.Categories.Contains(category) ? category : "auto";
        if (!IsLocal)
            return await tools.PreviewMjcfAsync(mjcf, safeKind, safeCat, ct);

        var tmpDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "unite-primitive-preview", Guid.NewGuid().ToString("N")[..12])).FullName;
        var xmlPath = Path.Combine(tmpDir, "draft.xml");
        try
        {
            await File.WriteAllTextAsync(xmlPath, mjcf, Encoding.UTF8, ct);
            return await RunPreviewToolAsync(
                ["unite_primitive.py", "--preview-mjcf", xmlPath, "--contract-kind", safeKind, "--category", safeCat, "--json"],
                ct);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    private async Task<(ModelGeneratePreviewDto? Preview, string? Problem)> RunPreviewToolAsync(
        IReadOnlyList<string> toolArgs, CancellationToken ct)
    {
        var repoRoot = local.RepoRoot!;
        var toolsDir = UnitePaths.ToolsDir(repoRoot);
        try
        {
            var run = await UniteToolRunner.RunJsonLineAsync(repoRoot, toolsDir, toolArgs, ToolPackages, ct);
            if (!run.Started)
                return (null, "Could not start the MuJoCo preview process.");
            if (run.TimedOut)
                return (null, "MuJoCo preview timed out after 45 s.");
            if (run.JsonLine is not null)
            {
                var dto = JsonSerializer.Deserialize<ModelGeneratePreviewDto>(run.JsonLine, SnakeCase);
                if (dto is { Ok: true })
                    return (dto, null);
                return (null, dto?.Error ?? "MuJoCo preview check failed.");
            }
            return (null, $"MuJoCo preview failed (exit {run.ExitCode}): {TextFormat.Truncate(string.IsNullOrEmpty(run.Stderr) ? run.Stdout : run.Stderr, 400)}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "MuJoCo primitive preview failed");
            return (null, $"Could not compile preview: {ex.Message}");
        }
    }

    internal static (string Exe, List<string> PrefixArgs) ResolvePython(string repoRoot, string toolsDir) =>
        UniteToolRunner.ResolvePython(repoRoot, toolsDir, ToolPackages);

    public sealed record ParsedDraft(string Id, string Title, string Kind, string Category, string Summary, string Mjcf);

    public static (ParsedDraft? Draft, string? Error) ParseAiResponse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return (null, "AI returned an empty response.");

        var text = raw.Trim();
        var fence = MarkdownFence().Match(text);
        if (fence.Success)
            text = fence.Groups[1].Value.Trim();

        var firstBrace = text.IndexOf('{');
        var lastBrace = text.LastIndexOf('}');
        if (firstBrace < 0 || lastBrace <= firstBrace)
        {
            // Fallback: if the model emitted raw <mujoco>...</mujoco> XML directly, accept it cleanly.
            var xmlStart = text.IndexOf("<mujoco", StringComparison.OrdinalIgnoreCase);
            var xmlEnd = text.LastIndexOf("</mujoco>", StringComparison.OrdinalIgnoreCase);
            if (xmlStart >= 0 && xmlEnd > xmlStart)
            {
                var rawMjcf = text[xmlStart..(xmlEnd + "</mujoco>".Length)].Trim();
                return (new ParsedDraft("", "", "free", "auto", "", rawMjcf), null);
            }
            return (null, "AI response did not contain a JSON object or <mujoco> XML block.");
        }

        var json = text[firstBrace..(lastBrace + 1)];
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (null, "AI response root must be a JSON object.");

            var mjcf = root.TryGetProperty("mjcf", out var mEl) && mEl.ValueKind == JsonValueKind.String
                ? mEl.GetString()?.Trim() ?? ""
                : "";
            if (string.IsNullOrWhiteSpace(mjcf) || !mjcf.Contains("<mujoco", StringComparison.OrdinalIgnoreCase))
                return (null, "JSON response is missing a valid 'mjcf' XML string containing <mujoco>.");

            var id = root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                ? idEl.GetString() ?? ""
                : "";
            var title = root.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String
                ? tEl.GetString() ?? ""
                : "";
            var kind = root.TryGetProperty("kind", out var kEl) && kEl.ValueKind == JsonValueKind.String
                ? (kEl.GetString() ?? "free").Trim().ToLowerInvariant()
                : "free";
            if (!ModelPrimitives.SaveContractKinds.Contains(kind))
                kind = "free";
            var category = root.TryGetProperty("category", out var cEl) && cEl.ValueKind == JsonValueKind.String
                ? (cEl.GetString() ?? "auto").Trim().ToLowerInvariant()
                : "auto";
            if (!ModelPrimitives.Categories.Contains(category))
                category = "auto";
            var summary = root.TryGetProperty("summary", out var sEl) && sEl.ValueKind == JsonValueKind.String
                ? sEl.GetString() ?? ""
                : "";

            return (new ParsedDraft(id, title, kind, category, summary, mjcf), null);
        }
        catch (JsonException ex)
        {
            return (null, $"Could not parse AI JSON response: {ex.Message}");
        }
    }

    public static string SanitizeId(string? raw, string? fallbackPrompt = null)
    {
        var source = string.IsNullOrWhiteSpace(raw) ? fallbackPrompt ?? "custom_model" : raw;
        var lower = source.Trim().ToLowerInvariant();
        var sb = new StringBuilder(lower.Length);
        var prevUnderscore = false;
        foreach (var ch in lower)
        {
            if (char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch))
            {
                sb.Append(ch);
                prevUnderscore = false;
            }
            else if (!prevUnderscore && sb.Length > 0)
            {
                sb.Append('_');
                prevUnderscore = true;
            }
        }
        var cleaned = sb.ToString().Trim('_');
        while (cleaned.Length > 0 && !char.IsAsciiLetterLower(cleaned[0]))
            cleaned = cleaned[1..];
        if (cleaned.Length < 2)
            cleaned = "custom_model";
        if (cleaned.Length > 32)
            cleaned = cleaned[..32].TrimEnd('_');
        return cleaned.Length >= 2 ? cleaned : "custom_model";
    }

    public static string BuildUserPrompt(ModelGenerateRequest request)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine(inv, $"Requested non-skinned model: {request.Prompt.Trim()}");
        if (!string.IsNullOrWhiteSpace(request.Id))
            sb.AppendLine(inv, $"Preferred model id: {request.Id.Trim()}");
        if (request.Category != "auto")
            sb.AppendLine(inv, $"Category: {request.Category}");
        if (request.Kind != "auto")
            sb.AppendLine(inv, $"Target UNITE archetype kind: {request.Kind}");
        if (request.Actuated is true)
            sb.AppendLine("Motion requirement: include motorized 1-DoF hinge/slide joints (e.g. articulated legs, hinges, slides) and matching <actuator><position .../> entries for every joint so it can move around and train behaviors.");
        else if (request.Actuated is false)
            sb.AppendLine("Motion requirement: rigid object only — 0 internal joints and no <actuator> block.");
        else
            sb.AppendLine("Motion requirement: give creatures and household items/furniture motorized 1-DoF hinge/slide joints (such as articulated legs with hip/knee hinges, or hinged/sliding moving parts) paired with matching <actuator><position .../> entries so they can move around and train behaviors. Only omit joints if the prompt explicitly asks for a static/rigid prop with 0 joints.");

        if (!string.IsNullOrWhiteSpace(request.PreviousMjcf))
        {
            sb.AppendLine();
            sb.AppendLine("Current MJCF XML to refine:");
            sb.AppendLine(request.PreviousMjcf.Trim());
        }
        if (!string.IsNullOrWhiteSpace(request.Feedback))
        {
            sb.AppendLine();
            sb.AppendLine(inv, $"Owner refinement instructions to apply now: {request.Feedback.Trim()}");
        }

        sb.AppendLine();
        sb.AppendLine("Return ONLY the single JSON object with keys: id, title, kind, category, summary, mjcf.");
        return sb.ToString();
    }

    /// <summary>Returns an error message when an AI-generated model is missing required joints or actuators, else null.</summary>
    public static string? ValidateGeneratedMotion(ModelGenerateRequest request, ModelGeneratePreviewDto preview)
    {
        if (request.Actuated is false)
            return null;

        var mustBeJointed = request.Actuated is true || !IsExplicitlyRigidPrompt(request.Prompt, request.Feedback);
        if (mustBeJointed && (preview.Joints == 0 || preview.Actuators == 0))
        {
            return "Model has 0 internal joints or 0 actuators, so it cannot move around or train behaviors. " +
                   "Add motorized 1-DoF hinge/slide joints (for household items/furniture, give legs hip-pitch and knee-pitch hinges on axis=\"0 1 0\", " +
                   "or articulate doors, drawers, arms, lids, or feet) and pair every joint with a matching <position> actuator.";
        }

        if (preview.Joints > 0 && preview.Actuators < preview.Joints)
        {
            return $"Model has {preview.Joints} internal joints but only {preview.Actuators} actuators. " +
                   "Pair EVERY internal joint with a matching <position> actuator in <actuator> so all joints can move.";
        }

        if (RequiresSteeringJoints(preview) && IsPitchOnlyMjcf(preview.Mjcf))
        {
            return "Legged creature has pitch-only (axis=\"0 1 0\") leg joints and cannot steer or turn sharply around curves. " +
                   "Add hip abduction/roll (axis=\"1 0 0\", range \"-0.6 0.6\", e.g. fl_hip/fr_hip/rl_hip/rr_hip on quadrupeds) " +
                   "and/or hip yaw (axis=\"0 0 1\", range \"-0.45 0.45\" on bipeds/striders) steering joints with matching <position> actuators.";
        }

        return null;
    }

    /// <summary>True for legged creatures (non-worm, non-wheeled) that need roll/yaw steering axes in addition to forward pitch.</summary>
    public static bool RequiresSteeringJoints(ModelGeneratePreviewDto preview)
    {
        var kind = preview.Kind?.Trim().ToLowerInvariant() ?? "";
        var category = preview.Category?.Trim().ToLowerInvariant() ?? "";
        if (kind is "worm" or "wheeled")
            return false;
        return kind is "quadruped" or "arachnid" || category == "creature";
    }

    /// <summary>True when an MJCF defines 4+ named internal joints and every explicit axis is pure pitch (0, ±1, 0).</summary>
    public static bool IsPitchOnlyMjcf(string? mjcf)
    {
        if (string.IsNullOrWhiteSpace(mjcf))
            return false;
        var namedWithAxis = 0;
        var hasSteeringAxis = false;
        foreach (Match m in NamedJointAxis().Matches(mjcf))
        {
            var parts = m.Groups[1].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3)
                continue;
            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var ax)
                || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var ay)
                || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var az))
                continue;
            namedWithAxis++;
            if (Math.Abs(ax) > 0.25 || Math.Abs(az) > 0.25)
                hasSteeringAxis = true;
            else if (Math.Abs(ay) < 0.25)
                hasSteeringAxis = true;
        }
        return namedWithAxis >= 4 && !hasSteeringAxis;
    }

    /// <summary>Non-blocking morphology sanity warnings shown beside the 3D preview before saving.</summary>
    public static List<string> AnalyzeMorphologyWarnings(ModelGenerateRequest? request, ModelGeneratePreviewDto preview)
    {
        var warnings = new List<string>();
        if (request?.Actuated is not false)
        {
            var kind = preview.Kind?.Trim().ToLowerInvariant() ?? "";
            if (kind == ModelPrimitives.Worm)
            {
                var minMotors = Math.Max(4, Math.Max(0, preview.Bodies - 1) * 2);
                if (preview.Actuators < minMotors)
                    warnings.Add($"Worm has only {preview.Actuators} actuator(s) across {preview.Bodies} bodies; {minMotors}+ (pitch + yaw per segment) usually crawls more reliably.");
            }
            else if (kind is "quadruped" or "arachnid" && preview.Actuators < 8)
            {
                warnings.Add($"{kind} has only {preview.Actuators} actuator(s); fewer than 8 motors often struggles to balance or walk.");
            }

            if (RequiresSteeringJoints(preview) && IsPitchOnlyMjcf(preview.Mjcf))
                warnings.Add("All leg joints are pitch-only (axis=\"0 1 0\"); add hip roll (axis=\"1 0 0\") or hip yaw (axis=\"0 0 1\") joints so it can steer and turn cleanly in all directions.");
        }

        if (preview.MassKg is > 0 and < 0.05)
            warnings.Add($"Total mass is very low ({preview.MassKg:0.####} kg); extreme softness or contact jitter can occur.");
        else if (preview.MassKg > 200)
            warnings.Add($"Total mass is very high ({preview.MassKg:0.#} kg); double-check actuator force limits.");

        if (preview.Geoms.Count == 0)
            warnings.Add("No primitive geoms were reported by the preview compiler.");

        return warnings;
    }

    private static void AppendWarnings(ModelGeneratePreviewDto preview, IEnumerable<string> extra)
    {
        var seen = preview.Warnings.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var warning in extra)
        {
            if (seen.Add(warning))
                preview.Warnings.Add(warning);
        }
    }

    /// <summary>True only when the user explicitly asked for a static/rigid 0-joint prop.</summary>
    public static bool IsExplicitlyRigidPrompt(string? prompt, string? feedback = null) =>
        ExplicitlyRigidPrompt().IsMatch($"{prompt} {feedback}");

    [GeneratedRegex(@"```(?:json)?\s*(\{[\s\S]*?\})\s*```", RegexOptions.IgnoreCase)]
    private static partial Regex MarkdownFence();

    [GeneratedRegex(@"\b(?:rigid\s+(?:object|prop|furniture|only|body)|static\s+(?:object|prop|furniture)|0\s+joints?|no\s+joints?|zero\s+joints?|without\s+joints?|no\s+motors?|no\s+actuators?|unmoving|immobile|non-?articulated|unarticulated)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitlyRigidPrompt();

    [GeneratedRegex(@"<joint\b(?=[^>]*\bname\s*=\s*""[^""]+"")[^>]*\baxis\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex NamedJointAxis();

    private const string SystemPrompt = """
        You are an expert MuJoCo 4.1.0 physics model designer for the UNITE framework.
        Your job is to create clean, visually recognizable, physically stable, non-skinned 3D creatures and objects
        built purely from MuJoCo geometric primitives (NO external meshes, NO <include>, NO file= attributes).

        Return ONLY a single valid JSON object (no markdown commentary outside JSON) with this exact schema:
        {
          "id": "short_lowercase_id",
          "title": "Human friendly name",
          "kind": "free" | "worm" | "arachnid" | "quadruped" | "wheeled",
          "category": "creature" | "object",
          "summary": "One concise sentence describing parts, dimensions, joints and motors.",
          "mjcf": "<mujoco model=\"...\">...</mujoco>"
        }

        STRICT MJCF RULES (validated by MuJoCo 4.1.0 + 1.5 s Earth-gravity stability rollout):
        1. Coordinate frame: Z-up, SI metres, kg, radians. Forward is +X, left is +Y, up is +Z.
        2. Include <compiler angle="radian" autolimits="true"/> and
           <option timestep="0.005" integrator="implicitfast" gravity="0 0 -9.81"/>.
        3. Inside <worldbody>, place ONLY ONE top-level root <body> (no floor geom, no lights, no cameras).
        4. The root <body> MUST have <freejoint name="root"/> as its first child and be positioned at a Z height
           so the lowest part rests cleanly near z = 0 without interpenetrating the floor.
        5. Allowed geom types ONLY: box, capsule, cylinder, sphere, ellipsoid.
           - box: size="hx hy hz" (half-extents!)
           - cylinder: size="radius half_length"
           - capsule: either size="radius half_length" OR fromto="x1 y1 z1 x2 y2 z2" size="radius"
           - sphere: size="radius"
           - ellipsoid: size="rx ry rz"
        6. Visual craft: compose recognizable silhouettes from well-proportioned multi-part primitives with tasteful,
           contrasting RGBA colours (wood tones, brushed metal, dark accents, eyes/stripes on creatures with
           contype="0" conaffinity="0" for decorative details so they never cause contact explosions).
        7. Physics stability:
           - Every <body> MUST have reasonable positive mass (via <inertial> with strictly positive mass and
             positive diaginertia, or geom density/mass). Avoid tiny masses (< 0.02 kg) paired with high kp.
           - Keep child geoms non-overlapping with parent/sibling colliding geoms at rest, or set contype="0" conaffinity="0"
             on purely decorative sub-parts.
           - Every internal <joint> MUST be type="hinge" or type="slide" with explicit name, axis, range, damping (>= 0.05),
             and armature (>= 0.002). Never use ball joints.
           - For motorized creatures, household items, furniture, and mechanisms, pair EVERY internal joint with a matching
             <position> actuator in <actuator> with sane kp, kv, ctrlrange matching the joint range, and finite forcerange.
           - Household items and furniture (chairs, armchairs, tables, stools, sofas, desks, lamps, cabinets, beds, appliances,
             props) MUST be given motorized joints by default so they can move around and train behaviors in UNITE:
             * Legged furniture (chairs, armchairs, tables, stools, sofas, desks, beds): split each leg into upper and lower
               child bodies with motorized hip-pitch and knee-pitch hinge joints (axis="0 1 0", damping >= 0.5) so it can walk,
               hop, and move around while resting cleanly on z = 0.
             * Items with doors, drawers, lids, or arms (cabinets, chests, lamps, appliances): add motorized hinge/slide joints
               (damping >= 0.5) on those moving parts, and add articulated legs/feet when helpful so the item can also locomote.
             * Only generate 0 internal joints and no <actuator> block when the user explicitly requests a rigid/static 0-joint prop.
        8. Omnidirectional walking & steering joint axes (CRITICAL):
           - Forward is +X, left is +Y, up is +Z.
           - Pitch hinges that swing legs forward/backward along +X MUST use axis="0 1 0" (pitch around +Y).
           - EVERY legged creature MUST ALSO include lateral/turning steering joints so it can turn left, turn right,
             and move in all directions (NEVER build a pitch-only legged creature where all joints are axis="0 1 0"):
             * Quadrupeds (fl, fr, rl, rr): <leg>_hip MUST be hip abduction/roll on axis="1 0 0" (range "-0.6 0.6"),
               followed by <leg>_thigh hip-pitch on axis="0 1 0" and <leg>_calf knee-pitch on axis="0 1 0" (12 DoF, like Go2).
             * Bipeds / humanoids / striders (ostrich, kangaroo, etc.): include hip yaw (axis="0 0 1", range "-0.45 0.45")
               and/or hip roll (axis="1 0 0", range "-0.45 0.45") on each leg alongside hip-pitch and knee-pitch (axis="0 1 0").
             * Arachnids / multi-legged: <leg>_coxa MUST use yaw (axis="0 0 1") with <leg>_femur and <leg>_tibia pitching.
           - Place hip/knee joints so legs have clean ground clearance and distinct upper/lower segments with rubber feet.
        9. Archetype joint naming (use when applicable):
           - kind="worm": seg1_pitch, seg1_yaw, ..., up to seg6_yaw (2-7 segments).
           - kind="arachnid": 8 legs named l1..l4 and r1..r4 with joints <leg>_coxa, <leg>_femur, <leg>_tibia.
           - kind="quadruped": fl_hip, fl_thigh, fl_calf, fr_hip, fr_thigh, fr_calf, rl_hip, rl_thigh, rl_calf, rr_hip, rr_thigh, rr_calf.
           - kind="free" (any other creature, 6-leg bug, rover, chair, cabinet, lamp, etc.): any clear unique snake_case joint names.
        """;
}
