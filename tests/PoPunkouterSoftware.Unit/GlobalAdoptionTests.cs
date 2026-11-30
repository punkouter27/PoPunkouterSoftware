using PoPunkouterSoftware.Client;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Unit;

/// <summary>
/// /global/unite "Adoption by repo": the committed <c>unite_adoption.json</c> parses (snake_case keys such as
/// <c>on_unite</c>, <c>rl_repos</c>), a half-written file degrades instead of throwing, and the section's
/// headline, tones and tick titles behave.
/// </summary>
public sealed class GlobalAdoptionTests : IDisposable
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

    private GlobalDataStore StoreWith(string? adoptionJson)
    {
        var dir = Path.Combine(Path.GetTempPath(), "po-global-adoption", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        if (adoptionJson is not null)
            File.WriteAllText(Path.Combine(dir, "unite_adoption.json"), adoptionJson);

        return new GlobalDataStore(dir);
    }

    [Fact]
    public void CommittedSnapshot_ReadsEveryRepoWithItsChecks()
    {
        var adoption = new GlobalDataStore(SnapshotDir()).LoadAdoption();

        adoption.Generated.Should().NotBeNull();
        adoption.Checks.Select(c => c.Id).Should().Equal("lock", "loader", "export_guard", "runtime_refusal", "legacy_registry", "r24_line");
        adoption.Repos.Should().NotBeEmpty().And.OnlyContain(r => r.Name.StartsWith("Po", StringComparison.Ordinal));
        adoption.Repos.Should().OnlyContain(r => r.Checks.Count == 6);
        adoption.Repos.Select(r => r.Class).Should().OnlyContain(c => new[]
        {
            GlobalAdoptionClass.Native, GlobalAdoptionClass.Adopting, GlobalAdoptionClass.ConsumerOnly,
            GlobalAdoptionClass.NotStarted, GlobalAdoptionClass.NoRl,
        }.Contains(c));
        adoption.Summary.RlRepos.Should().Be(adoption.Repos.Count(r => r.Class != GlobalAdoptionClass.NoRl), "rl_repos is a snake_case key");
        adoption.Summary.OnUnite.Should().Be(adoption.Repos.Count(r => r.OnUnite));
        adoption.Repos.SelectMany(r => r.Checks).Where(c => c.Ok).Should().OnlyContain(c => !string.IsNullOrEmpty(c.Evidence),
            "a passed check names the file it found");
    }

    [Fact]
    public void MissingFile_YieldsAnEmptyShape()
    {
        var adoption = StoreWith(null).LoadAdoption();

        adoption.Repos.Should().BeEmpty();
        adoption.Summary.Should().NotBeNull();
        adoption.Generated.Should().BeNull();
    }

    [Fact]
    public void CorruptFile_DegradesInsteadOfThrowing()
    {
        var adoption = StoreWith("{ \"repos\": [ { \"name\": ").LoadAdoption();

        adoption.Repos.Should().BeEmpty();
    }

    [Fact]
    public void NullFields_AreFilledBackInAndNamelessRowsDropped()
    {
        var adoption = StoreWith("""
            {
              "rules": null, "summary": null,
              "checks": [ { "id": "lock", "label": null }, null, { "id": "" } ],
              "repos": [
                { "name": "PoX", "class": null, "reason": null, "brains": null,
                  "checks": [ { "id": "lock", "label": null, "evidence": null, "extra": null, "detail": null }, null, { "id": null } ] },
                { "name": null },
                null
              ]
            }
            """).LoadAdoption();

        adoption.Rules.Should().BeEmpty();
        adoption.Summary.Should().NotBeNull();
        adoption.Checks.Should().ContainSingle().Which.Label.Should().Be("lock");
        var repo = adoption.Repos.Should().ContainSingle().Subject;
        repo.Class.Should().Be(GlobalAdoptionClass.NotStarted);
        repo.Reason.Should().BeEmpty();
        repo.Brains.Should().NotBeNull();
        var check = repo.Checks.Should().ContainSingle().Subject;
        check.Label.Should().Be("lock");
        check.Extra.Should().BeEmpty();
        check.Detail.Should().BeEmpty();
        check.Evidence.Should().BeNull();
    }

    [Fact]
    public void Headline_AndBreakdown_CountOnlyClassesThatHaveRepos()
    {
        var summary = new GlobalAdoptionSummaryDto { RlRepos = 11, OnUnite = 2, UniteNative = 2, Adopting = 6, ConsumerOnly = 3, NoRl = 11 };

        GlobalAdoptionView.Headline(summary).Should().Be("2 of 11 RL repos on UNITE");
        GlobalAdoptionView.Breakdown(summary).Should().Be("2 native · 6 adopting · 3 consumer only (ML-Agents)");
        GlobalAdoptionView.Headline(new GlobalAdoptionSummaryDto { RlRepos = 1 }).Should().Be("0 of 1 RL repo on UNITE");
    }

    [Fact]
    public void RlRepos_LeaveOutNoRl()
    {
        var adoption = new GlobalAdoptionDto
        {
            Repos =
            [
                new() { Name = "PoA", Class = GlobalAdoptionClass.Native },
                new() { Name = "PoWeb", Class = GlobalAdoptionClass.NoRl },
                new() { Name = "PoMl", Class = GlobalAdoptionClass.ConsumerOnly },
            ],
        };

        GlobalAdoptionView.RlRepos(adoption).Select(r => r.Name).Should().Equal("PoA", "PoMl");
        GlobalAdoptionView.NoRlNames(adoption).Should().Equal("PoWeb");
    }

    [Theory]
    [InlineData(GlobalAdoptionClass.Native, StatusTone.Good)]
    [InlineData(GlobalAdoptionClass.Adopting, StatusTone.Info)]
    [InlineData(GlobalAdoptionClass.NotStarted, StatusTone.Warn)]
    [InlineData(GlobalAdoptionClass.ConsumerOnly, StatusTone.Muted)]
    public void ClassTone_MapsEachClass(string klass, StatusTone tone) =>
        GlobalAdoptionView.ClassTone(klass).Should().Be(tone);

    [Fact]
    public void Tick_StateMarkAndTitle_NameTheEvidence()
    {
        var ok = new GlobalAdoptionCheckDto
        {
            Label = "Runtime refusal",
            Part = "Part 3",
            Ok = true,
            Evidence = "Training/r1_guest.py",
            Extra = ["tests/test_r1_guest.py"],
            Detail = "refuses a sidecar mismatch; tested",
        };
        var missing = new GlobalAdoptionCheckDto { Label = "Lock file", Part = "Part 1", Detail = "no contracts.lock.json at the repo root" };
        var na = new GlobalAdoptionCheckDto { Label = "R24 line", Part = "Part 5", Applies = false };

        (GlobalAdoptionView.State(ok), GlobalAdoptionView.Mark(ok)).Should().Be(("ok", "✓"));
        (GlobalAdoptionView.State(missing), GlobalAdoptionView.Mark(missing)).Should().Be(("missing", "✗"));
        (GlobalAdoptionView.State(na), GlobalAdoptionView.Mark(na)).Should().Be(("na", "–"));
        GlobalAdoptionView.Title(ok).Should().Be(
            "Runtime refusal (Part 3): done. Training/r1_guest.py, test: tests/test_r1_guest.py. refuses a sidecar mismatch; tested");
        GlobalAdoptionView.Title(missing).Should().Contain("not yet. no file found.");
        GlobalAdoptionView.StateWord(na).Should().Be("does not apply");
    }
}
