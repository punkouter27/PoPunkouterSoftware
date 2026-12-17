using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit.Abstractions;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>Where one twin runs: the app on this PC (everything on the laptop) or the Azure site (everything in the cloud).</summary>
public sealed record UniteTwinHost(
    string Key,
    string BaseUrl,
    string BehaviourTitle,
    string TrainOn,
    string RunsOn,
    TimeSpan TrainDeadline,
    TimeSpan PollEvery,
    string? StorageStatePath)
{
    /// <summary>The one model UNITE has: the owner's Unitree R1. The twins never create, change or delete it.</summary>
    public const string ModelId = "unitree_r1_a5";

    /// <summary>
    /// Everything the twins create carries this in its id (behaviour, run and brain names derive from the title), and the
    /// cleanup refuses to touch a name without it: the R1 also holds the owner's real behaviours, runs and brains.
    /// </summary>
    public const string Marker = "e2e_test";

    /// <summary>The skill the twins train: one arm wave on the stand (a stationary skill, so the check needs no walking).</summary>
    public const string Skill = "arm_wave";

    public string BehaviourId => $"{ModelId}_{Marker}_twin_{Key}";
    public string BrainName => $"{BehaviourId}_v1";

    /// <summary>The app on this PC (scripts/e2e-unite-twins.ps1 starts it in the hermetic sandbox): fake sign-in, laptop training.</summary>
    public static UniteTwinHost Local => new(
        "local",
        (Environment.GetEnvironmentVariable("E2E_LOCAL_URL") ?? "http://localhost:8000").TrimEnd('/'),
        "E2E TEST twin local",
        "This laptop",
        "Laptop",
        TimeSpan.FromMinutes(25),
        TimeSpan.FromSeconds(10),
        StorageStatePath: null);

    /// <summary>
    /// The Azure site: a real Microsoft sign-in saved by <c>scripts/e2e-unite-twins.ps1 -Login</c>, Google Cloud training.
    /// Polls once a minute: the live site is on a small plan (AGENTS.md: keep live checks light).
    /// </summary>
    public static UniteTwinHost Azure => new(
        "azure",
        (Environment.GetEnvironmentVariable("E2E_AZURE_URL") ?? "https://app-popunkoutersoftware2.azurewebsites.net").TrimEnd('/'),
        "E2E TEST twin azure",
        "Google Cloud",
        "Google Cloud",
        TimeSpan.FromMinutes(60),
        TimeSpan.FromSeconds(60),
        AzureStatePath);

    /// <summary>The saved sign-in for the Azure twin (outside the repo: it holds a session cookie).</summary>
    public static string AzureStatePath =>
        Environment.GetEnvironmentVariable("E2E_AZURE_STATE") is { Length: > 0 } p
            ? p
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PoPunkouterSoftware", "e2e-azure-auth.json");

    public bool IsAzure => Key == "azure";

    /// <summary>The cleanup's safety rule: only a name the twins made is ever deleted.</summary>
    public static void AssertTestOwned(string name)
    {
        if (!name.Contains(Marker, StringComparison.Ordinal))
            throw new InvalidOperationException($"Refusing to delete '{name}': it does not carry the test marker '{Marker}'.");
    }
}

/// <summary>
/// Opt-in gate for one twin: runs only when <c>E2E_UNITE_TWIN</c> names it (set by <c>scripts/e2e-unite-twins.ps1</c>),
/// and only when its host can be used (the local app answers; the Azure sign-in was saved).
/// </summary>
public sealed class UniteTwinFactAttribute : FactAttribute
{
    public UniteTwinFactAttribute(string host)
    {
        var wanted = (Environment.GetEnvironmentVariable("E2E_UNITE_TWIN") ?? "").Split(',', StringSplitOptions.TrimEntries);
        if (!wanted.Contains(host, StringComparer.OrdinalIgnoreCase))
        {
            Skip = $"UNITE twin '{host}' is opt-in. Run: pwsh ./scripts/e2e-unite-twins.ps1 -{(host == "local" ? "Local" : "Azure")}";
            return;
        }

        if (host == "azure")
        {
            if (!File.Exists(UniteTwinHost.AzureStatePath))
                Skip = $"No saved Azure sign-in at {UniteTwinHost.AzureStatePath}. Run: pwsh ./scripts/e2e-unite-twins.ps1 -Login";
            return;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        try
        {
            if (!http.GetAsync($"{UniteTwinHost.Local.BaseUrl}/health/live").GetAwaiter().GetResult().IsSuccessStatusCode)
                Skip = $"No app is answering at {UniteTwinHost.Local.BaseUrl}/health/live. Run: pwsh ./scripts/e2e-unite-twins.ps1 -Local";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Skip = $"No app is answering at {UniteTwinHost.Local.BaseUrl}/health/live. Run: pwsh ./scripts/e2e-unite-twins.ps1 -Local";
        }
    }
}

/// <summary>
/// The UNITE twins: the same start-to-finish flow on each host, driven through Chrome on <c>/global/home</c> and
/// <c>/playground</c>, on the Unitree R1 (the only model; it is never created or deleted):
///   1. Add a behaviour on the R1 ("E2E TEST twin ...", the arm_wave skill).
///   2. Train it (Quick test): on the laptop (local twin) or on Google Cloud (Azure twin), until Finished.
///   3. Watch it in the 3D player, then Mark Complete (publish the brain).
///   4. Mark Complete adds it to The Playground; 4. Ship links there.
///   5. In The Playground: the link lands on the brain (spawned, selected), it loads without error and steps.
///   6. Clean up exactly what was made: the Playground copy, then the behaviour (with its runs and brain) by its own id.
/// The R1 also holds the owner's real behaviours, runs and brains, so every name carries the marker <c>e2e_test</c> and
/// nothing is ever deleted "for the model": no model delete, no wipe. Quick test training is too short to learn: the
/// twins prove the pipeline works on each host, not that the R1 is good at anything.
/// The local twin is meant to run in the hermetic sandbox (<c>UNITE_SANDBOX=1</c>, started by the script): behaviours
/// live in memory, brains in a temp folder, no Azure writes.
/// </summary>
public sealed class UniteTwinWorkflowTests(ITestOutputHelper output) : IAsyncLifetime
{
    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    private IPlaywright _pw = null!;
    private IBrowser _browser = null!;

    public async Task InitializeAsync()
    {
        _pw = await Playwright.CreateAsync();
        _browser = await _pw.Chromium.LaunchAsync(new()
        {
            Headless = Environment.GetEnvironmentVariable("HEADED") != "1",
            Channel = Environment.GetEnvironmentVariable("BROWSER_CHANNEL"),
        });
    }

    public async Task DisposeAsync()
    {
        await _browser.DisposeAsync();
        _pw.Dispose();
    }

    [UniteTwinFact("local")]
    [Trait("Category", "UniteTwin")]
    public Task LocalTwin_AllOnTheLaptop_AddTrainPublishAndPlayOnTheR1() => RunAsync(UniteTwinHost.Local);

    [UniteTwinFact("azure")]
    [Trait("Category", "UniteTwin")]
    public Task AzureTwin_AllInTheCloud_AddTrainPublishAndPlayOnTheR1() => RunAsync(UniteTwinHost.Azure);

    private async Task RunAsync(UniteTwinHost host)
    {
        var keepArtifacts = Environment.GetEnvironmentVariable("E2E_KEEP_ARTIFACTS") == "1";
        var sandboxDir = host.IsAzure ? null : Environment.GetEnvironmentVariable("E2E_SANDBOX_DIR");
        var shotRoot = Environment.GetEnvironmentVariable("E2E_SCREENSHOT_DIR");
        var shotDir = string.IsNullOrWhiteSpace(shotRoot) ? null : Path.Combine(shotRoot, host.Key);
        if (shotDir is not null)
            Directory.CreateDirectory(shotDir);
        var shotLog = new List<JsonObject>();
        var playgroundTrace = new System.Collections.Concurrent.ConcurrentQueue<string>();
        Log($"UNITE twin '{host.Key}' against {host.BaseUrl} (behaviour '{host.BehaviourTitle}' = {host.BehaviourId} on {UniteTwinHost.ModelId}, training on {host.TrainOn}).");

        await using var context = await _browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = 1440, Height = 1000 },
            StorageStatePath = host.StorageStatePath,
        });
        var page = await context.NewPageAsync();
        async Task CaptureAsync(string file, string title, string note)
        {
            if (shotDir is null)
                return;
            var full = Path.Combine(shotDir, file);
            await page.ScreenshotAsync(new() { Path = full, FullPage = false });
            shotLog.Add(new JsonObject
            {
                ["file"] = $"{host.Key}/{file}",
                ["title"] = title,
                ["note"] = note,
                ["atUtc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["url"] = page.Url,
            });
            File.WriteAllText(Path.Combine(shotDir, "steps.json"), new JsonArray(shotLog.Select(x => x.DeepClone()).ToArray()).ToJsonString(PrettyJson));
        }
        if (!host.IsAzure)
            await GlobalPlaywrightHelper.RouteFakeUserAsync(page, host.BaseUrl, stubRefreshHub: false);

        string? runId = null;
        string? brainName = null;
        var behaviourDeleted = false;
        Exception? guardException = null;
        var guard = PlaywrightErrorGuard.Watch(page, "/hubs/refresh");

        try
        {
            // ── 1. Add a behaviour on the R1 ── (page load 1 of 3 on Azure)
            Log("Step 1: Adding the test behaviour on the Unitree R1 on /global/home...");
            await page.GotoAsync($"{host.BaseUrl}/global/home", new() { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 120_000 });
            if (host.IsAzure && !page.Url.StartsWith(host.BaseUrl, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"The saved Azure sign-in has expired (landed on {page.Url}). Run: pwsh ./scripts/e2e-unite-twins.ps1 -Login");
            await page.GetByRole(AriaRole.Heading, new() { Name = "UNITE Home", Exact = true }).WaitForAsync(new() { Timeout = 60_000 });

            var hostbar = page.Locator(".global-hostbar");
            await hostbar.WaitForAsync(new() { Timeout = 30_000 });
            (await hostbar.GetAttributeAsync("data-env")).Should().Be(host.IsAzure ? "azure" : "local",
                "each twin must run on its own kind of host");
            if (!host.IsAzure)
            {
                sandboxDir.Should().NotBeNullOrWhiteSpace(
                    "the local twin must run in the hermetic sandbox so it writes nothing to Azure (use scripts/e2e-unite-twins.ps1 -Local)");
            }

            await RemoveLeftoversAsync(page, host);

            var modelCard = page.Locator($"article[aria-label='Robot model {UniteTwinHost.ModelId}']");
            await modelCard.WaitForAsync(new() { Timeout = 60_000 });
            await CaptureAsync("01-home-loaded.png", "1. UNITE Home loaded", $"Host={host.Key} ({host.BaseUrl}); the Unitree R1 is there, ready for a test behaviour.");

            await modelCard.Locator("button[aria-label^='Add behaviour for']").ClickAsync();
            var behForm = page.Locator("form.behaviour-form");
            await behForm.WaitForAsync(new() { Timeout = 15_000 });
            await behForm.Locator("input[name='bf-title']").FillAsync(host.BehaviourTitle);
            await behForm.Locator("textarea[name='bf-requirements']").FillAsync("Raise one arm and wave it on the stand. E2E TEST: a throwaway behaviour made by the UNITE twin test.");
            await behForm.Locator("textarea[name='bf-requirements']").BlurAsync();
            // The form only makes new, AI-generated skills (owner, 2026-12-16). This test trains a built-in one, so it checks
            // the form, leaves it unsaved, and adds its behaviour with the app's own API.
            (await behForm.Locator(".rz-dropdown").CountAsync()).Should().Be(0, "a new behaviour is always something new: there is no skill to pick");
            await behForm.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).ClickAsync();
            var addHeaders = new Dictionary<string, string> { ["X-Management-Request"] = "1" };
            if (!host.IsAzure)
                addHeaders["X-Fake-User"] = "browser-test";
            var added = await page.Context.APIRequest.PostAsync($"{host.BaseUrl}/api/global/behaviours", new()
            {
                Headers = addHeaders,
                DataObject = new
                {
                    id = host.BehaviourId,
                    creature = UniteTwinHost.ModelId,
                    skill = UniteTwinHost.Skill,
                    title = host.BehaviourTitle,
                    requirements = "Raise one arm and wave it on the stand. E2E TEST: a throwaway behaviour made by the UNITE twin test.",
                },
            });
            added.Ok.Should().BeTrue($"the test behaviour must be added (HTTP {added.Status})");
            await page.ReloadAsync(new() { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 120_000 });
            await modelCard.WaitForAsync(new() { Timeout = 60_000 });

            var inspector = page.Locator(".unite-wb__inspector");
            var behaviourRow = modelCard.Locator(".unite-child-grid tbody tr", new() { HasText = host.BehaviourTitle }).First;
            await behaviourRow.WaitForAsync(new() { Timeout = 20_000 });
            await behaviourRow.ClickAsync();
            var startSection = inspector.Locator(".training-start");
            await startSection.WaitForAsync(new() { Timeout = 30_000 });
            await CaptureAsync("02-behaviour-added.png", "2. Behaviour created & Train tab open", $"Created '{host.BehaviourTitle}' ({UniteTwinHost.Skill}) for {UniteTwinHost.ModelId}; ready to train on {host.TrainOn}.");

            // ── 2. Train on this host's target (Quick test) ──
            Log($"Step 2: Quick-test training on {host.TrainOn}...");
            await startSection.Locator(".rz-radiobutton-label", new() { HasText = host.TrainOn }).ClickAsync();
            await startSection.Locator("label[for='tp-quick']").ClickAsync();
            var startBtn = startSection.Locator(".behaviour-actions").First.Locator("button").First;
            Log($"  Clicking '{(await startBtn.InnerTextAsync()).Trim()}'...");
            await startBtn.ClickAsync();

            var runningSection = inspector.Locator(".training-now");
            await runningSection.WaitForAsync(new() { Timeout = 90_000 });
            (await runningSection.InnerTextAsync()).Should().Contain($"on {host.RunsOn}", "the run must be on this twin's target");
            runId = (await runningSection.Locator(".global-mono").First.InnerTextAsync()).Trim();
            runId.Should().NotBeNullOrWhiteSpace();
            runId.Should().Contain(UniteTwinHost.Marker, "the run is named after the test behaviour");
            Log($"  Training: runId={runId}");
            await CaptureAsync("03-training-running.png", "3. Training running", $"Run {runId} actively training on {host.RunsOn} (Quick test).");

            await WaitForRunFinishedAsync(page, modelCard, runId, host);
            await CaptureAsync("04-training-finished.png", "4. Training finished & candidate ingested", $"Run {runId} finished and its candidate brain was ingested with 10-corner results.");

            // ── 3. Watch it in 3D, then Mark Complete ──
            Log("Step 3: Watching in 3D and Marking Complete...");
            var finishedRow = modelCard.Locator(".unite-child-grid tbody tr", new() { HasText = host.BehaviourTitle }).First;
            await finishedRow.GetByRole(AriaRole.Button, new() { Name = "Watch 3D" }).ClickAsync();
            // Watch 3D opens the centred viewer (UniteWatch3DModal): the player and Mark Complete are in it.
            var watch = page.Locator(".uwm");
            await watch.Locator("canvas.ul-canvas").WaitForAsync(new() { Timeout = 90_000 });
            var simTime = await WaitForSimTimeAsync(watch.Locator(".ul-hud-clock"), minSeconds: 0.25, timeoutSeconds: 60);
            Log($"  3D player running: t = {simTime.ToString("0.00", CultureInfo.InvariantCulture)} s");
            simTime.Should().BeGreaterThanOrEqualTo(0.25);
            await CaptureAsync("05-watch-3d-eval.png", "5. Live 3D WASM + ONNX playback", $"Browser MuJoCo WASM + ONNX player running at t = {simTime.ToString("0.00", CultureInfo.InvariantCulture)} s.");

            var markComplete = watch.GetByRole(AriaRole.Button, new() { Name = "Mark Complete", Exact = true });
            await markComplete.WaitForAsync(new() { Timeout = 15_000 });
            await markComplete.ClickAsync();
            // The viewer closes and 4. Ship opens in the inspector on the same row, which now carries its Complete brain (the
            // cloud publish fetches the run from the bucket first).
            await inspector.GetByRole(AriaRole.Heading, new() { Name = "Copy to apps", Exact = true })
                .WaitForAsync(new() { Timeout = 600_000 });
            brainName = (await inspector.Locator(".ui-ship-brain").First.InnerTextAsync()).Trim();
            brainName.Should().Be(host.BrainName, "Mark Complete names the brain after the test behaviour");
            Log($"  Marked Complete: {brainName}");
            await CaptureAsync("06-published-ship.png", "6. Marked Complete", $"{brainName} is in the brain store; 4. Ship is open on the same row.");
            if (sandboxDir is not null)
            {
                File.ReadAllText(Path.Combine(sandboxDir, "brains.json")).Should().Contain(brainName,
                    "in the sandbox the brain goes to the sandbox index, never to the shared store");
            }

            // ── 4. Mark Complete put it in The Playground by itself: one link from 4. Ship ──
            Log("Step 4: Following 'Watch it in The Playground'...");
            var watchLink = inspector.Locator($"a[href='/playground?brain={Uri.EscapeDataString(brainName)}']").First;
            await watchLink.WaitForAsync(new() { Timeout = 60_000 });
            await CaptureAsync("07-in-playground.png", "7. In The Playground after Mark Complete", $"{brainName} and the Unitree R1 were added to The Playground by Mark Complete.");

            // ── 5. The Playground: the link lands on the brain, spawned and followed; it loads and steps ──
            Log("Step 5: Checking the R1 in The Playground...");
            await watchLink.ClickAsync();
            await page.GetByRole(AriaRole.Heading, new() { Name = "The Playground", Exact = true }).WaitForAsync(new() { Timeout = 120_000 });
            await page.Locator("canvas.pg-canvas").WaitForAsync(new() { Timeout = 60_000 });
            var brainRow = page.Locator(".pg-brain-row", new() { HasText = brainName }).First;
            await brainRow.WaitForAsync(new() { Timeout = 60_000 });
            await Assertions.Expect(brainRow).ToHaveClassAsync(new Regex("is-selected"), new() { Timeout = 60_000 });

            // Trace what the Playground worker fetches and logs (its console reaches the page's), with timings.
            var traceClock = Stopwatch.StartNew();
            string Stamp() => $"{traceClock.Elapsed.TotalSeconds,6:0.0}s";
            static bool IsPlaygroundUrl(string url) =>
                url.Contains("/api/global/playground", StringComparison.Ordinal) || url.Contains("/lib/unite/", StringComparison.Ordinal)
                || url.Contains("/js/unite/", StringComparison.Ordinal);
            page.Console += (_, msg) => playgroundTrace.Enqueue($"{Stamp()} console.{msg.Type}: {msg.Text}");
            page.Worker += (_, w) => playgroundTrace.Enqueue($"{Stamp()} worker started: {w.Url}");
            page.Request += (_, r) => { if (IsPlaygroundUrl(r.Url)) playgroundTrace.Enqueue($"{Stamp()} → {r.Method} {r.Url}"); };
            page.RequestFinished += (_, r) =>
            {
                if (IsPlaygroundUrl(r.Url))
                    playgroundTrace.Enqueue($"{Stamp()} ✓ {r.Url} ({r.Timing.ResponseEnd:0} ms)");
            };
            page.RequestFailed += (_, r) => playgroundTrace.Enqueue($"{Stamp()} ✗ {r.Url}: {r.Failure}");
            page.Response += (_, r) => { if (r.Status >= 400) playgroundTrace.Enqueue($"{Stamp()} HTTP {r.Status}: {r.Url}"); };

            var spawn = page.Locator($"button[aria-label='Spawn {brainName} in Playground']:not([disabled])");
            var remove = page.Locator($"button[aria-label='Remove {brainName} in Playground']");
            await spawn.Or(remove).First.WaitForAsync(new() { Timeout = 30_000 });
            if (await remove.CountAsync() == 0)
                await spawn.ClickAsync();
            await remove.WaitForAsync(new() { Timeout = 30_000 });

            PlaygroundWatch watched;
            try
            {
                watched = await WatchPlaygroundAgentAsync(page, brainRow, TimeSpan.FromSeconds(90));
            }
            catch (Exception)
            {
                // The Playground once hung on "Loading" with no error (2026-12-11): say what it fetched and logged.
                var tel = brainRow.Locator(".pg-brain-tel");
                var telText = await tel.CountAsync() > 0 ? (await tel.InnerTextAsync()).Replace('\n', ' ') : "(no telemetry)";
                Log($"  Playground row: {telText}");
                Log($"  Playground trace ({playgroundTrace.Count} lines, last 60):");
                foreach (var line in playgroundTrace.ToArray().TakeLast(60))
                    Log($"    {line}");
                var failShot = Path.Combine(shotDir ?? Path.GetTempPath(), $"{host.Key}-playground-fail.png");
                await page.ScreenshotAsync(new() { Path = failShot, FullPage = false });
                Log($"  Screenshot: {failShot}");
                throw;
            }

            Log($"  The R1 is live in The Playground: {watched.Describe()}.");
            await CaptureAsync("08-playground-live.png", "8. Live & stepping in The Playground", $"{brainName} spawned: {watched.Describe()}.");
            watched.Steps.Should().BeTrue("the spawned brain must step the R1 in The Playground (its readout or its picture changes)");

            // Delete the Playground copy in the UI: it removes this brain's copy, and the R1's only when no other copied brain uses it.
            var deleteCopy = page.Locator($"button[aria-label='Delete {brainName} from The Playground']");
            if (!keepArtifacts)
            {
                await deleteCopy.ClickAsync();
                await brainRow.WaitForAsync(new() { State = WaitForSelectorState.Detached, Timeout = 60_000 });
                Log("  Deleted the Playground copy in the UI.");
            }

            // ── 6. Delete the behaviour in the UI ── (page load 3 of 3 on Azure)
            if (!keepArtifacts)
            {
                Log("Step 6: Deleting the test behaviour on /global/home...");
                await DeleteBehaviourViaUiAsync(page, host);
                behaviourDeleted = true;
                await CaptureAsync("09-cleanup-done.png", "9. Cleanup verified", $"Deleted {host.BehaviourId}, its run and its Playground copy via the UI; the R1 is untouched.");
            }
        }
        finally
        {
            try
            {
                await guard.DisposeAsync();
            }
            catch (Exception ex)
            {
                guardException = ex;
            }
            finally
            {
                if (!keepArtifacts)
                {
                    if (!behaviourDeleted)
                    {
                        try
                        {
                            Log("The run stopped early: deleting the test behaviour on /global/home...");
                            await DeleteBehaviourViaUiAsync(page, host);
                        }
                        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
                        {
                            Log($"  Could not delete the behaviour in the UI: {ex.Message}");
                        }
                    }

                    try
                    {
                        await RemoveLeftoversAsync(page, host);
                    }
                    catch (Exception ex)
                    {
                        Log($"  Could not clean up with the API either: {ex.Message}");
                    }
                }

                await page.CloseAsync();
                if (!keepArtifacts)
                    CleanUp(host);
                else
                    Log($"Kept for inspection: behaviour {host.BehaviourId}, run {runId ?? "(none)"}, brain {brainName ?? "(none)"}.");
            }
        }

        if (guardException is not null)
            ExceptionDispatchInfo.Capture(guardException).Throw();
    }

    private async Task WaitForRunFinishedAsync(IPage page, ILocator modelCard, string runId, UniteTwinHost host)
    {
        var deadline = DateTimeOffset.UtcNow + host.TrainDeadline;
        var last = "";
        while (DateTimeOffset.UtcNow < deadline)
        {
            var runRow = modelCard.Locator($".unite-child-grid tbody tr:has([data-run-id='{runId}'])").First;
            var behRow = modelCard.Locator(".unite-child-grid tbody tr", new() { HasText = host.BehaviourTitle }).First;
            if (await runRow.CountAsync() > 0)
            {
                var rowText = (await runRow.InnerTextAsync()).Replace('\n', ' ').Trim();
                if (rowText != last)
                    Log($"  [{DateTimeOffset.UtcNow:HH:mm:ss}] {rowText}");
                last = rowText;
                if ((rowText.Contains("Finished", StringComparison.OrdinalIgnoreCase)
                     || rowText.Contains("No pass", StringComparison.OrdinalIgnoreCase))
                    && await runRow.GetByRole(AriaRole.Button, new() { Name = "Watch 3D" }).CountAsync() > 0)
                    return;
                if (rowText.Contains("Failed", StringComparison.OrdinalIgnoreCase) || rowText.Contains("Stopped", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Training did not finish cleanly: {rowText}");
            }
            else if (await behRow.CountAsync() > 0)
            {
                // Completed runs collapse under their Behaviour row by default; once the behaviour gets Watch 3D, the run finished.
                var behText = (await behRow.InnerTextAsync()).Replace('\n', ' ').Trim();
                if (behText != last)
                    Log($"  [{DateTimeOffset.UtcNow:HH:mm:ss}] {behText}");
                last = behText;
                if (!behText.Contains("Training now", StringComparison.OrdinalIgnoreCase)
                    && await behRow.GetByRole(AriaRole.Button, new() { Name = "Watch 3D" }).CountAsync() > 0)
                    return;
            }

            await Task.Delay(host.PollEvery);
            var refresh = page.Locator(".unite-home-head-actions").GetByRole(AriaRole.Button, new() { Name = "Refresh" });
            // Refresh shows only while the live connection is down; otherwise the page updates itself.
            if (await refresh.CountAsync() > 0 && await refresh.IsEnabledAsync())
                await refresh.ClickAsync();
        }

        throw new TimeoutException($"Run {runId} did not finish within {host.TrainDeadline.TotalMinutes:0} min (last: {last}).");
    }

    private sealed record PlaygroundWatch(bool Steps, double MaxSpeed, int DistinctReadouts, bool PictureChanged, string Ready)
    {
        public string Describe() =>
            $"ready ({Ready}), {DistinctReadouts} distinct readout(s), picture {(PictureChanged ? "changed" : "unchanged")}, top speed {MaxSpeed.ToString("0.00", CultureInfo.InvariantCulture)} m/s";
    }

    /// <summary>
    /// Watches the agent's live telemetry: it must load without error. "Steps" is shown by the readout changing or by the
    /// 3D picture changing between two shots (a still, upright R1 reads 0.00 m/s, so speed alone proves nothing).
    /// </summary>
    private async Task<PlaygroundWatch> WatchPlaygroundAgentAsync(IPage page, ILocator brainRow, TimeSpan watchFor)
    {
        var end = DateTimeOffset.UtcNow + watchFor;
        var readySince = DateTimeOffset.MaxValue;
        string? ready = null;
        double max = 0;
        var readouts = new HashSet<string>(StringComparer.Ordinal);
        var tel = brainRow.Locator(".pg-brain-tel");
        var canvas = page.Locator("canvas.pg-canvas");
        string? firstPicture = null;
        var pictureChanged = false;
        while (DateTimeOffset.UtcNow < end)
        {
            if (await tel.CountAsync() > 0)
            {
                var text = (await tel.InnerTextAsync()).Replace('\n', ' ').Trim();
                if (text.Contains("Error", StringComparison.Ordinal))
                    throw new InvalidOperationException($"The Playground could not run the brain: {text}");
                var m = Regex.Match(text, @"([0-9]+(?:\.[0-9]+)?)\s*m/s");
                if (!text.Contains("Loading", StringComparison.Ordinal) && m.Success)
                {
                    if (ready is null)
                    {
                        ready = text;
                        readySince = DateTimeOffset.UtcNow;
                        Log($"  Agent ready: {text}");
                    }

                    readouts.Add(text);
                    max = Math.Max(max, double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
                    var picture = Convert.ToHexString(SHA256.HashData(await canvas.ScreenshotAsync()));
                    firstPicture ??= picture;
                    pictureChanged |= picture != firstPicture;
                    if (DateTimeOffset.UtcNow - readySince > TimeSpan.FromSeconds(15))
                        break;
                }
            }

            await Task.Delay(500);
        }

        ready.Should().NotBeNull("the spawned brain must finish loading in The Playground");
        return new PlaygroundWatch(readouts.Count > 1 || pictureChanged, max, readouts.Count, pictureChanged, ready!);
    }

    /// <summary>
    /// Removes what an earlier (or this, stopped) run left, with the app's own API and only by exact id: the test behaviour
    /// (Stop, then Delete: its runs, files and brain go with it) and the test brain's Playground copy. Never a model
    /// delete and never a wipe: the R1 holds the owner's real behaviours, runs and brains.
    /// </summary>
    private async Task RemoveLeftoversAsync(IPage page, UniteTwinHost host)
    {
        UniteTwinHost.AssertTestOwned(host.BehaviourId);
        UniteTwinHost.AssertTestOwned(host.BrainName);
        var headers = new Dictionary<string, string> { ["X-Management-Request"] = "1" };
        if (!host.IsAzure)
            headers["X-Fake-User"] = "browser-test";
        var api = page.Context.APIRequest;

        var list = await api.GetAsync($"{host.BaseUrl}/api/global/behaviours", new() { Headers = headers });
        list.Ok.Should().BeTrue($"the behaviour list must load (HTTP {list.Status})");
        var root = JsonNode.Parse(await list.TextAsync());
        var items = root as JsonArray ?? root?["behaviours"] as JsonArray ?? [];
        if (items.Any(b => b?["id"]?.GetValue<string>() == host.BehaviourId))
        {
            var url = $"{host.BaseUrl}/api/global/behaviours/{Uri.EscapeDataString(host.BehaviourId)}";
            // Stop first: it refreshes the sessions, so a dead run stops counting as training.
            await api.PostAsync($"{url}/stop", new() { Headers = headers });
            var del = await api.DeleteAsync(url, new() { Headers = headers });
            Log($"  Leftover behaviour {host.BehaviourId}: delete answered HTTP {del.Status}.");
            del.Ok.Should().BeTrue($"the leftover behaviour {host.BehaviourId} must be deletable ({await del.TextAsync()})");
        }

        // The test brain's Playground copy, by exact name (409: it is not there).
        var copy = await api.DeleteAsync($"{host.BaseUrl}/api/global/playground/brains/{Uri.EscapeDataString(host.BrainName)}", new() { Headers = headers });
        if (copy.Ok)
            Log($"  Removed the Playground copy of {host.BrainName}.");
    }

    private async Task DeleteBehaviourViaUiAsync(IPage page, UniteTwinHost host)
    {
        UniteTwinHost.AssertTestOwned(host.BehaviourTitle.ToLowerInvariant().Replace(' ', '_'));
        await page.GotoAsync($"{host.BaseUrl}/global/home", new() { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 120_000 });
        await page.GetByRole(AriaRole.Heading, new() { Name = "UNITE Home", Exact = true }).WaitForAsync(new() { Timeout = 60_000 });
        var card = page.Locator($"article[aria-label='Robot model {UniteTwinHost.ModelId}']");
        await card.WaitForAsync(new() { Timeout = 60_000 });

        // The behaviour rows sit under the R1's card once it is expanded.
        var del = card.Locator($"button[aria-label='Delete {host.BehaviourTitle}']");
        if (await del.CountAsync() == 0)
        {
            var expand = card.Locator("button.unite-expand-btn[aria-expanded='false']");
            if (await expand.CountAsync() > 0)
                await expand.First.ClickAsync();
            try
            {
                await del.WaitForAsync(new() { Timeout = 15_000 });
            }
            catch (TimeoutException)
            {
                Log("  No test behaviour to delete.");
                return;
            }
        }

        (await del.CountAsync()).Should().Be(1, "exactly one behaviour carries the test title");
        await del.ClickAsync();
        await card.Locator("button", new() { HasText = "Yes, delete behaviour" }).ClickAsync();
        await del.WaitForAsync(new() { State = WaitForSelectorState.Detached, Timeout = 120_000 });
        Log($"  {(await page.Locator(".discover-delete-done").InnerTextAsync()).Trim()}");
    }

    private static async Task<double> WaitForSimTimeAsync(ILocator clockEl, double minSeconds, int timeoutSeconds)
    {
        await clockEl.WaitForAsync(new() { Timeout = timeoutSeconds * 1000 });
        var end = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
        double last = 0;
        while (DateTimeOffset.UtcNow < end)
        {
            var m = Regex.Match(await clockEl.InnerTextAsync(), @"t\s*=\s*([0-9]+(?:\.[0-9]+)?)\s*s");
            if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
            {
                last = val;
                if (val >= minSeconds)
                    return val;
            }

            await Task.Delay(350);
        }

        return last;
    }

    // ── Cleanup: what the app itself does not remove ─────────────────────────────────────────────

    /// <summary>
    /// A backstop for what the UI should already have removed, only by exact test name. The behaviour delete takes its
    /// runs and files with it; on the PC it also takes the brain (when no sibling app uses it), on the Azure site it cannot,
    /// so the Azure twin removes the published brain from the shared store with brains.py (exact name, ETag-checked).
    /// The PC run folder is swept too. Nothing else is ever touched: not the R1, not the Playground's R1 copy, not
    /// <c>_models/</c> in the brain store, not the GLOBAL snapshots.
    /// </summary>
    private void CleanUp(UniteTwinHost host)
    {
        Log($"Cleanup ({host.Key})...");
        UniteTwinHost.AssertTestOwned(host.BrainName);
        if (host.IsAzure)
            RemoveCloudBrain(host.BrainName);

        if (host.IsAzure)
            return;

        var runsRoot = Path.Combine(FindRepoRoot(), "unite", "behaviour_runs");
        if (!Directory.Exists(runsRoot))
            return;
        // This run's folder, and any left by an interrupted earlier run of this twin: <behaviour id>_<yyyyMMdd_HHmmss>.
        var mine = new Regex($"^{Regex.Escape(host.BehaviourId)}_[0-9]{{8}}_[0-9]{{6}}$");
        foreach (var dir in Directory.EnumerateDirectories(runsRoot).Where(d => mine.IsMatch(Path.GetFileName(d))))
        {
            UniteTwinHost.AssertTestOwned(dir);
            Try(() => File.WriteAllText(Path.Combine(dir, "STOP"), "e2e-cleanup"));
            TryDeleteDir(dir);
            Log($"  Removed the run folder {Path.GetFileName(dir)}.");
        }

    }

    private void RemoveCloudBrain(string brainName)
    {
        // brains.py remove takes it out of the one index (ETag-checked, never overwriting another machine's publish) and
        // deletes its blob folder (creature/sha256/); it exits non-zero when the brain is not there.
        UniteTwinHost.AssertTestOwned(brainName);
        var repoRoot = FindRepoRoot();
        var tools = Path.Combine(repoRoot, "unite", "tools");
        var script = Path.Combine(tools, "brains.py");
        var robottrain = Path.Combine(repoRoot, "scripts", "global", ".local", "envs", "robottrain", "Scripts", "python.exe");
        var uv = FindOnPath("uv.exe") ?? FindOnPath("uv");
        if (File.Exists(robottrain))
            Run(robottrain, $"\"{script}\" remove {brainName}", repoRoot, quietIfMissing: true);
        else if (uv is not null)
            Run(uv, $"run --project \"{tools}\" python \"{script}\" remove {brainName}", repoRoot, quietIfMissing: true);
        else
            Run(FindOnPath("python.exe") ?? FindOnPath("python") ?? "python", $"\"{script}\" remove {brainName}", repoRoot, quietIfMissing: true);
    }

    private int Run(string fileName, string arguments, string workingDir, bool quietIfMissing = false)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(fileName, arguments)
            {
                WorkingDirectory = workingDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null)
                return -1;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(180_000);
            var missing = stderr.Contains("matches 0 brains", StringComparison.Ordinal); // brains.py remove: it is not in the store (any more)
            Log($"  {Path.GetFileName(fileName)} {arguments}\n    -> exit {p.ExitCode}: {stdout.Result.Trim()} {stderr.Trim()}");
            if (p.ExitCode != 0 && !(quietIfMissing && missing))
                Log("  Cleanup command failed: remove the brain by hand with the command above.");
            return p.ExitCode;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log($"  Cleanup warning ({fileName}): {ex.Message}");
            return -1;
        }
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "unite")))
                return dir.FullName;
        }

        throw new DirectoryNotFoundException("Could not locate the PoPunkouterSoftware repository root.");
    }

    private static string? FindOnPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Path.Combine(d.Trim(), exe))
            .FirstOrDefault(File.Exists);

    private static void TryDeleteDir(string path) => Try(() =>
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    });

    private static void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Best effort: one failed step must not stop the rest of the cleanup.
        }
    }

    private void Log(string message) => output.WriteLine(message);
}
