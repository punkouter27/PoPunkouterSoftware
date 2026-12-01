using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Reads the GLOBAL snapshot the crawler in <c>scripts/global</c> writes to
/// <c>App_Data/global</c>, and assembles the responses behind <c>/api/global/*</c>.
/// </summary>
/// <remarks>
/// The directory is server-side only — deliberately under the content root, never the web
/// root — because it carries local paths, commit hashes and working-tree state. Every read

public sealed partial class GlobalDataStore
{
    public GlobalTrainJobsFileDto LoadTrainJobs()
    {
        var jobs = Load(Path.Combine("config", "train_jobs.json"), GlobalCrawlerJsonContext.Default.GlobalTrainJobsFileDto,
            static () => new GlobalTrainJobsFileDto());
        jobs.Jobs ??= [];
        foreach (var job in jobs.Jobs)
            job.Requires ??= [];

        return jobs;
    }

    /// <summary>
    /// The training queue: <c>queue.json</c> (jobs plus which required paths were missing at
    /// the last crawl) when the crawler has written it, else the bare job list.
    /// </summary>
    public GlobalQueueDto LoadQueue()
    {
        var queue = Load("queue.json", GlobalCrawlerJsonContext.Default.GlobalQueueDto,
            () => new GlobalQueueDto { Jobs = LoadTrainJobs().Jobs });
        queue.Jobs ??= [];
        queue.CloudJobs ??= [];
        queue.Behaviors ??= [];
        queue.PastRuns ??= [];
        queue.Discovered ??= [];
        foreach (var job in queue.Jobs)
            job.Requires ??= [];
        foreach (var cloudJob in queue.CloudJobs)
        {
            cloudJob.Artifacts ??= [];
            cloudJob.ExtraRepos ??= [];
            cloudJob.Device = string.Equals(cloudJob.Device, "cpu", StringComparison.OrdinalIgnoreCase) ? "cpu" : "gpu";
        }

        foreach (var found in queue.Discovered)
            found.JobIds ??= [];

        if (queue.CloudSettings is { } settings)
            settings.Profiles ??= [];

        return UniteOnly(queue);
    }

    /// <summary>
    /// Owner rules (2026-11-30): the training queue holds only UNITE training for the Unreal apps, and every UNITE job
    /// runs from this repo's tools, never inside an app's repo. So a local job must be UNITE and run in
    /// PoPunkouterSoftware, and a cloud job must be this repo's. Everything else (PoBox, PoOlympic, an app's own
    /// trainer) is dropped with its top-10 behaviours and discovered trainers. Past runs stay as history. Starting a
    /// job looks it up in this list, so a dropped job cannot start.
    /// </summary>
    public static GlobalQueueDto UniteOnly(GlobalQueueDto queue)
    {
        queue.Jobs = queue.Jobs.Where(j => j.Unite && IsThisRepo(j.Cwd)).ToList();
        queue.CloudJobs = queue.CloudJobs.Where(j => string.Equals(j.Repo, ThisRepo, StringComparison.Ordinal)).ToList();
        var behaviourIds = queue.Jobs.Select(j => j.BehaviorId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        queue.Behaviors = queue.Behaviors.Where(b => b.Id is { } id && behaviourIds.Contains(id)).ToList();
        var jobIds = queue.Jobs.Select(j => j.Id).Concat(queue.CloudJobs.Select(j => j.Id)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        queue.Discovered = queue.Discovered.Where(d => d.JobIds.Any(jobIds.Contains)).ToList();
        return queue;
    }

    private const string ThisRepo = "PoPunkouterSoftware";

    /// <summary>A local job's working folder (<c>PoPunkouterSoftware</c> or below) is this repo.</summary>
    private static bool IsThisRepo(string? cwd) =>
        (cwd ?? "").Replace('\\', '/').Split('/')[0] is ThisRepo;

    /// <summary>
    /// The UNITE brain store and the R1 skills backlog (<c>brains.json</c>, crawler step <c>brains</c>),
    /// plus the Po git repos of the fleet crawl as the targets "Copy into repo" may use. JSON nulls
    /// from a half-written file are filled back in, and nameless rows are dropped.
    /// </summary>

    public static IReadOnlyList<string> ReportNames { get; } = ["rl-overview", "rl-progress"];

    /// <summary>The path of a generated report, or null for an unknown name or a missing file.</summary>
    public string? ReportPath(string name)
    {
        if (!ReportNames.Contains(name, StringComparer.Ordinal))
            return null;

        var path = Path.Combine(_dir, "reports", name + ".html");
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// The training run reports (UNITE R45), newest first. Entries whose slug is not a plain
    /// lower-case name are dropped, so the index can never point the API outside <c>reports/runs</c>.
    /// </summary>
    public GlobalRunReportsDto LoadRunReports()
    {
        var index = Load(Path.Combine("reports", "runs", "index.json"), GlobalJsonContext.Default.GlobalRunReportsDto,
            static () => new GlobalRunReportsDto());
        index.Reports = (index.Reports ?? []).Where(r => r.Slug is { } slug && RunSlug().IsMatch(slug)).ToList();
        return index;
    }

    /// <summary>The path of a run report listed in the index, or null for anything else.</summary>
    public string? RunReportPath(string slug)
    {
        if (!RunSlug().IsMatch(slug) || !LoadRunReports().Reports.Any(r => r.Slug == slug))
            return null;

        var path = Path.Combine(_dir, "reports", "runs", slug + ".html");
        return File.Exists(path) ? path : null;
    }

    [System.Text.RegularExpressions.GeneratedRegex("^[a-z0-9][a-z0-9-]{0,119}$")]
    private static partial System.Text.RegularExpressions.Regex RunSlug();


    public List<GlobalRlTimelineEntryDto> LoadRlTimeline()
    {
        var entries = LoadJsonLines(Path.Combine("rl", "rl_timeline.jsonl"),
            GlobalCrawlerJsonContext.Default.GlobalRlTimelineEntryDto);
        foreach (var entry in entries)
        {
            entry.PerRepoOnnx ??= [];
            entry.PerRepoSps ??= [];
        }

        return entries;
    }

    public Dictionary<string, GlobalRlRepoFactDto> LoadRlFacts()
    {
        var facts = Load("rl_facts.json",
            (JsonTypeInfo<Dictionary<string, GlobalRlRepoFactDto>>)GlobalCrawlerJsonContext.Default.DictionaryStringGlobalRlRepoFactDto,
            static () => []);
        foreach (var fact in facts.Values)
        {
            fact.YamlConfigs ??= [];
            fact.RewardConfigs ??= [];
            fact.Visuals ??= [];
            if (fact.Benchmark is { } benchmark)
            {
                benchmark.Net ??= [];
                benchmark.Versions ??= [];
            }
        }

        return facts;
    }


    public GlobalBenchmarkRunDto? LoadBenchmarkRun()
    {
        var run = Load("benchmark_last.json", GlobalCrawlerJsonContext.Default.GlobalBenchmarkRunDto,
            static () => new GlobalBenchmarkRunDto());
        if (run.Stamp.Length == 0)
            return null;

        run.Results ??= [];
        return run;
    }

    /// <summary>RL speed numbers that are real but must not be compared at face value (hub_extras.rl_flags).</summary>
    public static List<GlobalRlFlagDto> RlFlags(IEnumerable<GlobalRlRepoViewDto> repos, DateTimeOffset? now = null)
    {
        var flags = new List<GlobalRlFlagDto>();
        foreach (var repo in repos.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (repo.Benchmark is not { } bench)
            {
                flags.Add(new() { Repo = repo.Name, Why = "no speed benchmark recorded - speed shows as '-' (not zero)" });
                continue;
            }

            var notes = new List<string>();
            if (bench.NumEnvs is > 0 and < 64)
                notes.Add($"only {bench.NumEnvs} envs (tiny test run)");
            if (bench.EnvStepsPerS is > 0 and < 1000)
                notes.Add($"{bench.EnvStepsPerS:N0} steps/s is very low");
            if (bench.When is { } when && ((now ?? DateTimeOffset.UtcNow) - when).TotalDays > 3)
                notes.Add($"benchmark is {(int)((now ?? DateTimeOffset.UtcNow) - when).TotalDays} days old");
            if (notes.Count > 0)
                flags.Add(new() { Repo = repo.Name, Why = string.Join("; ", notes) + " - not comparable with the 4,096-env runs" });
        }

        return flags;
    }


    public GlobalRlDto LoadRl()
    {
        var facts = LoadRlFacts();
        var history = LoadRlTimeline();
        var fleet = LoadFleet();
        var archetypes = TypicalStacks();
        var published = LoadUnite().Brains;

        var repos = facts
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv =>
            {
                var fact = kv.Value;
                var inFleet = fleet.Repos.Values.FirstOrDefault(r => string.Equals(r.Name, kv.Key, StringComparison.OrdinalIgnoreCase));
                var policies = inFleet?.Onnx.Where(b => b.Shipped && BrainRole(b) == "policy").ToList() ?? [];
                var latest = policies.MaxBy(b => b.Mtime);
                return new GlobalRlRepoViewDto
                {
                    Name = kv.Key,
                    Shipped = fact.OnnxShippedCount,
                    Found = fact.OnnxTotalFound,
                    Mjcf = fact.MjcfCount,
                    RewardConfigs = fact.RewardConfigs.Count,
                    YamlConfigs = fact.YamlConfigs.Count,
                    Visuals = fact.Visuals.Count,
                    Benchmark = fact.Benchmark,
                    Stack = inFleet?.RlStack is { Length: > 0 } stack ? stack : archetypes.GetValueOrDefault(kv.Key, ""),
                    InFleet = inFleet is not null,
                    VaultBrains = policies.Count,
                    LatestBrain = latest?.Name,
                    LatestBrainModified = latest is null ? null : DateTimeOffset.FromUnixTimeSeconds(latest.Mtime),
                    LatestBrainUnite = latest is null
                        ? GlobalUniteStatus.None
                        : GlobalUniteStatus.Of(kv.Key, latest.Name, latest.Obs, latest.Act, published),
                };
            })
            .ToList();

        var last = history.Count > 0 ? history[^1] : null;
        return new GlobalRlDto
        {
            Repos = repos,
            History = history,
            ShippedBrains = last?.TotalShippedOnnx ?? repos.Sum(r => r.Shipped),
            AllBrains = last?.TotalAllOnnx ?? repos.Sum(r => r.Found),
            PeakSps = last?.PeakSps ?? 0,
            AvgSps = last?.AvgSps ?? 0,
            EstHours = last?.EstTotalHours ?? 0,
            EstStepsB = last?.EstTotalStepsB ?? 0,
            Updated7d = last?.Updated7dOnnx ?? 0,
            RecordedAt = last?.Timestamp,
            TrainNext = LoadQueue().Behaviors.OrderByDescending(b => b.Urgency).ThenByDescending(b => b.Importance).ToList(),
        };
    }
}
