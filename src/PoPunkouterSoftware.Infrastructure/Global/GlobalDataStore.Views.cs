using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

public sealed partial class GlobalDataStore
{
    // ─── Assembled responses ────────────────────────────────────────────────

    public GlobalSummaryDto LoadSummary()
    {
        var fleet = LoadFleet();
        var repos = fleet.Repos.Values.ToList();

        return new GlobalSummaryDto
        {
            Generated = fleet.Generated,
            Stamp = fleet.Stamp,
            RepoCount = repos.Count,
            RlCount = repos.Count(r => r.IsRl),
            BrainCount = repos.Sum(r => r.Onnx.Count),
            ShippedBrainCount = repos.Sum(r => r.Onnx.Count(b => b.Shipped)),
            CiFailing = repos.Count(r => GlobalCi.IsFailing(r.Ci.LatestRun?.Conclusion)),
            DirtyRepos = repos.Count(r => r.Git.IsGit && r.Git.DirtyCount > 0),
            MediaCount = repos.Sum(r => r.Media.Count),
        };
    }


    public GlobalReadinessDto LoadReadiness()
    {
        var fleet = LoadFleet();
        var config = Load(Path.Combine("config", "readiness.json"), GlobalCrawlerJsonContext.Default.GlobalReadinessFileDto,
            static () => new GlobalReadinessFileDto()).Apps ?? [];
        foreach (var entry in config.Values)
            entry.Checklist ??= [];

        var apps = new List<GlobalReadinessAppDto>();
        foreach (var repo in fleet.Repos.Values.Where(r => r.Git.IsGit).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
        {
            config.TryGetValue(repo.Name, out var entry);
            entry ??= new GlobalReadinessEntryDto();

            var checklist = Checks
                .Select(c => new GlobalChecklistItemDto
                {
                    Key = c.Key,
                    Label = c.Label,
                    Done = entry.Checklist.TryGetValue(c.Key, out var done) && done,
                    Value = entry.Checklist.TryGetValue(c.Key, out var value) ? value : null,
                })
                .ToList();
            var doneCount = checklist.Count(c => c.Done);

            var live = repo.Docs.LiveUrl ?? "";
            var ci = repo.Ci.LatestRun?.Conclusion ?? "";
            var media = repo.Media.Count;

            var (suggested, why) = GlobalReadinessRules.Suggest(doneCount, Checks.Length, live, ci, media);

            var stageIsSet = entry.Stage is not null && Stages.Contains(entry.Stage);
            var stage = stageIsSet ? entry.Stage! : suggested;

            apps.Add(new GlobalReadinessAppDto
            {
                Name = repo.Name,
                Kind = repo.Kind,
                IsRl = repo.IsRl,
                Stage = stage,
                StageIsSet = stageIsSet,
                Suggested = suggested,
                Why = why,
                Effective = StageLabels[stage],
                Notes = entry.Notes,
                LiveUrl = repo.Docs.LiveUrl,
                Ci = ci,
                HasTests = repo.Docs.Tests.Count > 0,
                DaysSinceCommit = repo.Git.DaysSinceCommit,
                Dirty = repo.Git.DirtyCount,
                Done = doneCount,
                Total = Checks.Length,
                Checklist = checklist,
                MediaCount = media,
            });
        }

        return new GlobalReadinessDto { Apps = apps };
    }

    /// <summary>
    /// The hub page: what GLOBAL/index.html computed in hub_extras.py, from the same files.
    /// </summary>
    public GlobalHomeDto LoadHome()
    {
        var fleet = LoadFleet();
        var repos = fleet.Repos.Values.ToList();
        var gitRepos = repos.Where(r => r.Git.IsGit).ToList();
        var rl = LoadRl();
        var timeline = LoadStationTimeline();
        var trend = timeline.Select(Point).ToList();

        var attention = new List<GlobalAttentionDto>();
        foreach (var repo in gitRepos.Where(r => GlobalCi.IsFailing(r.Ci.LatestRun?.Conclusion)))
            attention.Add(new() { Severity = "fix", Text = $"CI is not passing in {repo.Name} ({repo.Ci.LatestRun!.Conclusion})", Href = "/global/fleet" });
        var noCi = gitRepos.Count(r => string.IsNullOrEmpty(r.Ci.LatestRun?.Conclusion));
        if (noCi > 0)
            attention.Add(new() { Severity = "check", Text = $"{noCi} repo(s) have no completed CI result", Href = "/global/fleet" });
        foreach (var repo in gitRepos)
        {
            if (repo.Git.DirtyCount > 0)
                attention.Add(new() { Severity = "check", Text = $"{repo.Name}: {repo.Git.DirtyCount} uncommitted file(s) - commit or stash", Href = "/global/fleet" });
            if (repo.Git.Ahead > 0)
                attention.Add(new() { Severity = "check", Text = $"{repo.Name}: {repo.Git.Ahead} commit(s) not pushed to GitHub", Href = "/global/fleet" });
            if (repo.Git.Behind > 0)
                attention.Add(new() { Severity = "info", Text = $"{repo.Name}: {repo.Git.Behind} commit(s) behind remote - pull", Href = "/global/fleet" });
        }

        var flags = RlFlags(rl.Repos);
        if (flags.Count > 0)
            attention.Add(new() { Severity = "check", Text = $"{flags.Count} RL repo(s) have speed numbers that are missing or not comparable", Href = "/global/rl" });

        return new GlobalHomeDto
        {
            FleetGenerated = fleet.Generated,
            RlRecorded = rl.History.Count > 0 && DateTimeOffset.TryParse(rl.History[^1].Timestamp, out var recorded) ? recorded : null,
            Attention = attention,
            Benchmark = LoadBenchmarkRun(),
            Now = new GlobalTrendPointDto
            {
                When = fleet.Generated,
                Brains = gitRepos.Sum(r => r.Onnx.Count),
                DiskBytes = repos.Sum(r => r.Disk.TotalBytes ?? 0),
                Dirty = gitRepos.Count(r => r.Git.DirtyCount > 0),
                CiFailing = gitRepos.Count(r => GlobalCi.IsFailing(r.Ci.LatestRun?.Conclusion)),
            },
            Previous = trend.Count > 1 ? trend[^2] : null,
            Trend = trend,
            Flags = flags,
            Benchmarks = rl.Repos.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList(),
        };

        static GlobalTrendPointDto Point(GlobalTimelineEntryDto entry) => new()
        {
            When = entry.When,
            Brains = entry.Repos.Values.Sum(r => r.Onnx ?? 0),
            DiskBytes = entry.Repos.Values.Sum(r => r.Bytes ?? 0),
            Dirty = entry.Repos.Values.Count(r => r.Dirty > 0),
            CiFailing = entry.Repos.Values.Count(r => GlobalCi.IsFailing(r.Ci)),
        };
    }
}
