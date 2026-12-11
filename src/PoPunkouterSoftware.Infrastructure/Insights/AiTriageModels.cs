using System.Text;
using System.Text.Json.Serialization;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Everything the narrator is allowed to know about the current scan. Built once per
/// generation so the model writes from the real numbers rather than from a bare list of
/// attention strings.
/// </summary>
public sealed record StatusFacts
{
    public string SubscriptionName { get; init; } = "Azure";
    public DateTime? GeneratedAt { get; init; }
    public bool IsStale { get; init; }

    public int TotalServices { get; init; }
    public int ActiveServices { get; init; }
    public int BrokenServices { get; init; }
    public int HealthPercent { get; init; }
    public int TotalResources { get; init; }

    public double Cost30Days { get; init; }
    public double ProjectedMonthCost { get; init; }
    public double? BudgetUsd { get; init; }

    public int SecurityFindings { get; init; }
    public int CleanupCandidates { get; init; }
    public double AvgResponseTimeMs { get; init; }

    public IReadOnlyList<string> BrokenServiceNames { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AttentionItems { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RecentChanges { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> TopCostDrivers { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> SlowestEndpoints { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Minimal facts for callers that only have the attention-item list (the ad-hoc
    /// <c>POST /api/diag/ai</c> path). The narrative is thinner, but the code path is the same.
    /// </summary>
    public static StatusFacts FromAttentionItems(IReadOnlyList<string>? attentionItems) =>
        new() { AttentionItems = attentionItems ?? Array.Empty<string>() };

    /// <summary>The user-message body: a compact labelled block, not JSON — cheaper in tokens and easier for a small model to follow.</summary>
    public string ToPrompt()
    {
        var sb = new StringBuilder();
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        sb.AppendLine(inv, $"Subscription: {SubscriptionName}");
        if (GeneratedAt is { } at)
            sb.AppendLine(inv, $"Scan time (UTC): {at:yyyy-MM-dd HH:mm}");
        sb.AppendLine(inv, $"Data is stale: {(IsStale ? "yes" : "no")}");

        if (TotalServices > 0)
        {
            sb.AppendLine(inv, $"Apps: {TotalServices} total, {ActiveServices} healthy, {BrokenServices} unavailable ({HealthPercent}% healthy)");
            if (BrokenServiceNames.Count > 0)
                sb.AppendLine(inv, $"Unavailable apps: {string.Join(", ", BrokenServiceNames)}");
        }

        sb.AppendLine(inv, $"Azure resources: {TotalResources}");
        if (Cost30Days > 0)
        {
            sb.Append(inv, $"Cost: ${Cost30Days:F2} over 30 days, projected ${ProjectedMonthCost:F2} for the month");
            if (BudgetUsd is > 0)
                sb.Append(inv, $", budget ${BudgetUsd:F2}");
            sb.AppendLine();
        }
        if (TopCostDrivers.Count > 0)
            sb.AppendLine(inv, $"Top cost drivers: {string.Join("; ", TopCostDrivers)}");

        sb.AppendLine(inv, $"Security findings: {SecurityFindings}");
        sb.AppendLine(inv, $"Cleanup candidates: {CleanupCandidates}");
        if (AvgResponseTimeMs > 0)
            sb.AppendLine(inv, $"Average response time: {AvgResponseTimeMs:F0} ms");
        if (SlowestEndpoints.Count > 0)
            sb.AppendLine(inv, $"Slowest endpoints: {string.Join("; ", SlowestEndpoints)}");
        if (RecentChanges.Count > 0)
            sb.AppendLine(inv, $"Changed since the previous scan: {string.Join("; ", RecentChanges)}");
        if (AttentionItems.Count > 0)
            sb.AppendLine(inv, $"Attention items: {string.Join("; ", AttentionItems)}");

        return sb.ToString();
    }

    /// <summary>
    /// The values that make a regeneration worthwhile. Deliberately excludes the scan
    /// timestamp and the raw cost cents so the cache hits when facts are unchanged.
    /// </summary>
    public IReadOnlyList<string> ToHashInputs()
    {
        var inputs = new List<string>
        {
            "narrator:2",
            $"health:{HealthPercent}",
            $"broken:{BrokenServices}",
            $"total:{TotalServices}",
            $"resources:{TotalResources}",
            $"security:{SecurityFindings}",
            $"cleanup:{CleanupCandidates}",
            $"cost:{Math.Round(Cost30Days)}",
            $"stale:{IsStale}",
        };
        inputs.AddRange(BrokenServiceNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).Select(n => $"down:{n}"));
        inputs.AddRange(AttentionItems);
        inputs.AddRange(RecentChanges);
        return inputs;
    }
}

public sealed record AiTriageRequest(
    [property: JsonPropertyName("attentionItems")] IReadOnlyList<string>? AttentionItems);

public sealed record AiTriageResult(
    [property: JsonPropertyName("available")] bool Available,
    [property: JsonPropertyName("summary")] string? Summary,
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("reason")] string? Reason);
