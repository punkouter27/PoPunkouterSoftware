using System.Globalization;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>
/// Translates internal RL / infrastructure jargon into plain English by default,
/// while preserving full technical identifiers (SHAs, raw iterations, bucket/backend names)
/// when the user enables the "Technical details" toggle.
/// </summary>
public static class UnitePlainText
{
    public static string FormatElapsed(double seconds)
    {
        if (seconds < 60)
            return $"{Math.Max(0, (int)Math.Round(seconds))}s";
        var totalMins = (int)Math.Floor(seconds / 60.0);
        if (totalMins < 60)
            return $"{totalMins}m";
        var hours = totalMins / 60;
        var mins = totalMins % 60;
        return mins > 0 ? $"{hours}h {mins}m" : $"{hours}h";
    }

    /// <summary>Precise wall-clock training duration for comparing finished runs (e.g. "49.8s", "2m 14s", "1h 08m").</summary>
    public static string FormatTrainingTime(double seconds)
    {
        var clamped = Math.Max(0, seconds);
        if (clamped < 60)
            return string.Create(CultureInfo.InvariantCulture, $"{clamped:0.0}s");
        var totalSecs = (int)Math.Round(clamped);
        if (totalSecs < 3600)
        {
            var m = totalSecs / 60;
            var s = totalSecs % 60;
            return s > 0 ? $"{m}m {s}s" : $"{m}m";
        }
        var h = totalSecs / 3600;
        var remM = (totalSecs % 3600) / 60;
        return remM > 0 ? $"{h}h {remM}m" : $"{h}h";
    }

    public static string LocationLabel(string? raw, bool showTechnical)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        var text = raw.Trim();
        if (showTechnical)
            return text;

        if (text.Contains("stpobrains", StringComparison.OrdinalIgnoreCase))
            return text.Contains("not deployed", StringComparison.OrdinalIgnoreCase) ? "Cloud store (not deployed)" : "Cloud store";
        if (text.Contains("warp", StringComparison.OrdinalIgnoreCase))
            return "GPU";
        if (text.Equals("PC repo (not deployed)", StringComparison.OrdinalIgnoreCase))
            return "Local repo";
        if (text.Equals("Repo catalog", StringComparison.OrdinalIgnoreCase))
            return "Built-in model";
        if (text.Equals("Azure blob store", StringComparison.OrdinalIgnoreCase))
            return "Cloud model";
        if (text.Contains("Google Cloud GPU", StringComparison.OrdinalIgnoreCase))
            return "Cloud GPU";
        if (text.Contains("Google Colab", StringComparison.OrdinalIgnoreCase))
            return "Colab GPU";
        return text;
    }

    public static string CompactModelSummary(string? details, bool hideSharedContract, bool showTechnical)
    {
        if (string.IsNullOrWhiteSpace(details))
            return "";
        var parts = details.Split(" · ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var kept = new List<string>(parts.Length);
        foreach (var raw in parts)
        {
            if (hideSharedContract && string.Equals(raw, "UNITE v4", StringComparison.OrdinalIgnoreCase) && !showTechnical)
                continue;
            if (!showTechnical && string.Equals(raw, "physics shapes", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!showTechnical && string.Equals(raw, "3D skinned mesh", StringComparison.OrdinalIgnoreCase))
            {
                kept.Add("Skinned mesh");
                continue;
            }
            if (!showTechnical && raw.StartsWith("skin Lv ", StringComparison.OrdinalIgnoreCase))
            {
                kept.Add("Mesh " + raw["skin ".Length..]);
                continue;
            }
            kept.Add(raw);
        }
        return string.Join(" · ", kept);
    }

    public static string BehaviourSubtitle(UniteInventoryItemDto item, bool showTechnical)
    {
        if (showTechnical)
        {
            var raw = UniteHomeTree.ItemLine(item, isNestedRun: false, includeWhere: true);
            return string.IsNullOrWhiteSpace(raw) ? (item.Skill ?? "") : raw;
        }

        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(item.Skill))
            parts.Add(BehaviourInheritance.FormatSkillLabel(item.Skill));
        if (item.DeployedTo.Count > 0)
            parts.Add($"Deployed to {string.Join(", ", item.DeployedTo)}");
        else if (UniteHomeTree.HasPublished(item))
            parts.Add("Ready to export");
        return string.Join(" · ", parts);
    }

    public static string CompactPassSummary(UniteInventoryItemDto item)
    {
        if (item.Corners.Count == 0)
            return "Not evaluated";
        var (mandatory, optional) = UniteCorners.Split(item.ModelId, item.Corners, item.Skill);
        var reqPass = mandatory.Count(kv => kv.Value);
        var reqTotal = mandatory.Count;
        var mark = reqPass == reqTotal && reqTotal > 0 ? " ✓" : "";
        if (optional.Count == 0)
            return string.Create(CultureInfo.InvariantCulture, $"{reqPass}/{reqTotal}{mark}");
        var optPass = optional.Count(kv => kv.Value);
        return string.Create(CultureInfo.InvariantCulture, $"{reqPass}/{reqTotal}{mark} (+{optPass}/{optional.Count} opt)");
    }
}
