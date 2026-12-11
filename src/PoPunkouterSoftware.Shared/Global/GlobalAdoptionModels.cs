namespace PoPunkouterSoftware.Shared;

/// <summary>
/// <c>unite_adoption.json</c> (crawler step <c>adoption</c>, <c>scripts/global/build_unite_adoption.py</c>) and
/// <c>/api/global/unite-adoption</c>: how far each Po repo has moved onto UNITE, judged by RULES.md section 5
/// (Parts 1-5) and section 8, with the file each check found. The heuristics are in the crawler's docstring.
/// </summary>
public sealed class GlobalAdoptionDto
{
    public DateTimeOffset? Generated { get; set; }

    /// <summary>Where the checks come from (RULES.md sections).</summary>
    public string Rules { get; set; } = "";

    /// <summary>The checks in display order (id, label, part, meaning).</summary>
    public List<GlobalAdoptionCheckInfoDto> Checks { get; set; } = [];

    public GlobalAdoptionSummaryDto Summary { get; set; } = new();

    /// <summary>One row per Po repo: native first, then adopting, not started, out of scope, no RL.</summary>
    public List<GlobalAdoptionRepoDto> Repos { get; set; } = [];
}

public sealed class GlobalAdoptionCheckInfoDto
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string Part { get; set; } = "";
    public string Meaning { get; set; } = "";
}

public sealed class GlobalAdoptionSummaryDto
{
    /// <summary>UNITE-scoped repos (Unreal apps and PoRobotTrain; excludes out-of-scope Unity/other apps and no RL).</summary>
    public int RlRepos { get; set; }

    /// <summary>UNITE native repos.</summary>
    public int OnUnite { get; set; }

    public int UniteNative { get; set; }
    public int Adopting { get; set; }
    public int ConsumerOnly { get; set; }
    public int OutOfScope { get; set; }
    public int NotStarted { get; set; }
    public int NoRl { get; set; }
}

public sealed class GlobalAdoptionRepoDto
{
    public string Name { get; set; } = "";

    /// <summary>One of <see cref="GlobalAdoptionClass"/>.</summary>
    public string Class { get; set; } = "";

    /// <summary>Why it is RL (or why consumer only / no RL), in a few words.</summary>
    public string Reason { get; set; } = "";
    public string RlStack { get; set; } = "";
    public int Passed { get; set; }
    public int Applicable { get; set; }
    public bool OnUnite { get; set; }
    public GlobalAdoptionBrainsDto Brains { get; set; } = new();
    public List<GlobalAdoptionCheckDto> Checks { get; set; } = [];
}

public sealed class GlobalAdoptionBrainsDto
{
    public int Total { get; set; }
    public int Portable { get; set; }
}

public sealed class GlobalAdoptionCheckDto
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string Part { get; set; } = "";
    public string Meaning { get; set; } = "";

    /// <summary>False for checks that do not apply (out-of-scope Unity / non-Unreal repos).</summary>
    public bool Applies { get; set; } = true;
    public bool Ok { get; set; }

    /// <summary>The repo-relative file the check found, or null.</summary>
    public string? Evidence { get; set; }

    /// <summary>Further files (the refusal test).</summary>
    public List<string> Extra { get; set; } = [];
    public string Detail { get; set; } = "";
}

/// <summary>The adoption classes the crawler writes.</summary>
public static class GlobalAdoptionClass
{
    public const string Native = "UNITE native";
    public const string Adopting = "adopting";
    public const string ConsumerOnly = "consumer only";
    public const string OutOfScope = "out of scope";
    public const string NotStarted = "not started";
    public const string NoRl = "no RL";
}
