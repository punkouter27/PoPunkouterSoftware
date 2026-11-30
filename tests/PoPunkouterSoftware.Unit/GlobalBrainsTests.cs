using PoPunkouterSoftware.Client;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Unit;

/// <summary>
/// /global/brains: the committed <c>brains.json</c> parses (snake_case keys with digits such as
/// <c>policy_sha256</c>), a half-written file degrades instead of throwing, and the page's filter,
/// tones and fetch command behave.
/// </summary>
public sealed class GlobalBrainsTests : IDisposable
{
    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var dir in _dirs.Where(Directory.Exists))
            Directory.Delete(dir, recursive: true);
    }

    private static string SnapshotDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PoPunkouterSoftware.slnx")))
            dir = dir.Parent;

        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("Repo root not found"),
            "src", "PoPunkouterSoftware.Api", "App_Data", "global");
    }

    private GlobalDataStore StoreWith(string brainsJson, string? fleetJson = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "po-global-brains", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        File.WriteAllText(Path.Combine(dir, "brains.json"), brainsJson);
        if (fleetJson is not null)
            File.WriteAllText(Path.Combine(dir, "fleet.json"), fleetJson);

        return new GlobalDataStore(dir);
    }

    private static GlobalStoreBrainDto Brain(string name, string creature = GlobalBrainStore.DefaultCreature, bool portable = false,
        string status = "dev", string? published = "2026-11-29") =>
        new() { Name = name, Creature = creature, Portable = portable, Status = status, Published = published, PolicySha256 = new string('a', 64) };

    private static void CommittedSnapshot_ReadsTheStoreAndTheR1Backlog()
    {
        var brains = new GlobalDataStore(SnapshotDir()).LoadBrains();

        brains.Generated.Should().NotBeNull();
        brains.Brains.Should().NotBeEmpty();
        brains.Brains.Should().OnlyContain(b => b.PolicySha256.Length == 64, "policy_sha256 is a snake_case key ending in digits");
        brains.Brains.Should().Contain(b => b.Creature == GlobalBrainStore.DefaultCreature);
        brains.Skills.Select(s => s.Skill).Should().Contain(["stand", "walk", "hold_centre", "footwork"]);
        brains.Skills.Should().OnlyContain(s => s.NextAction.Length > 0);
        brains.Skills.Should().OnlyContain(s => new[] { "none", "dev", "release", "portable", "robot-ready" }.Contains(s.Status));
        brains.TargetRepos.Should().Contain("PoBoxUnreal").And.OnlyContain(r => r.StartsWith("Po", StringComparison.Ordinal));
    }

    private void NullFields_AreFilledBackInAndNamelessRowsDropped()
    {
        var brains = StoreWith("""
            {
              "generated": null,
              "brains": [
                { "name": "a", "policy_sha256": "aaaa", "files": null, "failing_corners": null, "app": null, "status": null },
                null,
                { "name": "no sha" }
              ],
              "runs": [ { "path": null, "policy_sha256": "bbbb", "failing_corners": null, "tier": null }, { "path": "x" } ],
              "skills": [
                { "id": "r1_stand", "skill": "stand", "title": null, "status": null, "next_action": null,
                  "jobs": [ null, { "id": "" }, { "id": "job", "catalog": "local" } ], "best": { "name": "b", "failing_corners": null } },
                { "id": null },
                null
              ]
            }
            """).LoadBrains();

        var brain = brains.Brains.Should().ContainSingle().Subject;
        brain.Files.Should().BeEmpty();
        brain.FailingCorners.Should().BeEmpty();
        brain.App.Should().BeEmpty();
        brain.Status.Should().BeEmpty();
        brain.CornersPassed.Should().BeNull();

        var run = brains.Runs.Should().ContainSingle().Subject;
        run.Path.Should().BeEmpty();
        run.FailingCorners.Should().BeEmpty();

        var skill = brains.Skills.Should().ContainSingle().Subject;
        skill.Title.Should().Be("stand");
        skill.Status.Should().Be("none");
        skill.NextAction.Should().BeEmpty();
        skill.Jobs.Should().ContainSingle().Which.Id.Should().Be("job");
        skill.Best!.FailingCorners.Should().BeEmpty();
        brains.TargetRepos.Should().BeEmpty("no fleet crawl, no targets");
    }

    private void NullCollections_AndACorruptFile_DegradeToEmpty()
    {
        var empty = StoreWith("""{ "brains": null, "runs": null, "skills": null }""").LoadBrains();
        empty.Brains.Should().BeEmpty();
        empty.Runs.Should().BeEmpty();
        empty.Skills.Should().BeEmpty();

        StoreWith("{ not json").LoadBrains().Brains.Should().BeEmpty();
        new GlobalDataStore(Path.Combine(Path.GetTempPath(), "po-global-none", Guid.NewGuid().ToString("N"))).LoadBrains().Skills.Should().BeEmpty();
    }

    private void TargetRepos_AreThePoGitReposOfTheFleetCrawl()
    {
        var brains = StoreWith("""{ "brains": [] }""", """
            { "repos": {
                "PoZed": { "git": { "is_git": true } },
                "PoAlpha": { "git": { "is_git": true } },
                "PoNotGit": { "git": { "is_git": false } },
                "Other": { "git": { "is_git": true } },
                "PoNull": { "git": null }
            } }
            """).LoadBrains();

        brains.TargetRepos.Should().Equal("PoAlpha", "PoZed");
    }

    private static void Filter_DefaultsToTheR1_AndPortableOnlyHidesTheRest()
    {
        var all = new[]
        {
            Brain("old", published: "2026-11-01"),
            Brain("new", published: "2026-11-29"),
            Brain("port", portable: true, status: "release", published: "2026-10-01"),
            Brain("legacy", status: "legacy", published: "2026-12-01"),
            Brain("dog", creature: "go2"),
        };

        GlobalBrainStore.Filter(all, GlobalBrainStore.DefaultCreature, portableOnly: false).Select(b => b.Name)
            .Should().Equal("port", "new", "old", "legacy");
        GlobalBrainStore.Filter(all, GlobalBrainStore.DefaultCreature, portableOnly: true).Select(b => b.Name).Should().Equal("port");
        GlobalBrainStore.Filter(all, "", portableOnly: false).Should().HaveCount(5);
    }

    private static void Creatures_PutTheR1FirstEvenWithoutBrains()
    {
        GlobalBrainStore.Creatures([Brain("a", creature: "go2"), Brain("b", creature: "go2"), Brain("c", creature: "")])
            .Should().Equal(GlobalBrainStore.DefaultCreature, "go2");
    }

    private static void CornersTone_ByShareOfCornersPassed(int? passed, int? total, StatusTone tone) =>
        GlobalBrainStore.CornersTone(passed, total).Should().Be(tone);

    private static void SkillTone_ByStatus(string? status, StatusTone tone) => GlobalBrainStore.SkillTone(status).Should().Be(tone);

    private static void CopyRules_AndTheFetchCommand()
    {
        var sha = new string('f', 64);
        GlobalBrainStore.CanCopy(Brain("x")).Should().BeTrue();
        GlobalBrainStore.CanCopy(Brain("x", status: "legacy")).Should().BeFalse("loaders refuse legacy brains");
        GlobalBrainStore.CanCopy(new GlobalStoreBrainDto { Name = "short", PolicySha256 = "abc" }).Should().BeFalse();

        GlobalBrainStore.FetchCommand(sha, "PoBoxUnreal").Should().Be($"python docs\\unite\\tools\\brains.py fetch {sha} --out ..\\PoBoxUnreal\\unite_brains");
        GlobalBrainStore.FetchCommand(sha, null).Should().Contain("<TargetRepo>");
        GlobalBrainStore.ShortSha(sha).Should().HaveLength(12);
        GlobalBrainStore.ShortSha(null).Should().Be("–");
        GlobalBrainStore.Corners(7, 10).Should().Be("7/10");
        GlobalBrainStore.Corners(null, null).Should().BeNull();
    }

    [Fact]
    public void GlobalBrainsTests_Group01()
    {
        CommittedSnapshot_ReadsTheStoreAndTheR1Backlog();
        NullFields_AreFilledBackInAndNamelessRowsDropped();
        NullCollections_AndACorruptFile_DegradeToEmpty();
    }

    [Fact]
    public void GlobalBrainsTests_Group02()
    {
        TargetRepos_AreThePoGitReposOfTheFleetCrawl();
        Filter_DefaultsToTheR1_AndPortableOnlyHidesTheRest();
        Creatures_PutTheR1FirstEvenWithoutBrains();
    }

    [Fact]
    public void GlobalBrainsTests_Group03()
    {
        CornersTone_ByShareOfCornersPassed(10, 10, StatusTone.Good);
        CornersTone_ByShareOfCornersPassed(7, 10, StatusTone.Warn);
        CornersTone_ByShareOfCornersPassed(2, 10, StatusTone.Bad);
        CornersTone_ByShareOfCornersPassed(null, 10, StatusTone.Muted);
        CornersTone_ByShareOfCornersPassed(3, 0, StatusTone.Muted);
        SkillTone_ByStatus("robot-ready", StatusTone.Good);
        SkillTone_ByStatus("portable", StatusTone.Good);
        SkillTone_ByStatus("release", StatusTone.Info);
        SkillTone_ByStatus("dev", StatusTone.Warn);
        SkillTone_ByStatus("none", StatusTone.Bad);
        SkillTone_ByStatus(null, StatusTone.Bad);
        CopyRules_AndTheFetchCommand();
    }

}
