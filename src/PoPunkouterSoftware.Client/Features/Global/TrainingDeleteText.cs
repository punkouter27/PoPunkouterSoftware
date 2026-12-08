using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>One sentence for what Delete behaviour / Delete model / Delete ALL removed, and what it had to leave.</summary>
public static class TrainingDeleteText
{
    public static string Describe(TrainingDeleteResultDto? result, string lead)
    {
        if (result is null)
            return lead + ".";

        var parts = new List<string>();
        if (result.Behaviours.Count > 0 && !lead.Contains(result.Behaviours[0], StringComparison.Ordinal))
            parts.Add(Count(result.Behaviours.Count, "behaviour"));
        if (result.Runs > 0)
            parts.Add(Count(result.Runs, "training run"));
        if (result.Models.Count > 0)
            parts.Add(Count(result.Models.Count, "model") + $" ({string.Join(", ", result.Models)})");
        if (result.Brains.Count > 0)
            parts.Add(Count(result.Brains.Count, "published brain"));

        var text = parts.Count == 0 ? lead + "." : $"{lead}: {string.Join(", ", parts)}.";
        if (result.Notes.Count > 0)
            text += " Left in place: " + string.Join(" ", result.Notes);
        return text;
    }

    private static string Count(int n, string noun) => $"{n} {noun}{(n == 1 ? "" : "s")}";
}
