using System.Text.Json;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>One page route from tests/routes.json, with the selector that means it has rendered.</summary>
internal sealed record RouteEntry(string Path, string Group, string Ready);

/// <summary>
/// tests/routes.json: the one route list the axe gates, scripts/screenshots.ps1 -AllRoutes and scripts/audit-ui.ps1
/// all read, so a new page is covered everywhere by adding one line (the Unit tier checks every @page is listed).
/// </summary>
internal static class RouteTable
{
    private static readonly Lazy<IReadOnlyList<RouteEntry>> All = new(() =>
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "routes.json")));
        return [.. doc.RootElement.GetProperty("routes").EnumerateArray().Select(r => new RouteEntry(
            r.GetProperty("path").GetString()!, r.GetProperty("group").GetString()!, r.GetProperty("ready").GetString()!))];
    });

    public static IEnumerable<RouteEntry> InGroup(string group) => All.Value.Where(r => r.Group == group);
}
