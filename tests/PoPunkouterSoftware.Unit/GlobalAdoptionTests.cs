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

    private static string SnapshotDir() => RepoPaths.GlobalSnapshot;

    private GlobalDataStore StoreWith(string? adoptionJson)
    {
        var dir = Path.Combine(Path.GetTempPath(), "po-global-adoption", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        if (adoptionJson is not null)
            File.WriteAllText(Path.Combine(dir, "unite_adoption.json"), adoptionJson);

        return new GlobalDataStore(dir);
    }

    private static void CommittedSnapshot_ReadsEveryRepoWithItsChecks()
    {
        var adoption = new GlobalDataStore(SnapshotDir()).LoadAdoption();

        adoption.Generated.Should().NotBeNull();
        adoption.Checks.Select(c => c.Id).Should().Equal("lock", "loader", "export_guard", "runtime_refusal", "legacy_registry", "r24_line");
        adoption.Repos.Should().NotBeEmpty().And.OnlyContain(r => r.Name.StartsWith("Po", StringComparison.Ordinal));
        adoption.Repos.Should().OnlyContain(r => r.Checks.Count == 6);
        adoption.Repos.Select(r => r.Class).Should().OnlyContain(c => new[]
        {
            GlobalAdoptionClass.Native, GlobalAdoptionClass.Adopting, GlobalAdoptionClass.ConsumerOnly,
            GlobalAdoptionClass.OutOfScope, GlobalAdoptionClass.NotStarted, GlobalAdoptionClass.NoRl,
        }.Contains(c));
        adoption.Summary.RlRepos.Should().Be(
            adoption.Repos.Count(r => r.Class is not GlobalAdoptionClass.NoRl and not GlobalAdoptionClass.OutOfScope),
            "rl_repos counts only UNITE-scoped repos (Unreal apps and PoRobotTrain)");
        adoption.Repos.Where(r => r.Name is "PoSumo" or "PoFootball" or "PoSoccer")
            .Should().OnlyContain(r => r.Class == GlobalAdoptionClass.OutOfScope && r.Applicable == 0 && !r.OnUnite,
                "Unity apps are not supported by UNITE");
        adoption.Summary.OnUnite.Should().Be(adoption.Repos.Count(r => r.OnUnite));
        adoption.Repos.SelectMany(r => r.Checks).Where(c => c.Ok).Should().OnlyContain(c => !string.IsNullOrEmpty(c.Evidence),
            "a passed check names the file it found");
    }

    private void MissingFile_YieldsAnEmptyShape()
    {
        var adoption = StoreWith(null).LoadAdoption();

        adoption.Repos.Should().BeEmpty();
        adoption.Summary.Should().NotBeNull();
        adoption.Generated.Should().BeNull();
    }

    private void CorruptFile_DegradesInsteadOfThrowing()
    {
        var adoption = StoreWith("{ \"repos\": [ { \"name\": ").LoadAdoption();

        adoption.Repos.Should().BeEmpty();
    }

    private void NullFields_AreFilledBackInAndNamelessRowsDropped()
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

    private static void Headline_AndBreakdown_CountOnlyClassesThatHaveRepos()
    {
        var summary = new GlobalAdoptionSummaryDto { RlRepos = 11, OnUnite = 2, UniteNative = 2, Adopting = 6, ConsumerOnly = 3, NoRl = 11 };

        GlobalAdoptionView.Headline(summary).Should().Be("2 of 11 RL repos on UNITE");
        GlobalAdoptionView.Breakdown(summary).Should().Be("2 native · 6 adopting · 3 consumer only (ML-Agents)");
        GlobalAdoptionView.Headline(new GlobalAdoptionSummaryDto { RlRepos = 1 }).Should().Be("0 of 1 RL repo on UNITE");
    }

    private static void RlRepos_LeaveOutNoRlAndOutOfScope()
    {
        var adoption = new GlobalAdoptionDto
        {
            Repos =
            [
                new() { Name = "PoAUnreal", Class = GlobalAdoptionClass.Native },
                new() { Name = "PoWeb", Class = GlobalAdoptionClass.NoRl },
                new() { Name = "PoSumo", Class = GlobalAdoptionClass.OutOfScope },
            ],
        };

        GlobalAdoptionView.RlRepos(adoption).Select(r => r.Name).Should().Equal("PoAUnreal");
        GlobalAdoptionView.OutOfScopeNames(adoption).Should().Equal("PoSumo");
        GlobalAdoptionView.NoRlNames(adoption).Should().Equal("PoWeb");
    }

    private static void ClassTone_MapsEachClass(string klass, StatusTone tone) =>
        GlobalAdoptionView.ClassTone(klass).Should().Be(tone);

    private static void Tick_StateMarkAndTitle_NameTheEvidence()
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

    [Fact]
    public void GlobalAdoptionTests_Group01()
    {
        Step.Run("CommittedSnapshot_ReadsEveryRepoWithItsChecks", () => CommittedSnapshot_ReadsEveryRepoWithItsChecks());
        Step.Run("MissingFile_YieldsAnEmptyShape", () => MissingFile_YieldsAnEmptyShape());
        Step.Run("CorruptFile_DegradesInsteadOfThrowing", () => CorruptFile_DegradesInsteadOfThrowing());
    }

    [Fact]
    public void GlobalAdoptionTests_Group02()
    {
        Step.Run("NullFields_AreFilledBackInAndNamelessRowsDropped", () => NullFields_AreFilledBackInAndNamelessRowsDropped());
        Step.Run("Headline_AndBreakdown_CountOnlyClassesThatHaveRepos", () => Headline_AndBreakdown_CountOnlyClassesThatHaveRepos());
        Step.Run("RlRepos_LeaveOutNoRlAndOutOfScope", () => RlRepos_LeaveOutNoRlAndOutOfScope());
    }

    [Fact]
    public void GlobalAdoptionTests_Group03()
    {
        Step.Run("ClassTone_MapsEachClass", () => ClassTone_MapsEachClass(GlobalAdoptionClass.Native, StatusTone.Good));
        Step.Run("ClassTone_MapsEachClass", () => ClassTone_MapsEachClass(GlobalAdoptionClass.Adopting, StatusTone.Info));
        Step.Run("ClassTone_MapsEachClass", () => ClassTone_MapsEachClass(GlobalAdoptionClass.NotStarted, StatusTone.Warn));
        Step.Run("ClassTone_MapsEachClass", () => ClassTone_MapsEachClass(GlobalAdoptionClass.OutOfScope, StatusTone.Muted));
        Step.Run("Tick_StateMarkAndTitle_NameTheEvidence", () => Tick_StateMarkAndTitle_NameTheEvidence());
    }

}
