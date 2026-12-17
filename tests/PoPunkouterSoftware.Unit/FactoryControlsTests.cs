using PoPunkouterSoftware.Infrastructure;

namespace PoPunkouterSoftware.Unit;

/// <summary>/global/factory owner switches (owner 2026-12-15: everything from the website): pause and answers, and the check a behaviour change starts. Grouped facts.</summary>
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

            var status = Path.Combine(root, FactoryStatusReader.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(status)!);
            File.WriteAllText(status, """
                {"version": 1, "generated_at": "2026-12-15T03:00:00Z", "factory": {"mode": "idle"},
                 "requests": [{"id": "decision-x", "kind": "decision", "title": "Which app first?", "status": "open"}]}
                """);
            FactoryControls.SetPaused(root, true, Now);
            FactoryControls.SetAnswer(root, "decision-x", "PoBoxUnreal", Now);

            var read2 = FactoryStatusReader.ReadFile(root);
            read2.Factory.Paused.Should().BeTrue();
            read2.Factory.Mode.Should().Be("paused");
            var ask = read2.Requests.Single();
            ask.IsOpen.Should().BeFalse();
            ask.Answer.Should().Be("PoBoxUnreal");

            FactoryControls.SetPaused(root, false, Now);
            File.WriteAllText(status, """
                {"version": 1, "generated_at": "2026-12-15T03:00:00Z", "factory": {"enabled": true, "mode": "paused"},
                 "queue": [{"id": "proposal:a"}, {"id": "proposal:b"}]}
                """);
            FactoryPriorities.Save(root, ["proposal:b"], Now);
            var resumed = FactoryStatusReader.ReadFile(root);
            resumed.Factory.Mode.Should().Be("idle");
            resumed.Queue.Select(q => (q.Id, q.OwnerRank)).Should().Equal(("proposal:b", 1), ("proposal:a", (int?)null));

            // EnqueueFront puts a newly requested behaviour at #1 without dropping existing priorities, and FactoryStatusReader surfaces it immediately.
            FactoryPriorities.EnqueueFront(root, "behaviour:armchair_run", Now, "armchair: run forward")?.Order.Should().Equal("behaviour:armchair_run", "proposal:b");
            FactoryPriorities.EnqueueFront(root, "behaviour:armchair_run", Now, "armchair: run forward")?.Order.Should().Equal("behaviour:armchair_run", "proposal:b");
            var queuedView = FactoryStatusReader.ReadFile(root);
            queuedView.Queue.First().Id.Should().Be("behaviour:armchair_run");
            queuedView.Queue.First().Title.Should().Be("armchair: run forward");
            queuedView.Queue.First().CanMove.Should().BeTrue();

            // Hold (owner, 2026-12-16) shows at once and never drops the other switches; Resume puts it back in line.
            FactoryControls.SetHeld(root, "proposal:a", true, Now);
            FactoryControls.SetHeld(root, "proposal:a", true, Now);
            FactoryControls.Read(root).Held.Should().Equal("proposal:a");
            FactoryControls.Read(root).Answers.Should().ContainKey("decision-x");
            FactoryStatusReader.ReadFile(root).Queue.Single(q => q.Id == "proposal:a").Should()
                .Match<PoPunkouterSoftware.Shared.FactoryQueueDto>(q => q.IsHeld && q.CanMove && q.StartsAt == null);
            FactoryControls.SetHeld(root, "proposal:a", false, Now);
            FactoryControls.Read(root).Held.Should().BeEmpty();
            FactoryStatusReader.ReadFile(root).Queue.Single(q => q.Id == "proposal:a").Status.Should().NotBe("held");

            // Centralized charter additions (requests) persist and overlay onto FactoryStatusReader immediately.
            var charterPath = FactoryCharter.PathIn(root);
            Directory.CreateDirectory(Path.GetDirectoryName(charterPath)!);
            File.WriteAllText(charterPath, """{"mesh_spec":"FBX/GLB","requests":[],"proposals":[]}""");
            var (reqId, reqErr) = FactoryCharter.AddRequest(root, new PoPunkouterSoftware.Shared.FactoryAddRequestDto { Kind = "asset", Title = "Ninja", App = "PoBoxUnreal" }, Now);
            reqErr.Should().BeEmpty();
            reqId.Should().Be("mesh-ninja");
            var overlaid = FactoryStatusReader.ReadFile(root);
            overlaid.Requests.Should().Contain(r => r.Id == "mesh-ninja" && r.IsOpen);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// A behaviour change checks at once when idle; while a check runs it waits, then makes ONE more check (the running
    /// one may have read the behaviours before the change), however many changes came in meanwhile.
    /// </summary>
    [Fact]
    public async Task CheckQueue_ChecksAtOnce_OrOnceMoreAfterTheRunningCheck()
    {
        var starts = 0;
        var busy = false;
        TaskCompletionSource? running = null;
        Task? Start()
        {
            starts++;
            busy = true;
            running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return running.Task.ContinueWith(_ => busy = false, TaskScheduler.Default);
        }

        var queue = new FactoryCheckQueue(() => busy, Start, TimeProvider.System, TimeSpan.FromMilliseconds(5));
        var first = queue.RequestAsync();
        starts.Should().Be(1, "an idle factory checks at once");

        // Three more changes while that check runs: one more check after it, not three.
        await Task.WhenAll(queue.RequestAsync(), queue.RequestAsync(), queue.RequestAsync());
        starts.Should().Be(1);
        running!.SetResult();
        await WaitUntil(() => starts == 2);
        running!.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        starts.Should().Be(2);

        // The scheduled task's cycle holds the lock: the request waits for it.
        busy = true;
        var waiting = queue.RequestAsync();
        await Task.Delay(50);
        starts.Should().Be(2, "never while another cycle runs");
        busy = false;
        await WaitUntil(() => starts == 3);
        running!.SetResult();
        await waiting.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task WaitUntil(Func<bool> done)
    {
        for (var i = 0; i < 400 && !done(); i++)
            await Task.Delay(5);
        done().Should().BeTrue();
    }
}
