namespace PoPunkouterSoftware.Client;

// Display-only mapping from domain strings to tones and CSS classes. Reads no page state.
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
