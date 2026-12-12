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
