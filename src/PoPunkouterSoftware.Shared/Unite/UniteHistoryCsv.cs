using System.Globalization;
using System.Text;

namespace PoPunkouterSoftware.Shared;

/// <summary>History's "Download CSV": the rows the grid shows, one per action, in a form a spreadsheet opens as is.</summary>
public static class UniteHistoryCsv
{
    public static readonly string[] Header =
    [
        "When (UTC)", "Ended (UTC)", "Type", "Action", "Behaviour", "Behaviour id", "Model", "Skill", "Where", "Outcome",
        "Run", "Env steps", "Hours", "Cloud cost (USD, est.)", "Archived", "Details",
    ];

    public static string Build(IEnumerable<UniteHistoryEntryDto> entries)
    {
        var sb = new StringBuilder();
        Line(sb, Header);
        foreach (var e in entries)
        {
            Line(sb,
            [
                Stamp(e.At), e.EndedAt is { } end ? Stamp(end) : "", HistoryKinds.Label(e.Kind), e.Action, e.BehaviourTitle ?? "",
                e.BehaviourId ?? "", e.Creature ?? "", e.Skill ?? "", e.Target ?? "", HistoryOutcomes.Label(e.Outcome), e.RunId ?? "",
                e.EnvSteps?.ToString(CultureInfo.InvariantCulture) ?? "", e.Hours?.ToString("0.###", CultureInfo.InvariantCulture) ?? "",
                e.CostUsd?.ToString("0.00", CultureInfo.InvariantCulture) ?? "", e.Archived ? "yes" : "", string.Join(" | ", e.Details),
            ]);
        }

        return sb.ToString();
    }

    private static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static void Line(StringBuilder sb, IReadOnlyList<string> cells)
    {
        for (var i = 0; i < cells.Count; i++)
        {
            if (i > 0)
                sb.Append(',');
            sb.Append(Cell(cells[i]));
        }

        sb.Append("\r\n");
    }

    /// <summary>
    /// RFC 4180 quoting, and a leading apostrophe on text a spreadsheet would run as a formula (<c>= + - @</c>, tab, CR): a
    /// prompt or a note is free text, and a CSV that runs it on open is an injection.
    /// </summary>
    public static string Cell(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r'
            && !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            value = "'" + value;
        return value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"" : value;
    }
}
