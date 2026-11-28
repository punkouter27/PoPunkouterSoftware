namespace PoPunkouterSoftware.Client;

// Partial class — display-only mapping: raw domain strings to the labels, badge styles
// and CSS classes the markup renders. Nothing here reads or mutates page state, so a
// visual tweak never risks touching behaviour.
//
// (Named .Charts.cs until 2026-07, by which point it contained no chart code at all —
// every chart-data property in it had been orphaned by the compact-dashboard redesign.)
public partial class AzureDashboard
{
    private static StatusTone ActionabilityTone(string? tier) => tier switch
    {
        "Fix Now" => StatusTone.Bad,
        "Fix Soon" => StatusTone.Warn,
        "Remove Candidate" => StatusTone.Muted,
        _ => StatusTone.Info,
    };

    private static StatusTone ExplorerStatusTone(string status) => status switch
    {
        "active" or "healthy" => StatusTone.Good,
        "broken" => StatusTone.Bad,
        "unreachable" or "review" => StatusTone.Warn,
        _ => StatusTone.Info,
    };

    private static string RiskClass(string risk) => risk switch
    {
        var value when value.Contains("Security", StringComparison.OrdinalIgnoreCase) => "danger",
        var value when value.Contains("Unhealthy", StringComparison.OrdinalIgnoreCase) => "danger",
        var value when value.Contains("Waste", StringComparison.OrdinalIgnoreCase) => "warning",
        var value when value.Contains("Drift", StringComparison.OrdinalIgnoreCase) => "warning",
        _ => "muted",
    };
}
