using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Pure, no-I/O parser and static safety gate for LLM-generated UNITE reward plug-ins.
/// Runs on every host (including Azure, where Python is absent); on the PC and on training
/// VMs <c>docs/unite/tools/validate_skill_plugin.py</c> additionally enforces Python AST rules
/// and runs a live MuJoCo smoke check.
/// </summary>
public static partial class SkillPluginValidator
{
    public const int MaxCodeBytes = 16384;
    private static readonly HashSet<string> AllowedKinds = ["humanoid", "quadruped", "arachnid", "worm", "free"];
    private static readonly HashSet<string> AllowedImports = ["numpy", "math", "mujoco", "torch", "__future__"];
    private static readonly string[] ForbiddenCalls =
    [
        "__import__", "breakpoint", "bytearray", "compile", "delattr", "dir",
        "eval", "exec", "getattr", "globals", "input", "locals", "memoryview",
        "open", "setattr", "super", "vars",
    ];

    /// <summary>Parses the LLM's JSON response and validates both metadata and Python safety.</summary>
    public static (UniteGeneratedSkillRecord? Skill, string? Error) ParseAndValidate(
        string rawCompletion,
        string skillId,
        string fallbackLabel,
        string? creatureKind,
        string prompt,
        string model,
        DateTimeOffset now)
    {
        if (!BehaviourIds.IsValid(skillId))
            return (null, $"Invalid skill id '{skillId}'.");

        var jsonText = StripFences(rawCompletion);
        if (string.IsNullOrWhiteSpace(jsonText))
            return (null, "The AI returned an empty response.");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonText);
        }
        catch (JsonException ex)
        {
            return (null, $"The AI response was not valid JSON: {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (null, "The AI response must be a JSON object.");

            var label = GetString(root, "label");
            if (string.IsNullOrWhiteSpace(label))
                label = fallbackLabel.Trim();
            if (label.Length > 120)
                label = label[..120].Trim();

            var baseSkill = GetString(root, "base") ?? BehaviourSkills.Stand;
            if (!BehaviourSkills.StandingBases.Contains(baseSkill, StringComparer.Ordinal))
                return (null, $"Base skill '{baseSkill}' is not allowed (use one of: {string.Join(", ", BehaviourSkills.StandingBases)}).");

            var bodyTypes = GetStringList(root, "body_types")
                .Select(b => b.Trim().ToLowerInvariant())
                .Where(b => AllowedKinds.Contains(b))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (!string.IsNullOrWhiteSpace(creatureKind) && AllowedKinds.Contains(creatureKind) && !bodyTypes.Contains(creatureKind, StringComparer.Ordinal))
                bodyTypes.Insert(0, creatureKind);
            if (bodyTypes.Count == 0)
                bodyTypes.Add("humanoid");

            var words = GetStringList(root, "words")
                .Select(w => w.Trim().ToLowerInvariant())
                .Where(w => w.Length is >= 2 and <= 40)
                .Distinct(StringComparer.Ordinal)
                .Take(10)
                .ToList();
            if (words.Count == 0)
                words.Add(skillId.Replace('_', ' '));

            var (command, cmdError) = ParseCommand(root);
            if (cmdError is not null)
                return (null, cmdError);

            var rawCode = GetString(root, "code") ?? "";
            var code = NormalizeCode(rawCode);
            if (ValidateCode(code) is { } codeError)
                return (null, codeError);

            var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code))).ToLowerInvariant();
            return (new UniteGeneratedSkillRecord
            {
                SkillId = skillId,
                Label = label,
                Base = baseSkill,
                BodyTypes = bodyTypes,
                Words = words,
                Command = command,
                Code = code,
                CodeSha256 = sha,
                Prompt = prompt,
                Model = model,
                SmokeVerified = false,
                SmokeTerms = [],
                UpdatedAt = now,
            }, null);
        }
    }

    /// <summary>Static safety checks on generated Python reward code; returns an error message or null when clean.</summary>
    public static string? ValidateCode(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return "Generated skill is missing Python code.";
        if (Encoding.UTF8.GetByteCount(code) > MaxCodeBytes)
            return $"Generated reward code exceeds {MaxCodeBytes} bytes.";
        if (!RewardDefPattern().IsMatch(code))
            return "Generated reward code must define a top-level 'def reward(env):' function.";

        foreach (Match m in ImportLinePattern().Matches(code))
        {
            var targets = m.Groups["mods"].Value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var t in targets)
            {
                var mod = t.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].Split('.')[0];
                if (!AllowedImports.Contains(mod))
                    return $"Import '{mod}' is not allowed in a reward plug-in (only numpy, math, mujoco and torch).";
            }
        }

        foreach (Match m in FromImportLinePattern().Matches(code))
        {
            var mod = m.Groups["mod"].Value.Split('.')[0];
            if (!AllowedImports.Contains(mod))
                return $"Import from '{mod}' is not allowed in a reward plug-in (only numpy, math, mujoco and torch).";
        }

        if (DunderAttrPattern().IsMatch(code))
            return "Dunder attribute access (.__*) is not allowed in a reward plug-in.";

        foreach (var forbidden in ForbiddenCalls)
        {
            if (Regex.IsMatch(code, $@"\b{Regex.Escape(forbidden)}\s*\(", RegexOptions.CultureInvariant))
                return $"Call to '{forbidden}()' is not allowed in a reward plug-in.";
        }

        if (GlobalKeywordPattern().IsMatch(code))
            return "Mutable module globals are not allowed in a reward plug-in.";

        return null;
    }

    internal static string StripFences(string text)
    {
        var s = text.Trim();
        if (s.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNl = s.IndexOf('\n');
            if (firstNl >= 0)
                s = s[(firstNl + 1)..];
            if (s.EndsWith("```", StringComparison.Ordinal))
                s = s[..^3];
            s = s.Trim();
        }
        var open = s.IndexOf('{');
        var close = s.LastIndexOf('}');
        return open >= 0 && close > open ? s[open..(close + 1)] : s;
    }

    private static string NormalizeCode(string code)
    {
        var s = code.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();
        if (s.StartsWith("```", StringComparison.Ordinal))
        {
            var nl = s.IndexOf('\n');
            if (nl >= 0)
                s = s[(nl + 1)..];
            if (s.EndsWith("```", StringComparison.Ordinal))
                s = s[..^3];
            s = s.Trim();
        }
        return s.Length == 0 ? "" : s + "\n";
    }

    private static (UniteSkillCommandDto? Command, string? Error) ParseCommand(JsonElement root)
    {
        if (!root.TryGetProperty("command", out var cmdEl) || cmdEl.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return (null, null);
        if (cmdEl.ValueKind != JsonValueKind.Object)
            return (null, "'command' must be a JSON object or null.");

        var (vx, e1) = ParseRange(cmdEl, "vx");
        if (e1 is not null) return (null, e1);
        var (vy, e2) = ParseRange(cmdEl, "vy");
        if (e2 is not null) return (null, e2);
        var (wz, e3) = ParseRange(cmdEl, "wz");
        if (e3 is not null) return (null, e3);

        double? stillProb = null;
        if (cmdEl.TryGetProperty("still_prob", out var spEl) && spEl.ValueKind != JsonValueKind.Null)
        {
            if (spEl.ValueKind != JsonValueKind.Number || !spEl.TryGetDouble(out var sp) || !double.IsFinite(sp) || sp is < 0 or > 1)
                return (null, "'command.still_prob' must be a number between 0 and 1.");
            stillProb = sp;
        }

        if (vx is null && vy is null && wz is null && stillProb is null)
            return (null, null);

        return (new UniteSkillCommandDto { Vx = vx, Vy = vy, Wz = wz, StillProb = stillProb }, null);
    }

    private static (double[]? Range, string? Error) ParseRange(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return (null, null);
        if (el.ValueKind != JsonValueKind.Array || el.GetArrayLength() != 2)
            return (null, $"'command.{name}' must be a [min, max] pair.");
        var loEl = el[0];
        var hiEl = el[1];
        if (loEl.ValueKind != JsonValueKind.Number || hiEl.ValueKind != JsonValueKind.Number
            || !loEl.TryGetDouble(out var lo) || !hiEl.TryGetDouble(out var hi)
            || !double.IsFinite(lo) || !double.IsFinite(hi)
            || lo > hi || lo < -5 || hi > 5)
        {
            return (null, $"'command.{name}' must contain finite numbers in [-5, 5] with min <= max.");
        }
        return ([lo, hi], null);
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static List<string> GetStringList(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                list.Add(s);
        }
        return list;
    }

    /// <summary>True when the plug-in defines a vectorized <c>reward_torch(state)</c> hook for MuJoCo Warp GPU training.</summary>
    public static bool SupportsGpu(string? code) =>
        !string.IsNullOrWhiteSpace(code) && RewardTorchDefPattern().IsMatch(code);

    [GeneratedRegex(@"^def\s+reward\s*\(\s*[a-zA-Z_][a-zA-Z0-9_]*", RegexOptions.Multiline)]
    private static partial Regex RewardDefPattern();

    [GeneratedRegex(@"^def\s+reward_torch\s*\(\s*[a-zA-Z_][a-zA-Z0-9_]*", RegexOptions.Multiline)]
    private static partial Regex RewardTorchDefPattern();

    [GeneratedRegex(@"^\s*import\s+(?<mods>[^\n#]+)", RegexOptions.Multiline)]
    private static partial Regex ImportLinePattern();

    [GeneratedRegex(@"^\s*from\s+(?<mod>[a-zA-Z0-9_\.]+)\s+import\s+", RegexOptions.Multiline)]
    private static partial Regex FromImportLinePattern();

    [GeneratedRegex(@"\.__[a-zA-Z0-9_]+")]
    private static partial Regex DunderAttrPattern();

    [GeneratedRegex(@"^\s*(global|nonlocal)\s+", RegexOptions.Multiline)]
    private static partial Regex GlobalKeywordPattern();
}
