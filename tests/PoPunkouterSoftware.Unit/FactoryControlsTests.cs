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
            FactoryControls.Read(root).AutoCreate.Should().BeTrue("auto-create defaults to on");
            FactoryControls.SetPaused(root, true, Now);
            FactoryControls.SetAutoCreate(root, false, Now);
            FactoryControls.SetAnswer(root, "decision-x", "PoBoxUnreal first", Now);
            var read = FactoryControls.Read(root);
            read.Paused.Should().BeTrue();
            read.AutoCreate.Should().BeFalse();
            read.Answers.Should().ContainKey("decision-x").WhoseValue.Should().Be("PoBoxUnreal first");

            FactoryControls.SetPaused(root, false, Now);
            FactoryControls.Read(root).AutoCreate.Should().BeFalse("toggling queue processing keeps AutoCreate");
            FactoryControls.SetAutoCreate(root, true, Now);
            FactoryControls.Read(root).AutoCreate.Should().BeTrue();
            FactoryControls.Read(root).Answers.Should().ContainKey("decision-x", "pausing never drops an answer");
            FactoryControls.IsCycleRunning(root, Now).Should().BeFalse();

            // StopAll atomically pauses queue and disables AutoCreate; TryStopCycleProcess cleans a stale lock.
            FactoryControls.StopAll(root, Now);
            var stoppedAll = FactoryControls.Read(root);
            stoppedAll.Paused.Should().BeTrue();
            stoppedAll.AutoCreate.Should().BeFalse();
            FactoryControls.StartGo(root, Now);
            var startedGo = FactoryControls.Read(root);
            startedGo.Paused.Should().BeFalse();
            startedGo.AutoCreate.Should().BeTrue();
            var lockPath = Path.Combine(root, "scripts", "global", ".local", "unite_factory", "cycle.lock");
            Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
            File.WriteAllText(lockPath, "99999999");
            FactoryControls.TryStopCycleProcess(root).Should().BeFalse();
            File.Exists(lockPath).Should().BeFalse();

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
            FactoryPriorities.RemoveBehaviour(root, "armchair_run", "armchair", "run", Now)?.Order.Should().Equal("proposal:b");

            // Stale priorities.json entries for already-promoted results are not resurrected into the queue.
            var promotedStatus = FactoryStatusReader.Parse("""
                {"version": 1, "factory": {"mode": "idle", "enabled": true}, "queue": [],
                 "results": [{"run_id": "r1", "behaviour": "spider_stand", "verdict": "promote", "accepted": true}]}
                """);
            var stalePrio = new PoPunkouterSoftware.Shared.FactoryPrioritiesDto
            {
                Order = ["behaviour:spider_stand", "behaviour:other_walk"],
                UpdatedAt = Now,
            };
            FactoryStatusReader.ApplyCloudOverlay(promotedStatus, null, stalePrio, null);
            promotedStatus.Queue.Select(q => q.Id).Should().Equal("behaviour:other_walk");

            // ClearAllBehaviours empties queue & training, clears focus, and leaves factory stopped.
            File.WriteAllText(status, """
                {"version": 1, "generated_at": "2026-12-15T03:00:00Z",
                 "factory": {"mode": "training", "paused": false, "auto_create": true, "focus_model": "grandma", "focus_complete": 2},
                 "training": [{"run_id": "r1"}], "queue": [{"id": "behaviour:a"}]}
                """);
            FactoryControls.StopAll(root, Now);
            FactoryStatusReader.ClearAllBehaviours(root);
            var cleared = FactoryStatusReader.ReadFile(root);
            cleared.Queue.Should().BeEmpty();
            cleared.Training.Should().BeEmpty();
            cleared.Factory.FocusModel.Should().BeNull();
            cleared.Factory.FocusComplete.Should().Be(0);
            cleared.Factory.Paused.Should().BeTrue();
            cleared.Factory.AutoCreate.Should().BeFalse();
            cleared.Factory.Mode.Should().Be("paused");

            // Centralized charter additions (requests) persist and overlay onto FactoryStatusReader immediately.
            var charterPath = FactoryCharter.PathIn(root);
            Directory.CreateDirectory(Path.GetDirectoryName(charterPath)!);
            File.WriteAllText(charterPath, """{"mesh_spec":"FBX/GLB","requests":[],"proposals":[]}""");
            var (reqId, reqErr) = FactoryCharter.AddRequest(root, new PoPunkouterSoftware.Shared.FactoryAddRequestDto { Kind = "asset", Title = "Ninja", App = "PoBoxUnreal" }, Now);
            reqErr.Should().BeEmpty();
            reqId.Should().Be("mesh-ninja");
            var overlaid = FactoryStatusReader.ReadFile(root);
            overlaid.Requests.Should().Contain(r => r.Id == "mesh-ninja" && r.IsOpen);
            overlaid.Queue.Should().Contain(q => q.Id == "request:mesh-ninja" && q.Kind == "model" && q.CanMove);
            FactoryPriorities.Save(root, ["request:mesh-ninja", "behaviour:armchair_run"], Now);
            var reordered = FactoryStatusReader.ReadFile(root);
            reordered.Queue.First().Id.Should().Be("request:mesh-ninja");
            reordered.Queue.First().OwnerRank.Should().Be(1);

            // Cloud merge: field-wise latest-timestamp-wins (local/primary wins ties) and per-answer merge.
            var localNode = FactoryControls.ParseNode("""
                {
                  "paused": false, "paused_at": "2026-12-15T04:00:00Z",
                  "auto_create": false, "auto_create_at": "2026-12-15T05:00:00Z",
                  "devices": ["colab_gpu"], "devices_at": "2026-12-15T04:00:00Z",
                  "answers": {
                    "q1": { "text": "local-old", "at": "2026-12-15T03:00:00Z" },
                    "q2": { "text": "local-only" }
                  }
                }
                """);
            var cloudNode = FactoryControls.ParseNode("""
                {
                  "paused": true, "paused_at": "2026-12-15T06:00:00Z",
                  "auto_create": true, "auto_create_at": "2026-12-15T04:00:00Z",
                  "devices": ["gcp_gpu"], "devices_at": "2026-12-15T04:00:00Z",
                  "answers": {
                    "q1": { "text": "cloud-new", "at": "2026-12-15T05:00:00Z" },
                    "q3": { "text": "cloud-only", "at": "2026-12-15T05:00:00Z" }
                  }
                }
                """);
            var merged = FactoryControls.Merge(localNode, cloudNode);
            var mergedSnap = FactoryControls.Parse(merged);
            mergedSnap.Paused.Should().BeTrue("cloud paused_at is newer");
            mergedSnap.AutoCreate.Should().BeFalse("local auto_create_at is newer");
            mergedSnap.Devices.Should().Equal("colab_gpu");
            mergedSnap.Answers["q1"].Should().Be("cloud-new");
            mergedSnap.Answers["q2"].Should().Be("local-only");
            mergedSnap.Answers["q3"].Should().Be("cloud-only");

            // Cloud priorities reset tombstone keeps updated_at while parsing as no custom order.
            var tombstone = FactoryPriorities.Serialize([], Now.AddMinutes(10));
            var (tombDto, tombLabels) = FactoryPriorities.ParseWithLabels(tombstone);
            tombDto.Should().BeNull();
            tombLabels.Should().BeEmpty();
            FactoryPriorities.ReadUpdatedAt(tombstone).Should().Be(Now.AddMinutes(10));

            // FactoryStatusReader.Parse reads paused/auto_create from status.json; ApplyCloudOverlay applies partial controls cleanly.
            var parsedFromStatus = FactoryStatusReader.Parse("""
                {
                  "version": 1,
                  "factory": { "mode": "idle", "enabled": true, "paused": true, "auto_create": false, "focus_model": "grandma", "focus_complete": 3, "focus_target": 10 },
                  "queue": [{ "id": "behaviour:a" }, { "id": "behaviour:b" }],
                  "requests": [{ "id": "decision-y", "kind": "decision", "status": "open" }]
                }
                """);
            parsedFromStatus.Factory.Paused.Should().BeTrue();
            parsedFromStatus.Factory.AutoCreate.Should().BeFalse();
            parsedFromStatus.Factory.FocusModel.Should().Be("grandma");
            parsedFromStatus.Factory.FocusComplete.Should().Be(3);
            parsedFromStatus.Factory.FocusTarget.Should().Be(10);

            var partialCloud = FactoryControls.ParseNode("""{"auto_create": true}""");
            FactoryStatusReader.ApplyCloudOverlay(parsedFromStatus, partialCloud, null, null);
            parsedFromStatus.Factory.Paused.Should().BeTrue("partial cloud controls must not clobber status.json paused");
            parsedFromStatus.Factory.AutoCreate.Should().BeTrue();

            var fullCloud = FactoryControls.ParseNode("""
                {"paused": false, "auto_create": false, "answers": {"decision-y": {"text": "go", "at": "2026-12-15T06:00:00Z"}}}
                """);
            var cloudPrio = new PoPunkouterSoftware.Shared.FactoryPrioritiesDto { Order = ["behaviour:b"], UpdatedAt = Now };
            FactoryStatusReader.ApplyCloudOverlay(parsedFromStatus, fullCloud, cloudPrio, null);
            parsedFromStatus.Factory.Paused.Should().BeFalse();
            parsedFromStatus.Factory.AutoCreate.Should().BeFalse();
            parsedFromStatus.Requests.Single().Answer.Should().Be("go");
            parsedFromStatus.Requests.Single().IsOpen.Should().BeFalse();
            parsedFromStatus.Queue.Select(q => (q.Id, q.OwnerRank)).Should().Equal(("behaviour:b", 1), ("behaviour:a", (int?)null));

            // Cloud requests: BuildRequestEntry validates and produces IDs; ImportRequests merges idempotently; ApplyCloudOverlay surfaces them and check signal.
            var (_, _, badReqErrors) = FactoryCharter.BuildRequestEntry(new PoPunkouterSoftware.Shared.FactoryAddRequestDto { Kind = "asset", Title = "" }, [], Now);
            badReqErrors.Should().ContainKey("title");
            var (builtEntry, builtId, builtErrors) = FactoryCharter.BuildRequestEntry(
                new PoPunkouterSoftware.Shared.FactoryAddRequestDto { Kind = "asset", Title = "Robot", App = "PoBasketballUnreal" },
                [],
                Now);
            builtErrors.Should().BeEmpty();
            builtId.Should().Be("mesh-robot");
            builtEntry.Should().NotBeNull();
            var cloudReqs = new System.Text.Json.Nodes.JsonArray(builtEntry!.DeepClone());
            FactoryCharter.ImportRequests(root, cloudReqs).Should().Be(1);
            FactoryCharter.ImportRequests(root, cloudReqs).Should().Be(0, "importing the same cloud request twice is idempotent");
            FactoryCharter.RemoveRequest(root, "mesh-robot").Should().BeTrue();
            FactoryCharter.RemoveRequest(root, "mesh-robot").Should().BeFalse();

            var statusWithCloudReq = FactoryStatusReader.Parse("""
                {"version": 1, "factory": {"mode": "idle", "enabled": true, "last_cycle_at": "2026-12-15T03:00:00Z"}, "queue": [], "requests": []}
                """);
            FactoryStatusReader.ApplyCloudOverlay(statusWithCloudReq, null, null, null, cloudReqs, DateTimeOffset.UtcNow);
            statusWithCloudReq.Requests.Should().Contain(r => r.Id == "mesh-robot" && r.IsOpen);
            statusWithCloudReq.Queue.Should().Contain(q => q.Id == "request:mesh-robot" && q.Kind == "model");
            statusWithCloudReq.Factory.CycleRunning.Should().BeTrue("a recent cloud check request marks CycleRunning");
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
