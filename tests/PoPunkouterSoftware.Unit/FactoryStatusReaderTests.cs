using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Unit;

/// <summary>/global/factory (owner 2026-12-14): the status.json reader is tolerant. One grouped fact per behaviour (the Unit tier is capped at 100).</summary>
public sealed class FactoryStatusReaderTests
{
    private static string Sample => File.ReadAllText(RepoPaths.At("tests", "fixtures", "factory-status.json"));

    [Fact]
    public void ReadFile_MissingFileOrRoot_IsTheEmptyState_NotAnError()
    {
        var empty = Path.Combine(Path.GetTempPath(), "factory-none-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(empty);
        try
        {
            var missing = FactoryStatusReader.ReadFile(empty);
            missing.HasRun.Should().BeFalse();
            missing.Message.Should().Contain("has not run yet");
            FactoryStatusReader.ReadFile(null).HasRun.Should().BeFalse();
        }
        finally
        {
            Directory.Delete(empty, true);
        }
    }

    [Fact]
    public void Parse_TheContractSample_FillsEveryField()
    {
        var s = FactoryStatusReader.Parse(Sample);

        s.HasRun.Should().BeTrue();
        s.Message.Should().BeNull();
        s.Factory.Mode.Should().Be("training");
        s.Factory.NextCycleAt.Should().Be(new DateTimeOffset(2026, 12, 15, 3, 0, 0, TimeSpan.Zero));
        s.Budget.DayUsd.Should().Be(0.42);
        s.Budget.MonthCapUsd.Should().Be(30.0);
        var run = s.Training.Should().ContainSingle().Subject;
        (run.Iter, run.Iters, run.ElapsedS).Should().Be((1500L, 3000L, 3900d));
        s.Queue.Select(q => q.Id).Should().Equal("behaviour:unitree_r1_a5_walk_slow", "proposal:hold_centre", "behaviour:unitree_r1_a5_stand");
        (s.Queue[0].OwnerRank, s.Queue[0].Score, s.Queue[0].CanMove, s.Queue[2].CanMove).Should().Be((1, 8d, true, false));
        FactoryStatusReader.Parse("""{"queue":[{"behaviour":"old_one","importance":3}]}""").Queue.Single().Id.Should().Be("behaviour:old_one");
        var result = s.Results.Single();
        (result.CornersPassed, result.CornersTotal, result.Accepted, result.Verdict).Should().Be((8, 10, false, "retry"));
        result.Failing.Should().Equal("motor_weak", "push");
        result.Rehearsal.Select(r => (r.Stage, r.Passed)).Should().Equal(("gantry", true), ("low_gain", true), ("supported_floor", true), ("free", false));
        s.Recent.Single().Kind.Should().Be("finished");
        s.Proposals.Single().Score.Should().Be(7.5);
        var ask = s.Requests.Should().ContainSingle().Subject;
        (ask.Kind, ask.App, ask.IsOpen).Should().Be(("asset", "PoOlympicUnreal", true));
        FactoryStatusReader.Parse("""{"requests":[{"id":"d","kind":"decision","status":"done","answer":"yes","characters":["grandma"]}]}""").Requests.Single()
            .Should().Match<FactoryRequestDto>(r => r.Answer == "yes" && r.Characters.Count == 1 && r.Characters[0] == "grandma" && !r.IsOpen);
        ask.Accept.Should().Contain(".glb");
        ask.Spec.Should().Contain("UE5");
        ask.Submitted.Should().ContainSingle().Which.File.Should().Be("Grandma_draft.fbx");
        ask.Blocks.Should().Equal("unitree_r1_a5_sprint");
        s.Models.Single().Url.Should().StartWith("https://github.com/");
    }

    [Fact]
    public void Parse_BadOrOddJson_NeverThrows_AndSaysWhy()
    {
        var bad = FactoryStatusReader.Parse("{ not json");
        bad.HasRun.Should().BeFalse();
        bad.Message.Should().Contain("not valid JSON");

        FactoryStatusReader.Parse("[1,2]").HasRun.Should().BeFalse();

        // Wrong types and missing parts just become blanks.
        var odd = FactoryStatusReader.Parse("""{"factory": 5, "budget": {"day_usd": "x"}, "training": [7, {"iter": "a"}], "models": [{"url": "javascript:alert(1)"}]}""");
        odd.HasRun.Should().BeTrue();
        odd.Factory.Mode.Should().BeNull();
        odd.Budget.DayUsd.Should().BeNull();
        odd.Training.Should().ContainSingle().Which.Iter.Should().BeNull();
        odd.Models.Single().Url.Should().BeNull();
    }
}
