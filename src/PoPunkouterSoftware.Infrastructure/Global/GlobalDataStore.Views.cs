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
    // ─── Assembled responses ────────────────────────────────────────────────

    public GlobalSummaryDto LoadSummary()
    {
        var fleet = LoadFleet();
        var jobs = LoadTrainJobs().Jobs;
        var rlTimeline = LoadRlTimeline();
        var lessons = LoadLessons();
        var unite = LoadUnite();
        var lastRl = rlTimeline.Count > 0 ? rlTimeline[^1] : null;
        var repos = fleet.Repos.Values.ToList();

        var jobsReady = jobs.Count(j => j.Requires.Count == 0
            || j.Requires.All(r => repos.Any(repo => r.StartsWith(repo.Name + "/", StringComparison.OrdinalIgnoreCase))));
        var reclaimable = repos
            .SelectMany(r => r.Disk.HeavyDirs)
            .Where(h => string.Equals(h.Safety, "regenerable", StringComparison.OrdinalIgnoreCase))
            .Sum(h => h.Bytes);

        return new GlobalSummaryDto
        {
            Generated = fleet.Generated,
            Stamp = fleet.Stamp,
            UsedGh = fleet.UsedGh,
            RepoCount = repos.Count,
            RlCount = repos.Count(r => r.IsRl),
            BrainCount = repos.Sum(r => r.Onnx.Count),
            ShippedBrainCount = repos.Sum(r => r.Onnx.Count(b => b.Shipped)),
            ModelCount = repos.Sum(r => r.Mjcf.Count),
            CiFailing = repos.Count(r => GlobalCi.IsFailing(r.Ci.LatestRun?.Conclusion)),
            DirtyRepos = repos.Count(r => r.Git.IsGit && r.Git.DirtyCount > 0),
            DiskBytes = repos.Sum(r => r.Disk.TotalBytes ?? 0),
            ReclaimableBytes = reclaimable,
            LessonsCount = lessons.Count,
            CreaturesCount = unite.Creatures.Count,
            JobsReady = jobsReady,
            JobsTotal = jobs.Count,
            ShippedBrainsRl = lastRl?.TotalShippedOnnx ?? 0,
            PeakSps = lastRl?.PeakSps ?? 0,
            RlRecordedAt = lastRl?.Timestamp,
            UniteGenerated = unite.Generated,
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
        var queue = LoadQueue();

        var attention = new List<GlobalAttentionDto>();
        foreach (var repo in gitRepos.Where(r => r.Ci.LatestRun?.Conclusion is { Length: > 0 } c && c != "success"))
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
            attention.Add(new() { Severity = "check", Text = $"{flags.Count} RL repo(s) have speed numbers that are missing or not comparable", Href = "#flags" });

        var ready = queue.Jobs.Count(j => j.Missing is { Count: 0 });
        if (queue.Jobs.Count > 0)
            attention.Add(new() { Severity = "info", Text = $"Overnight GPU queue: {ready}/{queue.Jobs.Count} jobs ready - plan tonight's run", Href = "/global/queue" });

        var heavy = repos.SelectMany(r => r.Disk.HeavyDirs)
            .Where(h => string.Equals(h.Safety, "regenerable", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(h => h.Bytes)
            .ToList();
        if (heavy.Count > 0)
        {
            var top = string.Join(", ", heavy.Take(3).Select(h => $"{h.Rel} ({h.Bytes / 1e9:0.0} GB)"));
            attention.Add(new()
            {
                Severity = "info",
                Text = $"Disk: {heavy.Sum(h => h.Bytes) / 1e9:0} GB can be rebuilt if you need space. Biggest: {top}. Cleanup commands are copy-only - nothing is deleted for you.",
                Href = "/global/disk",
            });
        }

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
                CiFailing = gitRepos.Count(r => r.Ci.LatestRun?.Conclusion is { Length: > 0 } c && c != "success"),
            },
            Previous = trend.Count > 1 ? trend[^2] : null,
            Trend = trend,
            Flags = flags,
            Benchmarks = rl.Repos.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            JobsReady = ready,
            JobsTotal = queue.Jobs.Count,
        };

        static GlobalTrendPointDto Point(GlobalTimelineEntryDto entry) => new()
        {
            When = entry.When,
            Brains = entry.Repos.Values.Sum(r => r.Onnx ?? 0),
            DiskBytes = entry.Repos.Values.Sum(r => r.Bytes ?? 0),
            Dirty = entry.Repos.Values.Count(r => r.Dirty > 0),
            CiFailing = entry.Repos.Values.Count(r => r.Ci is { Length: > 0 } c && c != "success"),
        };
    }

    /// <summary>The newest benchmark attempt (<c>benchmark_last.json</c>), or null when none was recorded.</summary>

    public GlobalBriefingDto LoadBriefing()
    {
        var fleet = LoadFleet();
        var timeline = LoadStationTimeline();
        var failing = fleet.Repos.Values.Where(r => GlobalCi.IsFailing(r.Ci.LatestRun?.Conclusion)).Select(r => r.Name).ToList();

        if (timeline.Count == 0)
        {
            return new GlobalBriefingDto
            {
                Generated = fleet.Generated,
                IsBaseline = true,
                CiFailing = failing,
            };
        }

        var current = timeline[^1];
        var previous = timeline.Count > 1 ? timeline[^2] : null;
        // The period: since the previous crawl, or the last 24 hours on the very first crawl.
        var since = previous?.When ?? (current.When ?? fleet.Generated ?? DateTimeOffset.UtcNow).AddHours(-24);
        var items = new List<GlobalBriefingItemDto>();
        var repos = new List<GlobalBriefingRepoDto>();
        var commits = 0;
        var newBrains = 0;
        var moved = 0L;

        foreach (var (name, now) in current.Repos.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            var before = previous is not null && previous.Repos.TryGetValue(name, out var hit) ? hit : null;
            var commitDelta = before?.CommitsTotal is { } was && now.CommitsTotal is { } isNow
                ? Math.Max(0, isNow - was)
                : 0;

            var repoFleet = fleet.Repos.Values.FirstOrDefault(r => r.Name == name);
            List<string> fresh;
            if (previous is null)
            {
                // First crawl: nothing to compare shas with, so "new" means written in the last 24 hours.
                fresh = repoFleet?.Onnx.Where(o => DateTimeOffset.FromUnixTimeSeconds(o.Mtime) >= since)
                    .Select(o => o.Sha1 ?? o.Rel).ToList() ?? [];
            }
            else
            {
                var beforeShas = before?.OnnxShas.ToHashSet(StringComparer.Ordinal) ?? [];
                fresh = now.OnnxShas.Where(sha => !beforeShas.Contains(sha)).ToList();
            }

            var freshSet = fresh.ToHashSet(StringComparer.Ordinal);
            // One row per new brain: a brain saved at two paths (a run folder and its versions/ copy) has one
            // sha, so it counts once in NewBrains and is listed once here, at its newest copy.
            var brainFiles = repoFleet?.Onnx
                .Where(o => freshSet.Contains(o.Sha1 ?? o.Rel))
                .GroupBy(o => o.Sha1 ?? o.Rel, StringComparer.Ordinal)
                .Select(g => g.OrderByDescending(o => o.Mtime).First())
                .OrderByDescending(o => o.Mtime)
                .Select(o => new GlobalBriefingBrainDto { Name = o.Name, Rel = o.Rel })
                .ToList() ?? [];
            var commitList = repoFleet?.Git.RecentCommits
                .Where(c => c.Iso is { } iso && iso > since)
                .OrderByDescending(c => c.Iso)
                .ToList() ?? [];

            var diskDelta = (now.Bytes ?? 0) - (before?.Bytes ?? 0);
            var dirtyBefore = before?.Dirty ?? 0;
            var dirtyAfter = now.Dirty ?? 0;

            commits += commitDelta;
            newBrains += fresh.Count;
            if (Math.Abs(diskDelta) > 200_000_000)
                moved += Math.Abs(diskDelta);

            var latestMessages = repoFleet?.Git.RecentCommits
                .Take(3)
                .Select(c => c.Msg ?? "")
                .Where(m => m.Length > 0)
                .ToList() ?? [];

            if (commitDelta > 0)
            {
                items.Add(new GlobalBriefingItemDto
                {
                    Kind = "commits",
                    Repo = name,
                    Text = $"{commitDelta} commit{(commitDelta == 1 ? "" : "s")}",
                    Detail = string.Join("; ", latestMessages.Select(m => Truncate(m, 70))),
                });
            }

            if (fresh.Count > 0)
            {
                items.Add(new GlobalBriefingItemDto
                {
                    Kind = "brains",
                    Repo = name,
                    Text = $"{fresh.Count} new or changed brain{(fresh.Count == 1 ? "" : "s")}",
                });
            }

            if (Math.Abs(diskDelta) > 200_000_000)
            {
                items.Add(new GlobalBriefingItemDto
                {
                    Kind = "disk",
                    Repo = name,
                    Text = $"disk {(diskDelta > 0 ? "+" : "−")}{FormatBytes(Math.Abs(diskDelta))}",
                });
            }

            var ciBefore = before?.Ci;
            var ciAfter = now.Ci;
            if (!string.IsNullOrEmpty(ciAfter) && !string.Equals(ciBefore, ciAfter, StringComparison.OrdinalIgnoreCase))
            {
                items.Add(new GlobalBriefingItemDto
                {
                    Kind = "ci",
                    Repo = name,
                    Text = $"CI {ciBefore ?? "—"} → {ciAfter}",
                });
            }

            if (dirtyBefore != dirtyAfter)
            {
                items.Add(new GlobalBriefingItemDto
                {
                    Kind = "dirty",
                    Repo = name,
                    Text = $"uncommitted files {dirtyBefore} → {dirtyAfter}",
                });
            }

            var ciFlipped = !string.IsNullOrEmpty(ciAfter) && !string.Equals(ciBefore, ciAfter, StringComparison.OrdinalIgnoreCase);
            if (commitDelta > 0 || fresh.Count > 0 || commitList.Count > 0 || ciFlipped
                || Math.Abs(diskDelta) > 200_000_000 || dirtyBefore != dirtyAfter)
            {
                repos.Add(new GlobalBriefingRepoDto
                {
                    Repo = name,
                    Commits = commitDelta,
                    NewBrains = fresh.Count,
                    DiskDelta = diskDelta,
                    CiBefore = ciBefore,
                    CiAfter = ciAfter,
                    DirtyBefore = dirtyBefore,
                    DirtyAfter = dirtyAfter,
                    LatestCommitMessages = latestMessages,
                    GitHubSlug = SlugOf(repoFleet),
                    CommitList = commitList,
                    BrainFiles = brainFiles,
                });
            }
        }

        return new GlobalBriefingDto
        {
            Generated = current.When ?? fleet.Generated,
            Since = since,
            IsBaseline = previous is null,
            Commits = commits,
            NewBrains = newBrains,
            MovedBytes = (long)Math.Min(int.MaxValue, moved),
            CiFailing = failing,
            Items = items,
            Repos = repos,
        };
    }

}
