using PoPunkouterSoftware.Infrastructure;

namespace PoPunkouterSoftware.Unit;

/// <summary>/global/factory owner switches (owner 2026-12-15: everything from the website): pause and answers. Two grouped facts.</summary>
public sealed class FactoryControlsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 4, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PauseAndAnswers_RoundTrip_AndKeepEachOther()
    {
        var root = Path.Combine(Path.GetTempPath(), "factory-controls-" + Guid.NewGuid().ToString("N"));
        try
        {
            FactoryControls.Read(root).Paused.Should().BeFalse("no file means running");
            FactoryControls.SetPaused(root, true, Now);
            FactoryControls.SetAnswer(root, "decision-x", "PoBoxUnreal first", Now);
            var read = FactoryControls.Read(root);
            read.Paused.Should().BeTrue();
            read.Answers.Should().ContainKey("decision-x").WhoseValue.Should().Be("PoBoxUnreal first");

            FactoryControls.SetPaused(root, false, Now);
            FactoryControls.Read(root).Answers.Should().ContainKey("decision-x", "pausing never drops an answer");
            FactoryControls.IsCycleRunning(root, Now).Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Reader_ShowsTheOwnersSwitchesAtOnce()
    {
        var root = Path.Combine(Path.GetTempPath(), "factory-controls-" + Guid.NewGuid().ToString("N"));
        try
        {
            var status = Path.Combine(root, FactoryStatusReader.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(status)!);
            File.WriteAllText(status, """
                {"version": 1, "generated_at": "2026-12-15T03:00:00Z", "factory": {"mode": "idle"},
                 "requests": [{"id": "decision-x", "kind": "decision", "title": "Which app first?", "status": "open"}]}
                """);
            FactoryControls.SetPaused(root, true, Now);
            FactoryControls.SetAnswer(root, "decision-x", "PoBoxUnreal", Now);

            var read = FactoryStatusReader.ReadFile(root);
            read.Factory.Paused.Should().BeTrue();
            var ask = read.Requests.Single();
            ask.IsOpen.Should().BeFalse();
            ask.Answer.Should().Be("PoBoxUnreal");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
