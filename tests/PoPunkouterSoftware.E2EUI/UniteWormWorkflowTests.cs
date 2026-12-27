using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit.Abstractions;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>
/// Opt-in gate for the local hermetic worm E2E test (<c>scripts/e2e-unite-worm.ps1</c>).
/// Runs only when <c>E2E_UNITE_WORM</c> is truthy and the configured local host answers <c>/health/live</c>.
/// </summary>
public sealed class UniteWormFactAttribute : FactAttribute
{
    public UniteWormFactAttribute()
    {
        var flag = (Environment.GetEnvironmentVariable("E2E_UNITE_WORM") ?? "").Trim();
        if (!string.Equals(flag, "1", StringComparison.Ordinal) && !string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase))
        {
            Skip = "UNITE worm E2E test is opt-in. Run: powershell -File ./scripts/e2e-unite-worm.ps1";
            return;
        }

        var baseUrl = UniteWormWorkflowTests.BaseUrl;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        try
        {
            if (!http.GetAsync($"{baseUrl}/health/live").GetAwaiter().GetResult().IsSuccessStatusCode)
                Skip = $"No app is answering at {baseUrl}/health/live. Run: powershell -File ./scripts/e2e-unite-worm.ps1";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Skip = $"No app is answering at {baseUrl}/health/live. Run: powershell -File ./scripts/e2e-unite-worm.ps1";
        }
    }
}

/// <summary>
/// End-to-end hermetic local test that drives the UNITE UI to:
///   1. Create a simple worm preset (<c>e2e_test_worm3</c>) from <c>/global/home</c>.
///   2. Add a simple built-in behaviour (<c>crawl_patrol</c>, title <c>E2E TEST worm crawl</c>).
///   3. Queue it with <c>Start</c> on <c>/global/home</c>, then manually click <c>Train</c> on <c>/global/factory</c>.
///   4. Wait until training finishes, open <c>View 3D</c> on <c>/global/home</c> (verify MuJoCo WASM + ONNX advances),
///      and click <c>Mark Complete</c> to publish to the sandbox brain store and The Playground.
///   5. Open <c>/playground?brain=&lt;brainName&gt;</c>, spawn if needed, verify no errors and live stepping.
///   6. Clean up the Playground copy, the <c>e2e_test_worm3</c> model/behaviours, and any run directories.
/// </summary>
public sealed class UniteWormWorkflowTests(ITestOutputHelper output) : IAsyncLifetime
{
    public const string Marker = "e2e_test";
    public const string ModelId = "e2e_test_worm3";
    public const string Skill = "crawl_patrol";
    public const string BehaviourTitle = "E2E TEST worm crawl";

    internal static string BaseUrl =>
        (Environment.GetEnvironmentVariable("E2E_LOCAL_URL") ?? "http://localhost:8000").TrimEnd('/');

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

    private static void AssertTestOwned(string name)
    {
        if (!name.Contains(Marker, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Refusing to delete '{name}': missing test marker '{Marker}'.");
    }

    [UniteWormFact]
    [Trait("Category", "UniteWorm")]
    public async Task LocalWorm_CreateWormAddBehaviourManualTrainCompleteAndPlayIn3D()
    {
        var keepArtifacts = Environment.GetEnvironmentVariable("E2E_KEEP_ARTIFACTS") == "1";
        var sandboxDir = Environment.GetEnvironmentVariable("E2E_SANDBOX_DIR");
        sandboxDir.Should().NotBeNullOrWhiteSpace("UNITE worm E2E must run inside a hermetic sandbox (set E2E_SANDBOX_DIR)");
        var baseUrl = BaseUrl;
        Log($"UNITE worm E2E against {baseUrl} (sandbox: {sandboxDir}, model: {ModelId}, skill: {Skill}).");

        await using var context = await _browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = 1440, Height = 1000 },
        });
        var page = await context.NewPageAsync();
        await GlobalPlaywrightHelper.RouteFakeUserAsync(page, baseUrl, stubRefreshHub: true);
        var guard = PlaywrightErrorGuard.Watch(page, "/hubs/refresh");
        Exception? guardException = null;
        string? brainName = null;

        try
        {
            // Pre-cleanup any leftovers from an interrupted prior run.
            await RemoveLeftoversAsync(page, baseUrl, brainName: null);
            CleanRunFolders();

            // ── 1. Create a simple worm preset through /global/home ──
            Log("Step 1: Opening /global/home and creating worm preset...");
            await page.GotoAsync($"{baseUrl}/global/home", new() { WaitUntil = WaitUntilState.Load, Timeout = 120_000 });
            await page.GetByRole(AriaRole.Heading, new() { Name = "UNITE Home", Exact = true }).WaitForAsync(new() { Timeout = 60_000 });
            await page.Locator(".global-hostbar[data-env='local']").WaitForAsync(new() { Timeout = 30_000 });

            await page.GetByRole(AriaRole.Button, new() { Name = "Add model", Exact = true }).ClickAsync();
            var presetChip = page.GetByRole(AriaRole.Button, new() { Name = "Pick a preset", Exact = true });
            await presetChip.WaitForAsync(new() { Timeout = 30_000 });
            await presetChip.ClickAsync();

            var advancedModel = page.Locator("details.model-import__advanced summary").First;
            await advancedModel.WaitForAsync(new() { Timeout = 15_000 });
            await advancedModel.ClickAsync();
            var modelIdInput = page.Locator("input[name='mp-id']");
            await modelIdInput.WaitForAsync(new() { Timeout = 15_000 });
            await modelIdInput.FillAsync(ModelId);

            await page.GetByRole(AriaRole.Button, new() { Name = "Build the model", Exact = true }).ClickAsync();
            var doneBox = page.Locator("section.model-import__done");
            await doneBox.WaitForAsync(new() { Timeout = 180_000 });
            (await doneBox.InnerTextAsync()).Should().Contain($"{ModelId} is ready in UNITE.");
            Log($"  Model '{ModelId}' created.");

            // ── 2. Add a simple built-in behaviour (crawl_patrol) via the UI ──
            Log($"Step 2: Adding built-in behaviour '{Skill}' ({BehaviourTitle})...");
            await doneBox.GetByRole(AriaRole.Button, new() { Name = "Add a behaviour", Exact = true }).ClickAsync();

            var behForm = page.Locator("form.behaviour-form");
            await behForm.WaitForAsync(new() { Timeout = 30_000 });

            var skillDetails = behForm.Locator("details.training-more");
            await skillDetails.Locator("summary").ClickAsync();
            var skillDropdown = skillDetails.Locator(".rz-dropdown");
            await skillDropdown.WaitForAsync(new() { Timeout = 15_000 });
            await skillDropdown.ClickAsync();
            var skillOption = page.Locator(".rz-dropdown-panel .rz-dropdown-item, .rz-dropdown-items .rz-dropdown-item", new() { HasText = Skill }).First;
            await skillOption.WaitForAsync(new() { Timeout = 15_000 });
            await skillOption.ClickAsync();

            var titleInput = behForm.Locator("input[name='bf-title']");
            await titleInput.FillAsync(BehaviourTitle);
            await behForm.Locator("textarea[name='bf-requirements']").FillAsync(
                "Crawl forward slowly in a straight line. E2E TEST throwaway worm behaviour.");

            var submitBtn = behForm.Locator("button[type='submit']");
            await submitBtn.ClickAsync();
            await behForm.WaitForAsync(new() { State = WaitForSelectorState.Detached, Timeout = 60_000 });
            Log($"  Behaviour '{BehaviourTitle}' saved.");

            // ── 3. Queue via Start on /global/home, then manually click Train on /global/factory ──
            Log("Step 3: Queuing behaviour on /global/home via Start...");
            await page.ReloadAsync(new() { WaitUntil = WaitUntilState.Load, Timeout = 120_000 });
            await page.GetByRole(AriaRole.Heading, new() { Name = "UNITE Home", Exact = true }).WaitForAsync(new() { Timeout = 60_000 });
            await EnsureModelExpandedAsync(page, ModelId);

            var startBtn = page.Locator($"button[aria-label='Start {BehaviourTitle}']");
            await startBtn.WaitForAsync(new() { Timeout = 30_000 });
            await startBtn.ClickAsync();
            // Wait for the Start button to leave or toast to confirm queueing.
            await page.Locator(".unite-toast").First.WaitForAsync(new() { Timeout = 30_000 });
            Log($"  Queued: {(await page.Locator(".unite-toast").First.InnerTextAsync()).Replace('\n', ' ').Trim()}");

            Log("Step 3b: Navigating to /global/factory and manually triggering Train...");
            await page.GotoAsync($"{baseUrl}/global/factory", new() { WaitUntil = WaitUntilState.Load, Timeout = 120_000 });
            await page.GetByRole(AriaRole.Heading, new() { Name = "Software Factory", Exact = true }).WaitForAsync(new() { Timeout = 60_000 });

            var queueRow = page.Locator(".training-queue tbody tr", new() { HasText = BehaviourTitle }).First;
            await queueRow.WaitForAsync(new() { Timeout = 30_000 });
            var trainBtn = queueRow.Locator("button[aria-label^='Train ']").First;
            await trainBtn.WaitForAsync(new() { Timeout = 20_000 });
            await trainBtn.ClickAsync();
            Log("  Clicked Train on /global/factory; waiting for training launch acknowledgement...");

            // Wait briefly for the button to switch to Stop (training running).
            try
            {
                await page.Locator("button[aria-label^='Stop training:']").First.WaitForAsync(new() { Timeout = 45_000 });
                Log("  Training is now running in Software Factory.");
            }
            catch (TimeoutException)
            {
                // Fast smoke training may finish before Stop is observed; continue to check /global/home.
                Log("  Stop button did not stay visible for 45s (run may have already finished); checking /global/home.");
            }

            // ── 4. Poll /global/home until View 3D appears, open 3D, and Mark Complete ──
            Log("Step 4: Waiting for training to finish on /global/home...");
            await page.GotoAsync($"{baseUrl}/global/home", new() { WaitUntil = WaitUntilState.Load, Timeout = 120_000 });
            await page.GetByRole(AriaRole.Heading, new() { Name = "UNITE Home", Exact = true }).WaitForAsync(new() { Timeout = 60_000 });

            var view3dBtn = await WaitForView3DAsync(page, TimeSpan.FromMinutes(5));
            Log("  Training finished; clicking View 3D...");
            await view3dBtn.ClickAsync();

            var watch = page.Locator(".uwm");
            await watch.Locator("canvas.ul-canvas").WaitForAsync(new() { Timeout = 90_000 });
            var simTime = await WaitForSimTimeAsync(watch.Locator(".ul-hud-clock"), minSeconds: 0.25, timeoutSeconds: 60);
            Log($"  View 3D live player running: t = {simTime.ToString("0.00", CultureInfo.InvariantCulture)} s");
            simTime.Should().BeGreaterThanOrEqualTo(0.25, "MuJoCo WASM + ONNX player must advance in View 3D");

            var markComplete = watch.Locator($"button[aria-label='Mark {BehaviourTitle} Complete']");
            await markComplete.WaitForAsync(new() { Timeout = 20_000 });
            await markComplete.ClickAsync();
            Log("  Clicked Mark Complete; waiting for sandbox brain publish...");

            await markComplete.WaitForAsync(new() { State = WaitForSelectorState.Detached, Timeout = 180_000 });
            brainName = await WaitForPublishedBrainAsync(sandboxDir!, TimeSpan.FromSeconds(30));
            brainName.Should().Contain(ModelId, "published brain name should belong to the test worm model");
            Log($"  Published brain in sandbox store: {brainName}");

            // Close modal if it is still open after publishing.
            await Task.Delay(500);

            // ── 5. Verify in /playground?brain=<brainName> ──
            Log($"Step 5: Opening /playground?brain={brainName}...");
            await page.GotoAsync($"{baseUrl}/playground?brain={Uri.EscapeDataString(brainName)}", new() { WaitUntil = WaitUntilState.Load, Timeout = 120_000 });
            await page.GetByRole(AriaRole.Heading, new() { Name = "The Playground", Exact = true }).WaitForAsync(new() { Timeout = 60_000 });
            await page.Locator("canvas.pg-canvas").WaitForAsync(new() { Timeout = 60_000 });

            var creatureGroup = page.Locator(".pg-creature-group", new() { HasText = ModelId }).First;
            await creatureGroup.WaitForAsync(new() { Timeout = 30_000 });
            var expandBtn = creatureGroup.Locator("button.pg-expand-btn[aria-expanded='false']");
            if (await expandBtn.CountAsync() > 0)
                await expandBtn.First.ClickAsync();

            var brainRow = page.Locator(".pg-brain-row", new() { HasText = brainName }).First;
            await brainRow.WaitForAsync(new() { Timeout = 30_000 });

            var spawnBtn = page.Locator($"button[aria-label='Spawn {brainName} in Playground']:not([disabled])");
            var removeBtn = page.Locator($"button[aria-label='Remove {brainName} in Playground']");
            await spawnBtn.Or(removeBtn).First.WaitForAsync(new() { Timeout = 30_000 });
            if (await removeBtn.CountAsync() == 0)
                await spawnBtn.ClickAsync();
            await removeBtn.WaitForAsync(new() { Timeout = 30_000 });

            var watched = await WatchPlaygroundAgentAsync(page, brainRow, TimeSpan.FromSeconds(90));
            Log($"  Worm is live in The Playground: {watched.Describe()}.");
            watched.Steps.Should().BeTrue("the spawned worm brain must step in The Playground (readout or canvas changes)");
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
                    try
                    {
                        Log("Cleanup: removing Playground copy and e2e_test_worm3 model/behaviours...");
                        await RemoveLeftoversAsync(page, baseUrl, brainName);
                    }
                    catch (Exception ex)
                    {
                        Log($"  API cleanup warning: {ex.Message}");
                    }

                    CleanRunFolders();
                }

                await page.CloseAsync();
            }
        }

        if (guardException is not null)
            ExceptionDispatchInfo.Capture(guardException).Throw();
    }

    private static async Task EnsureModelExpandedAsync(IPage page, string modelId)
    {
        var modelRow = page.Locator(".unite-models-grid tbody tr", new() { HasText = modelId }).First;
        await modelRow.WaitForAsync(new() { Timeout = 30_000 });
        var behLocator = page.Locator($"button[aria-label='Start {BehaviourTitle}'], button[aria-label='View 3D: {BehaviourTitle}'], button[aria-label='Delete {BehaviourTitle}']");
        if (await behLocator.CountAsync() == 0)
        {
            await modelRow.ClickAsync();
            await Task.Delay(500);
        }
    }

    private async Task<ILocator> WaitForView3DAsync(IPage page, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        var last = "";
        while (DateTimeOffset.UtcNow < deadline)
        {
            await EnsureModelExpandedAsync(page, ModelId);
            var viewBtn = page.Locator($"button[aria-label='View 3D: {BehaviourTitle}']").First;
            if (await viewBtn.CountAsync() > 0 && await viewBtn.IsVisibleAsync())
                return viewBtn;

            var childRow = page.Locator(".unite-child-grid tbody tr", new() { HasText = BehaviourTitle }).First;
            if (await childRow.CountAsync() > 0)
            {
                var rowText = (await childRow.InnerTextAsync()).Replace('\n', ' ').Trim();
                if (rowText != last)
                {
                    Log($"  [{DateTimeOffset.UtcNow:HH:mm:ss}] {rowText}");
                    last = rowText;
                }

                if (rowText.Contains("Failed", StringComparison.OrdinalIgnoreCase) || rowText.Contains("Stopped", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Worm training did not finish cleanly: {rowText}");
            }

            await Task.Delay(TimeSpan.FromSeconds(10));
            var refresh = page.Locator(".unite-home-head-actions").GetByRole(AriaRole.Button, new() { Name = "Refresh" });
            if (await refresh.CountAsync() > 0 && await refresh.IsEnabledAsync())
                await refresh.ClickAsync();
            else
            {
                await page.ReloadAsync(new() { WaitUntil = WaitUntilState.Load, Timeout = 120_000 });
                await page.GetByRole(AriaRole.Heading, new() { Name = "UNITE Home", Exact = true }).WaitForAsync(new() { Timeout = 60_000 });
            }
        }

        throw new TimeoutException($"Behaviour '{BehaviourTitle}' did not get a View 3D button within {timeout.TotalMinutes:0} min (last: {last}).");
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

    private static async Task<string> WaitForPublishedBrainAsync(string sandboxDir, TimeSpan timeout)
    {
        var brainsPath = Path.Combine(sandboxDir, "brains.json");
        var end = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < end)
        {
            if (File.Exists(brainsPath))
            {
                try
                {
                    var node = JsonNode.Parse(await File.ReadAllTextAsync(brainsPath));
                    var brains = node as JsonArray ?? node?["brains"] as JsonArray;
                    if (brains is not null)
                    {
                        foreach (var b in brains)
                        {
                            var name = b?["name"]?.GetValue<string>();
                            if (name is not null && name.Contains(ModelId, StringComparison.OrdinalIgnoreCase))
                                return name;
                        }
                    }
                }
                catch (IOException)
                {
                    // Writer may still be flushing.
                }
            }

            await Task.Delay(1000);
        }

        throw new TimeoutException($"No published brain for '{ModelId}' appeared in {brainsPath} within {timeout.TotalMinutes:0} min.");
    }

    private sealed record PlaygroundWatch(bool Steps, double MaxSpeed, int DistinctReadouts, bool PictureChanged, string Ready)
    {
        public string Describe() =>
            $"ready ({Ready}), {DistinctReadouts} distinct readout(s), picture {(PictureChanged ? "changed" : "unchanged")}, top speed {MaxSpeed.ToString("0.00", CultureInfo.InvariantCulture)} m/s";
    }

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
                    if (DateTimeOffset.UtcNow - readySince > TimeSpan.FromSeconds(10))
                        break;
                }
            }

            await Task.Delay(500);
        }

        ready.Should().NotBeNull("the spawned worm brain must finish loading in The Playground");
        return new PlaygroundWatch(readouts.Count > 1 || pictureChanged, max, readouts.Count, pictureChanged, ready!);
    }

    private async Task RemoveLeftoversAsync(IPage page, string baseUrl, string? brainName)
    {
        AssertTestOwned(ModelId);
        var headers = new Dictionary<string, string>
        {
            ["X-Management-Request"] = "1",
            ["X-Fake-User"] = "browser-test",
        };
        var api = page.Context.APIRequest;

        if (!string.IsNullOrWhiteSpace(brainName))
        {
            AssertTestOwned(brainName);
            var copy = await api.DeleteAsync($"{baseUrl}/api/global/playground/brains/{Uri.EscapeDataString(brainName)}", new() { Headers = headers });
            if (copy.Ok)
                Log($"  Removed Playground copy of {brainName}.");
        }

        var list = await api.GetAsync($"{baseUrl}/api/global/behaviours", new() { Headers = headers });
        if (list.Ok)
        {
            var root = JsonNode.Parse(await list.TextAsync());
            var items = root as JsonArray ?? root?["behaviours"] as JsonArray ?? [];
            foreach (var b in items)
            {
                var id = b?["id"]?.GetValue<string>();
                var creature = b?["creature"]?.GetValue<string>();
                if (id is not null && string.Equals(creature, ModelId, StringComparison.OrdinalIgnoreCase))
                {
                    AssertTestOwned(id);
                    var url = $"{baseUrl}/api/global/behaviours/{Uri.EscapeDataString(id)}";
                    await api.PostAsync($"{url}/stop", new() { Headers = headers });
                    await api.DeleteAsync(url, new() { Headers = headers });
                    Log($"  Deleted behaviour {id}.");
                }
            }
        }

        var modelDel = await api.DeleteAsync($"{baseUrl}/api/global/models/{Uri.EscapeDataString(ModelId)}?force=true", new() { Headers = headers });
        if (modelDel.Ok)
            Log($"  Deleted model {ModelId}.");
    }

    private void CleanRunFolders()
    {
        var runsRoot = Path.Combine(FindRepoRoot(), "unite", "behaviour_runs");
        if (!Directory.Exists(runsRoot))
            return;
        var prefix = ModelId + "_";
        foreach (var dir in Directory.EnumerateDirectories(runsRoot))
        {
            var name = Path.GetFileName(dir);
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            AssertTestOwned(name);
            try
            {
                File.WriteAllText(Path.Combine(dir, "STOP"), "e2e-cleanup");
                Directory.Delete(dir, recursive: true);
                Log($"  Removed run folder {name}.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log($"  Run folder cleanup warning ({name}): {ex.Message}");
            }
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

    private void Log(string message) => output.WriteLine(message);
}
