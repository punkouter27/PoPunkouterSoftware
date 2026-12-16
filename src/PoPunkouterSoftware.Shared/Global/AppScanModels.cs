namespace PoPunkouterSoftware.Shared;

/// <summary>
/// <c>GET/POST /api/global/factory/app-scan</c> (owner 2026-12-15): what each Unreal app in the factory charter is about
/// and which R1 movements and creatures it needs, read by the site's AI from the app's GitHub repo (docs, C++ class
/// names, asset names). The factory ranks its queue by it (charter app_scan); the owner's order on the site still wins.
/// Saved in <c>docs/unite/apps/app_scan.json</c>.
/// </summary>
public sealed class AppScanDto
{
    /// <summary>The GitHub account the repos were read from.</summary>
    public string? Owner { get; set; }

    public DateTimeOffset? ScannedAt { get; set; }

    /// <summary>False when the site is not on the owner's PC (a scan writes into the repo there).</summary>
    public bool CanScan { get; set; }

    /// <summary>A plain sentence about the last scan ("2 of 6 apps unchanged, reused") or why none ran.</summary>
    public string? Message { get; set; }

    public List<AppScanAppDto> Apps { get; set; } = [];

    /// <summary>Every app's movements merged by skill: the skills more apps need come first.</summary>
    public List<AppScanNeedDto> Needs { get; set; } = [];
}

/// <summary>One app as the AI understood it.</summary>
public sealed class AppScanAppDto
{
    public string Repo { get; set; } = "";

    /// <summary>The GitHub tree hash the scan read; an unchanged repo is not asked about again.</summary>
    public string? Tree { get; set; }

    public DateTimeOffset? ScannedAt { get; set; }

    /// <summary>What the game is, in two or three sentences.</summary>
    public string? Summary { get; set; }

    /// <summary>Who moves in the game (the boxer, the runners, the crowd).</summary>
    public List<string> Characters { get; set; } = [];

    public List<AppScanMoveDto> Moves { get; set; } = [];
    public List<AppScanCreatureDto> Creatures { get; set; } = [];

    /// <summary>The files the AI read, so a summary can be checked.</summary>
    public List<string> Sources { get; set; } = [];

    public string? Model { get; set; }

    /// <summary>Why this app could not be scanned; null when it was.</summary>
    public string? Error { get; set; }
}

/// <summary>A movement the app needs from the R1.</summary>
public sealed class AppScanMoveDto
{
    /// <summary>A UNITE skill id (catalog.json) or, when <see cref="Known"/> is false, a proposed new one.</summary>
    public string Skill { get; set; } = "";

    public string Title { get; set; } = "";

    /// <summary>Where in the repo the need shows (a doc line, a class or an asset name).</summary>
    public string? Evidence { get; set; }

    /// <summary>1 (nice to have) to 10 (the game does not work without it).</summary>
    public int Importance { get; set; }

    /// <summary>True when the trainer already has this skill.</summary>
    public bool Known { get; set; }
}

/// <summary>A creature other than the R1 the app could use (an audience worm, a mascot).</summary>
public sealed class AppScanCreatureDto
{
    public string Title { get; set; } = "";
    public string? Why { get; set; }
}

/// <summary>One skill across the apps.</summary>
public sealed class AppScanNeedDto
{
    public string Skill { get; set; } = "";
    public string Title { get; set; } = "";
    public bool Known { get; set; }

    /// <summary>The apps that need it, most important first.</summary>
    public List<string> Apps { get; set; } = [];

    /// <summary>The sum of each app's importance: the ranking.</summary>
    public int Score { get; set; }

    /// <summary>The strongest piece of evidence, with its app.</summary>
    public string? Why { get; set; }
}
