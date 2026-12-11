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

            var stageIsSet = GlobalReadinessRules.IsStage(entry.Stage);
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
                Effective = GlobalReadinessRules.Label(stage),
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
    /// Benchmark summary and RL speed-quality flags used by the RL repos view.
    /// </summary>
    public GlobalHomeDto LoadHome()
    {
        var rl = LoadRl();
        return new GlobalHomeDto
        {
            Benchmark = LoadBenchmarkRun(),
            Flags = RlFlags(rl.Repos),
            Benchmarks = rl.Repos.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList(),
        };
    }
}
