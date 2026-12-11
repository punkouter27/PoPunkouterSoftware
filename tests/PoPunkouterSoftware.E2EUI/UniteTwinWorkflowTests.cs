using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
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
    string ModelId,
    string TrainOn,
    string RunsOn,
    TimeSpan TrainDeadline,
    TimeSpan PollEvery,
    string? StorageStatePath)
{
    /// <summary>
    /// <c>E2E_TWIN_FULL=1</c> (<c>-Full</c>): a real training run instead of Quick test, and a stricter Playground check
    /// (the worm must actually crawl). Hours of training; on Azure a full Spot VM run.
    /// </summary>
    public static bool Full => Environment.GetEnvironmentVariable("E2E_TWIN_FULL") == "1";

    /// <summary>The slowest the worm may be in The Playground: it moves at all (Quick test) or it crawls (Full).</summary>
    public static double MinSpeed =>
        double.TryParse(Environment.GetEnvironmentVariable("E2E_TWIN_MIN_SPEED"), NumberStyles.Float, CultureInfo.InvariantCulture, out var s)
            ? s
            : Full ? 0.05 : 0.01;

    /// <summary>The app on this PC (scripts/run-dev.ps1): fake sign-in, laptop training.</summary>
    public static UniteTwinHost Local => new(
        "local",
        (Environment.GetEnvironmentVariable("E2E_LOCAL_URL") ?? "http://localhost:8000").TrimEnd('/'),
        "e2e_twin_laptop",
        "This laptop",
        "Laptop",
        Full ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(25),
        Full ? TimeSpan.FromSeconds(60) : TimeSpan.FromSeconds(10),
        StorageStatePath: null);

    /// <summary>
    /// The Azure site: a real Microsoft sign-in saved by <c>scripts/e2e-unite-twins.ps1 -Login</c>, Google Cloud training.
    /// Polls once a minute: the live site is on a small plan (AGENTS.md: keep live checks light).
    /// </summary>
    public static UniteTwinHost Azure => new(
        "azure",
        (Environment.GetEnvironmentVariable("E2E_AZURE_URL") ?? "https://app-popunkoutersoftware2.azurewebsites.net").TrimEnd('/'),
        "e2e_twin_cloud",
        "Google Cloud",
        "Google Cloud",
        Full ? TimeSpan.FromHours(8) : TimeSpan.FromMinutes(60),
        Full ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(60),
        AzureStatePath);

    /// <summary>The saved sign-in for the Azure twin (outside the repo: it holds a session cookie).</summary>
    public static string AzureStatePath =>
        Environment.GetEnvironmentVariable("E2E_AZURE_STATE") is { Length: > 0 } p
            ? p
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PoPunkouterSoftware", "e2e-azure-auth.json");

    public bool IsAzure => Key == "azure";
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
                Skip = $"No app is answering at {UniteTwinHost.Local.BaseUrl}/health/live. Start it with ./scripts/run-dev.ps1.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Skip = $"No app is answering at {UniteTwinHost.Local.BaseUrl}/health/live. Start it with ./scripts/run-dev.ps1.";
        }
    }
}

/// <summary>
/// The UNITE twins: the same start-to-finish flow on each host, driven through Chrome on <c>/global/home</c> and
/// <c>/playground</c>:
///   1. Build a 3-segment worm from code (live 3D preview first).
///   2. Add a "Move forward" behaviour.
///   3. Train it: on the laptop (local twin) or on Google Cloud (Azure twin), until Finished.
///   4. Watch it in the 3D player, then Mark Complete (publish the brain).
///   5. Mark Complete adds it to The Playground; 4. Ship links there.
///   6. In The Playground: the link lands on the brain (spawned, selected), it loads without error and the worm moves; then Delete copy.
///   7. Delete the model in the UI (which also unpublishes its brain), then a CLI backstop for anything left.
/// By default training is a Quick test, too short to learn: the twins prove the pipeline works on each host. With
/// <c>E2E_TWIN_FULL=1</c> (<c>-Full</c>) it trains for real and the worm must crawl (≥ 0.05 m/s).
/// </summary>
public sealed class UniteTwinWorkflowTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string PlaygroundAccount = "stpopunkoutersoftware2";
    private const string PlaygroundContainer = "playground";
    private const string BrainAccount = "stpobrains";
    private const string BrainContainer = "brains";
    private const string RunArchiveContainer = "unite-runs";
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
    public Task LocalTwin_AllOnTheLaptop_CreateTrainPublishAndPlayInThePlayground() => RunAsync(UniteTwinHost.Local);

    [UniteTwinFact("azure")]
    [Trait("Category", "UniteTwin")]
    public Task AzureTwin_AllInTheCloud_CreateTrainPublishAndPlayInThePlayground() => RunAsync(UniteTwinHost.Azure);

    private async Task RunAsync(UniteTwinHost host)
    {
        var keepArtifacts = Environment.GetEnvironmentVariable("E2E_KEEP_ARTIFACTS") == "1";
        var shotRoot = Environment.GetEnvironmentVariable("E2E_SCREENSHOT_DIR");
        var shotDir = string.IsNullOrWhiteSpace(shotRoot) ? null : Path.Combine(shotRoot, host.Key);
        if (shotDir is not null)
            Directory.CreateDirectory(shotDir);
        var shotLog = new List<JsonObject>();
        var playgroundTrace = new System.Collections.Concurrent.ConcurrentQueue<string>();
        Log($"UNITE twin '{host.Key}' against {host.BaseUrl} (model {host.ModelId}, training on {host.TrainOn}).");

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
        var modelDeleted = false;
        Exception? guardException = null;
        var guard = PlaywrightErrorGuard.Watch(page, "/hubs/refresh");

        try
        {
            // ── 1. Build a 3-segment worm from code ── (page load 1 of 3 on Azure)
            Log("Step 1: Building a 3-segment worm from code on /global/home...");
            await page.GotoAsync($"{host.BaseUrl}/global/home", new() { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 120_000 });
            if (host.IsAzure && !page.Url.StartsWith(host.BaseUrl, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"The saved Azure sign-in has expired (landed on {page.Url}). Run: pwsh ./scripts/e2e-unite-twins.ps1 -Login");
            await page.GetByRole(AriaRole.Heading, new() { Name = "UNITE Home", Exact = true }).WaitForAsync(new() { Timeout = 60_000 });

            await RemoveLeftoversAsync(page, host);

            var hostbar = page.Locator(".global-hostbar");
            await hostbar.WaitForAsync(new() { Timeout = 30_000 });
            (await hostbar.GetAttributeAsync("data-env")).Should().Be(host.IsAzure ? "azure" : "local",
                "each twin must run on its own kind of host");
            await CaptureAsync("01-home-loaded.png", "1. UNITE Home loaded", $"Host={host.Key} ({host.BaseUrl}), ready to create {host.ModelId}.");

            var addModelBtn = page.Locator(".unite-home-head-actions").GetByRole(AriaRole.Button, new() { Name = "Add model" });
            await addModelBtn.WaitForAsync(new() { Timeout = 15_000 });
            await addModelBtn.ClickAsync();

            var panel = page.Locator(".model-import");
            await panel.WaitForAsync(new() { Timeout = 15_000 });
            // The three ways to add a model are chips (2026-12-10), not a dropdown.
            var presetChip = panel.GetByRole(AriaRole.Button, new() { Name = "Pick a preset", Exact = true });
            await presetChip.WaitForAsync(new() { Timeout = 15_000 });
            await presetChip.ClickAsync();
            var presetDropdown = panel.Locator(".rz-dropdown[aria-label='Kind of non-skinned preset']");
            await presetDropdown.WaitForAsync(new() { Timeout = 15_000 });
            await RadzenUi.PickAsync(page, presetDropdown, "Worm (capsule segments)");
            await panel.Locator("input[name='mp-segments']").FillAsync("3");
            await panel.Locator("details.model-import__advanced > summary").ClickAsync(); // the id and "replace" sit under Advanced
            await panel.Locator("input[name='mp-id']").FillAsync(host.ModelId);
            await panel.Locator("label[for='mp-force']").ClickAsync(); // replace a model left by an interrupted run

            await panel.GetByRole(AriaRole.Button, new() { Name = "Preview in 3D" }).ClickAsync();
            await panel.Locator("canvas.model-preview__canvas").WaitForAsync(new() { Timeout = 90_000 });
            var previewStats = await panel.Locator(".model-preview__bar").InnerTextAsync();
            Log($"  3D preview: {previewStats.Trim()}");
            previewStats.Should().Contain("worm").And.Contain("4 motors");
            await CaptureAsync("02-model-preview-3d.png", "2. Live 3D MuJoCo preview", previewStats.Replace('\n', ' ').Trim());

            // The drawer stays open when the build ends: it says what was built and offers "Add a behaviour".
            await panel.GetByRole(AriaRole.Button, new() { Name = "Build the model" }).ClickAsync();
            var addBehaviour = panel.GetByRole(AriaRole.Button, new() { Name = "Add a behaviour", Exact = true });
            await addBehaviour.WaitForAsync(new() { Timeout = 300_000 });
            var modelCard = page.Locator($"article[aria-label='Robot model {host.ModelId}']");
            await modelCard.WaitForAsync(new() { Timeout = 60_000 });
            Log($"  Worm '{host.ModelId}' built.");
            await CaptureAsync("03-model-built.png", "3. Model built & validated", $"Model '{host.ModelId}' passed UNITE checks and appeared on UNITE Home.");

            // ── 2. Add the "Move forward" behaviour ──
            Log("Step 2: Adding 'Move forward'...");
            await addBehaviour.ClickAsync();
            var behForm = page.Locator("form.behaviour-form");
            await behForm.WaitForAsync(new() { Timeout = 15_000 });
            await behForm.Locator("input[name='bf-title']").FillAsync("Move forward");
            await behForm.Locator("textarea[name='bf-requirements']").FillAsync("Crawl forward smoothly in a straight line without tipping over");
            await behForm.Locator("textarea[name='bf-requirements']").BlurAsync(); // infers the crawl skill
            await behForm.Locator("button[type='submit']").ClickAsync();

            var inspector = page.Locator(".unite-wb__inspector");
            var startSection = inspector.Locator(".training-start");
            await startSection.WaitForAsync(new() { Timeout = 30_000 });
            var behaviourRow = modelCard.Locator(".unite-child-grid tbody tr", new() { HasText = "Move forward" }).First;
            await behaviourRow.WaitForAsync(new() { Timeout = 20_000 });
            await CaptureAsync("04-behaviour-added.png", "4. Behaviour created & Train tab open", $"Created 'Move forward' (crawl) for {host.ModelId}; ready to train on {host.TrainOn}.");

            // ── 3. Train on this host's target (Quick test unless -Full) ──
            Log($"Step 3: {(UniteTwinHost.Full ? "Full" : "Quick-test")} training on {host.TrainOn}...");
            await startSection.Locator(".rz-radiobutton-label", new() { HasText = host.TrainOn }).ClickAsync();
            if (!UniteTwinHost.Full)
                await startSection.Locator("label[for='tp-quick']").ClickAsync();
            var startBtn = startSection.Locator(".behaviour-actions").First.Locator("button").First;
            Log($"  Clicking '{(await startBtn.InnerTextAsync()).Trim()}'...");
            await startBtn.ClickAsync();

            var runningSection = inspector.Locator(".training-now");
            await runningSection.WaitForAsync(new() { Timeout = 90_000 });
            (await runningSection.InnerTextAsync()).Should().Contain($"on {host.RunsOn}", "the run must be on this twin's target");
            runId = (await runningSection.Locator(".global-mono").First.InnerTextAsync()).Trim();
            runId.Should().NotBeNullOrWhiteSpace();
            Log($"  Training: runId={runId}");
            await CaptureAsync("05-training-running.png", "5. Training running", $"Run {runId} actively training on {host.RunsOn} ({(UniteTwinHost.Full ? "Full" : "Quick test")}).");

            await WaitForRunFinishedAsync(page, modelCard, runId, host);
            await CaptureAsync("06-training-finished.png", "6. Training finished & candidate ingested", $"Run {runId} finished and candidate brain ingested with 10-corner results.");

            // ── 4. Watch it in 3D, then Mark Complete ──
            Log("Step 4: Watching in 3D and Marking Complete...");
            var finishedRow = modelCard.Locator(".unite-child-grid tbody tr", new() { HasText = runId }).First;
            await finishedRow.GetByRole(AriaRole.Button, new() { Name = "Watch 3D" }).ClickAsync();
            // Watch 3D opens the centred viewer (UniteWatch3DModal, 2026-12-10): the player and Mark Complete are in it.
            var watch = page.Locator(".uwm");
            await watch.Locator("canvas.ul-canvas").WaitForAsync(new() { Timeout = 90_000 });
            var simTime = await WaitForSimTimeAsync(watch.Locator(".ul-hud-clock"), minSeconds: 0.25, timeoutSeconds: 60);
            Log($"  3D player running: t = {simTime.ToString("0.00", CultureInfo.InvariantCulture)} s");
            simTime.Should().BeGreaterThanOrEqualTo(0.25);
            await CaptureAsync("07-watch-3d-eval.png", "7. Live 3D WASM + ONNX playback", $"Browser MuJoCo 4.1.0 WASM + ONNX player running at t = {simTime.ToString("0.00", CultureInfo.InvariantCulture)} s.");

            var markComplete = watch.GetByRole(AriaRole.Button, new() { Name = "Mark Complete", Exact = true });
            await markComplete.WaitForAsync(new() { Timeout = 15_000 });
            await markComplete.ClickAsync();
            // The viewer closes and 4. Ship opens in the inspector on the same row, which now carries its Complete brain (the
            // cloud publish fetches the run from the bucket first).
            await inspector.GetByRole(AriaRole.Heading, new() { Name = "Copy to apps", Exact = true })
                .WaitForAsync(new() { Timeout = 600_000 });
            brainName = (await inspector.Locator(".ui-ship-brain").First.InnerTextAsync()).Trim();
            brainName.Should().NotBeNullOrWhiteSpace("4. Ship names the brain that was just marked Complete");
            Log($"  Marked Complete: {brainName}");
            await CaptureAsync("08-published-ship.png", "8. Marked Complete", $"{brainName} is in the brain store; 4. Ship is open on the same row.");

            // ── 5. Mark Complete put it in The Playground by itself: one link from 4. Ship ──
            Log("Step 5: Following 'Watch it in The Playground'...");
            var watchLink = inspector.Locator($"a[href='/playground?brain={Uri.EscapeDataString(brainName)}']").First;
            await watchLink.WaitForAsync(new() { Timeout = 60_000 });
            await CaptureAsync("09-in-playground.png", "9. In The Playground after Mark Complete", $"{brainName} and {host.ModelId} were added to The Playground by Mark Complete.");

            // ── 6. The Playground: the link lands on the brain, spawned and followed; it loads and moves ──
            Log("Step 6: Checking the worm in The Playground...");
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

            double maxSpeed;
            try
            {
                maxSpeed = await WatchPlaygroundAgentAsync(brainRow, TimeSpan.FromSeconds(90));
            }
            catch (Exception)
            {
                // Step 6 once hung on "Loading" with no error (2026-12-11): say what the Playground fetched and logged.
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
            Log($"  Worm is live in The Playground: top speed {maxSpeed.ToString("0.00", CultureInfo.InvariantCulture)} m/s.");
            await CaptureAsync("10-playground-live.png", "10. Live & moving in The Playground", $"{brainName} spawned and moving at top speed {maxSpeed.ToString("0.00", CultureInfo.InvariantCulture)} m/s.");
            maxSpeed.Should().BeGreaterThanOrEqualTo(UniteTwinHost.MinSpeed,
                UniteTwinHost.Full ? "a fully trained brain must make the worm crawl" : "the brain must move the worm in The Playground");

            // Delete the Playground copy in the UI (a site without the button yet is cleaned up by the CLI below).
            var deleteCopy = page.Locator($"button[aria-label='Delete {brainName} from The Playground']");
            if (!keepArtifacts && await deleteCopy.CountAsync() > 0)
            {
                await deleteCopy.ClickAsync();
                await brainRow.WaitForAsync(new() { State = WaitForSelectorState.Detached, Timeout = 60_000 });
                Log("  Deleted the Playground copy in the UI.");
            }

            // ── 7. Delete the model in the UI ── (page load 3 of 3 on Azure)
            if (!keepArtifacts)
            {
                Log("Step 7: Deleting the model on /global/home...");
                await DeleteModelViaUiAsync(page, host);
                modelDeleted = true;
                await CaptureAsync("11-cleanup-done.png", "11. Cleanup verified", $"Deleted {host.ModelId} and Playground copy cleanly via UI.");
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
                if (!keepArtifacts && !modelDeleted)
                {
                    try
                    {
                        Log("The run stopped early: deleting the model on /global/home...");
                        await DeleteModelViaUiAsync(page, host);
                    }
                    catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
                    {
                        Log($"  Could not delete the model in the UI: {ex.Message}");
                    }

                    try
                    {
                        await RemoveLeftoversAsync(page, host);
                    }
                    catch (Exception ex)
                    {
                        Log($"  Could not remove the model with the API either: {ex.Message}");
                    }
                }

                await page.CloseAsync();
                if (!keepArtifacts)
                    CleanUp(host, runId, brainName);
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
            var runRow = modelCard.Locator(".unite-child-grid tbody tr", new() { HasText = runId }).First;
            if (await runRow.CountAsync() > 0)
            {
                var rowText = (await runRow.InnerTextAsync()).Replace('\n', ' ').Trim();
                if (rowText != last)
                    Log($"  [{DateTimeOffset.UtcNow:HH:mm:ss}] {rowText}");
                last = rowText;
                if (rowText.Contains("Finished", StringComparison.OrdinalIgnoreCase)
                    && await runRow.GetByRole(AriaRole.Button, new() { Name = "Watch 3D" }).CountAsync() > 0)
                    return;
                if (rowText.Contains("Failed", StringComparison.OrdinalIgnoreCase) || rowText.Contains("Stopped", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Training did not finish cleanly: {rowText}");
            }

            await Task.Delay(host.PollEvery);
            var refresh = page.Locator(".unite-home-head-actions").GetByRole(AriaRole.Button, new() { Name = "Refresh" });
            if (await refresh.IsEnabledAsync())
                await refresh.ClickAsync();
        }

        throw new TimeoutException($"Run {runId} did not finish within {host.TrainDeadline.TotalMinutes:0} min (last: {last}).");
    }

    /// <summary>Watches the agent's live telemetry: it must load without error; returns the top speed seen.</summary>
    private async Task<double> WatchPlaygroundAgentAsync(ILocator brainRow, TimeSpan watchFor)
    {
        var end = DateTimeOffset.UtcNow + watchFor;
        var ready = false;
        var readySince = DateTimeOffset.MaxValue;
        double max = 0;
        var tel = brainRow.Locator(".pg-brain-tel");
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
                    if (!ready)
                    {
                        ready = true;
                        readySince = DateTimeOffset.UtcNow;
                        Log($"  Agent ready: {text}");
                    }

                    max = Math.Max(max, double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
                    if (DateTimeOffset.UtcNow - readySince > TimeSpan.FromSeconds(15))
                        break;
                }
            }

            await Task.Delay(500);
        }

        ready.Should().BeTrue("the spawned brain must finish loading in The Playground");
        return max;
    }

    /// <summary>
    /// Removes what an earlier (or this, stopped) run left of this twin's model, with the app's own API: each behaviour
    /// (Stop, then Delete), then the model. Never by deleting folders: a model folder removed by hand leaves its behaviour
    /// row and catalogue entry behind (the app only prunes orphans when the inventory loads), and rebuilding the same id
    /// then brings the old behaviour back, so Add behaviour answers 409.
    /// </summary>
    private async Task RemoveLeftoversAsync(IPage page, UniteTwinHost host)
    {
        var headers = new Dictionary<string, string> { ["X-Management-Request"] = "1" };
        if (!host.IsAzure)
            headers["X-Fake-User"] = "browser-test";
        var api = page.Context.APIRequest;
        var list = await api.GetAsync($"{host.BaseUrl}/api/global/behaviours", new() { Headers = headers });
        list.Ok.Should().BeTrue($"the behaviour list must load (HTTP {list.Status})");
        var root = JsonNode.Parse(await list.TextAsync());
        var items = root as JsonArray ?? root?["behaviours"] as JsonArray ?? [];
        foreach (var b in items)
        {
            if (b?["creature"]?.GetValue<string>() != host.ModelId || b["id"]?.GetValue<string>() is not { } id)
                continue;
            var url = $"{host.BaseUrl}/api/global/behaviours/{Uri.EscapeDataString(id)}";
            // Stop first: it refreshes the sessions, so a dead run stops counting as training (a run whose folder is gone
            // still counts for its first 20 minutes, BehaviourLaptopTrainer.StartGrace).
            await api.PostAsync($"{url}/stop", new() { Headers = headers });
            var del = await api.DeleteAsync(url, new() { Headers = headers });
            Log($"  Leftover behaviour {id} from an earlier run: delete answered HTTP {del.Status}.");
            del.Ok.Should().BeTrue($"the leftover behaviour {id} must be deletable ({await del.TextAsync()})");
        }

        // Then the model itself, the same way the UI's Delete model does it (404: nothing left).
        var model = await api.DeleteAsync($"{host.BaseUrl}/api/global/models/{Uri.EscapeDataString(host.ModelId)}", new() { Headers = headers });
        if (model.Status != 404)
            Log($"  Leftover model {host.ModelId}: delete answered HTTP {model.Status}.");
    }

    private async Task DeleteModelViaUiAsync(IPage page, UniteTwinHost host)
    {
        await page.GotoAsync($"{host.BaseUrl}/global/home", new() { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 120_000 });
        await page.GetByRole(AriaRole.Heading, new() { Name = "UNITE Home", Exact = true }).WaitForAsync(new() { Timeout = 60_000 });
        var card = page.Locator($"article[aria-label='Robot model {host.ModelId}']");
        try
        {
            await card.WaitForAsync(new() { Timeout = 30_000 });
        }
        catch (TimeoutException)
        {
            Log("  No model to delete.");
            return;
        }

        await card.Locator("button[aria-label^='Delete model']").ClickAsync();
        await card.Locator("button", new() { HasText = "Yes, delete model" }).ClickAsync();
        await card.WaitForAsync(new() { State = WaitForSelectorState.Detached, Timeout = 120_000 });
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

    // ── Cleanup: what the app itself cannot remove ───────────────────────────────────────────────

    /// <summary>
    /// A backstop for what the UI should already have removed: the Playground copy (Delete copy) and the published brain
    /// (Delete model unpublishes it). Since 2026-12-10 the brain index has one home in the cloud, which a laptop Mark
    /// Complete writes too, so both twins remove the brain there (brains.py, ETag-checked) and the laptop twin also
    /// removes its run from the cloud run archive. A run that failed half-way still leaves them (idempotent).
    /// On the PC the laptop run folder is swept too (the GLOBAL snapshots are left alone).
    /// </summary>
    private void CleanUp(UniteTwinHost host, string? runId, string? brainName)
    {
        Log($"Cleanup ({host.Key})...");
        RemovePlaygroundCopy(host.ModelId, brainName);
        RemoveCloudBrain(host.ModelId, brainName);
        if (host.IsAzure)
            return;

        var repoRoot = FindRepoRoot();
        var uniteDir = Path.Combine(repoRoot, "docs", "unite");
        if (!string.IsNullOrWhiteSpace(runId))
        {
            var runDir = Path.Combine(uniteDir, "behaviour_runs", runId);
            Try(() => File.WriteAllText(Path.Combine(runDir, "STOP"), "e2e-cleanup"));
            TryDeleteDir(runDir);
            Az($"storage blob delete-batch -s {RunArchiveContainer} --pattern \"{runId}/*\" --account-name {PlaygroundAccount} --auth-mode login --only-show-errors", quietIfMissing: true);
        }

        // The model folder is left to the app's Delete model (RemoveLeftoversAsync): deleting it here would orphan its
        // behaviour and catalogue entry. Never rebuild the GLOBAL snapshots here (App_Data/global/*.json, creatures/INDEX.md): a PC without the full
        // training history rebuilds them with runs missing (2026-12-10 that dropped all 19 runs from brains.json).
    }

    private void RemovePlaygroundCopy(string modelId, string? brainName)
    {
        if (!string.IsNullOrWhiteSpace(brainName) && EditBlobJson(PlaygroundAccount, PlaygroundContainer, "manifest.json", root =>
                RemoveWhere(root["models"], n => (string?)n?["id"] == modelId)
                | RemoveWhere(root["brains"], n => (string?)n?["creatureId"] == modelId)))
            RemovePlaygroundBlobs(modelId, brainName);

        RemoveDiskPlaygroundCopy(modelId, brainName);
    }

    private void RemovePlaygroundBlobs(string modelId, string brainName)
    {
        Az($"storage blob delete-batch -s {PlaygroundContainer} --pattern \"models/{modelId}/*\" --account-name {PlaygroundAccount} --auth-mode login --only-show-errors");
        Az($"storage blob delete-batch -s {PlaygroundContainer} --pattern \"brains/{brainName}/*\" --account-name {PlaygroundAccount} --auth-mode login --only-show-errors");
    }

    private static void RemoveDiskPlaygroundCopy(string modelId, string? brainName)
    {
        // A PC configured with Playground:Store=disk keeps the copy under App_Data instead.
        var disk = Path.Combine(FindRepoRoot(), "src", "PoPunkouterSoftware.Api", "App_Data", "global", "playground");
        var manifest = Path.Combine(disk, "manifest.json");
        if (File.Exists(manifest))
        {
            Try(() =>
            {
                if (JsonNode.Parse(File.ReadAllText(manifest)) is JsonObject root
                    && (RemoveWhere(root["models"], n => (string?)n?["id"] == modelId) | RemoveWhere(root["brains"], n => (string?)n?["creatureId"] == modelId)))
                    File.WriteAllText(manifest, root.ToJsonString(PrettyJson));
            });
            TryDeleteDir(Path.Combine(disk, "models", modelId));
            if (!string.IsNullOrWhiteSpace(brainName))
                TryDeleteDir(Path.Combine(disk, "brains", brainName));
        }
    }

    private void RemoveCloudBrain(string modelId, string? brainName)
    {
        // brains.py remove takes it out of the one index (ETag-checked, never overwriting another machine's publish), its
        // git snapshot and its blob folder; it exits non-zero when the UI already removed it.
        if (!string.IsNullOrWhiteSpace(brainName))
        {
            var repoRoot = FindRepoRoot();
            Run(FindOnPath("python.exe") ?? FindOnPath("python") ?? "python",
                $"\"{Path.Combine(repoRoot, "docs", "unite", "tools", "brains.py")}\" remove {brainName}", repoRoot, quietIfMissing: true);
        }
        Az($"storage blob delete-batch -s {BrainContainer} --pattern \"{modelId}/*\" --account-name {BrainAccount} --auth-mode login --only-show-errors");
        Az($"storage blob delete-batch -s {BrainContainer} --pattern \"_models/{modelId}/*\" --account-name {BrainAccount} --auth-mode login --only-show-errors");
    }

    /// <summary>
    /// Downloads a JSON blob, applies <paramref name="edit"/> and uploads it back when it changed anything. False when
    /// the blob (or its container) does not exist: then there is nothing of the test's to remove.
    /// </summary>
    private bool EditBlobJson(string account, string container, string blob, Func<JsonObject, bool> edit)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"e2e-twin-{Guid.NewGuid():N}.json");
        try
        {
            if (Az($"storage blob download -c {container} -n {blob} -f \"{tmp}\" --account-name {account} --auth-mode login --only-show-errors", quietIfMissing: true) != 0
                || !File.Exists(tmp) || JsonNode.Parse(File.ReadAllText(tmp)) is not JsonObject root)
                return false;
            if (!edit(root))
                return true;
            File.WriteAllText(tmp, root.ToJsonString(PrettyJson));
            Az($"storage blob upload -c {container} -n {blob} -f \"{tmp}\" --overwrite --content-type application/json --account-name {account} --auth-mode login --only-show-errors");
            Log($"  Removed the test entries from {account}/{container}/{blob}.");
            return true;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            Log($"  Cleanup warning ({blob}): {ex.Message}");
            return false;
        }
        finally
        {
            Try(() => File.Delete(tmp));
        }
    }

    private static bool RemoveWhere(JsonNode? list, Func<JsonNode?, bool> match)
    {
        if (list is not JsonArray arr)
            return false;
        var removed = false;
        for (var i = arr.Count - 1; i >= 0; i--)
        {
            if (match(arr[i]))
            {
                arr.RemoveAt(i);
                removed = true;
            }
        }

        return removed;
    }

    private int Az(string arguments, bool quietIfMissing = false) =>
        Run(FindOnPath("az.cmd") ?? FindOnPath("az") ?? "az", arguments, Path.GetTempPath(), quietIfMissing);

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
            var missing = stderr.Contains("ContainerNotFound", StringComparison.Ordinal) || stderr.Contains("BlobNotFound", StringComparison.Ordinal)
                || stderr.Contains("matches 0 brains", StringComparison.Ordinal); // brains.py remove: the UI already deleted it
            if (p.ExitCode != 0 && !(quietIfMissing && missing))
                Log($"  Cleanup command exited {p.ExitCode}: {Path.GetFileName(fileName)} {arguments}\n{stdout.Result}\n{stderr}");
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
            if (Directory.Exists(Path.Combine(dir.FullName, "docs", "unite")))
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
