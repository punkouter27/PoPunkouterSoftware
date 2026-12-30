namespace PoPunkouterSoftware.Shared;

/// <summary>Index of generated HTML evaluation run reports under <c>App_Data/global/reports/runs/</c>.</summary>
public sealed class UniteRunReportListDto
{
    public List<UniteRunReportItemDto> Reports { get; set; } = [];
}

/// <summary>One generated run report entry from <c>run_report.py</c>.</summary>
public sealed class UniteRunReportItemDto
{
    public string Slug { get; set; } = "";
    public string Title { get; set; } = "";
    public string Brain { get; set; } = "";
    public string App { get; set; } = "";
    public string Creature { get; set; } = "";
    public string Skill { get; set; } = "";
    public string Date { get; set; } = "";
    public bool Unite { get; set; }
    public bool Portable { get; set; }
    public int Passed { get; set; }
    public int Conditions { get; set; }
    public string Verdict { get; set; } = "";
}
