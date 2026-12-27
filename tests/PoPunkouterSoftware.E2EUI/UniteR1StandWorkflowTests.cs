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

/// <summary>
/// Opt-in gate for the local hermetic Unitree R1 stand ("right leg lift") E2E test (<c>scripts/e2e-unite-r1-stand.ps1</c>).
/// Runs only when <c>E2E_UNITE_R1_STAND</c> is truthy, the configured local UNITE app answers <c>/health/live</c>, and
/// <c>PoRobotTrain</c> answers <c>/api/diag</c> with <c>"upstreamReachable":true</c>.
/// </summary>
public sealed class UniteR1StandFactAttribute : FactAttribute
{
    public UniteR1StandFactAttribute()
    {
        var flag = (Environment.GetEnvironmentVariable("E2E_UNITE_R1_STAND") ?? "").Trim();
        if (!string.Equals(flag, "1", StringComparison.Ordinal) && !string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase))
        {
            Skip = "UNITE R1 stand E2E test is opt-in. Run: powershell -File ./scripts/e2e-unite-r1-stand.ps1";
            return;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        try
        {
            if (!http.GetAsync($"{UniteR1StandWorkflowTests.BaseUrl}/health/live").GetAwaiter().GetResult().IsSuccessStatusCode)
            {
                Skip = $"No UNITE app is answering at {UniteR1StandWorkflowTests.BaseUrl}/health/live.";
                return;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Skip = $"No UNITE app is answering at {UniteR1StandWorkflowTests.BaseUrl}/health/live.";
            return;
        }

        try
        {
            var resp = http.GetAsync($"{UniteR1StandWorkflowTests.PoRobotTrainUrl}/api/diag").GetAwaiter().GetResult();
            var body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode || !Regex.IsMatch(body, "\"upstreamReachable\"\\s*:\\s*true"))
                Skip = $"PoRobotTrain at {UniteR1StandWorkflowTests.PoRobotTrainUrl}/api/diag is not ready (upstreamReachable != true).";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Skip = $"PoRobotTrain is not answering at {UniteR1StandWorkflowTests.PoRobotTrainUrl}/api/diag.";
        }
    }
}

/// <summary>
/// Full local end-to-end workflow for the Unitree R1 on the stand (gantry posture, built-in <c>air_kick</c> skill
/// with <c>vy &gt;= 0</c> lifting/kicking the right leg):
///   1. Add behaviour <c>E2E TEST R1 right leg lift</c> (<c>air_kick</c>) on <c>unitree_r1_a5</c> via <c>/global/home</c>.
///   2. Queue with <c>Start</c> on <c>/global/home</c>, then manually click <c>Train</c> on <c>/global/factory</c>.
///   3. Wait for GPU release-tier training inside the sandbox, verify <c>View 3D</c> advances, and click <c>Mark Complete</c>.
///   4. Verify the published brain loads and steps in <c>/playground</c>.
///   5. Deploy the brain to local <c>PoRobotTrain</c> via <c>export-to-repo</c> (with acceptance check).
///   6. In <c>PoRobotTrain</c> UI: verify it appears in the Behaviour Library and Behaviour Picker as <c>GANTRY</c> / <c>READY</c>,
///      select Right (+0.5), and run a 3 s virtual 3D preview rehearsal to completion.
///   7. Clean up ONLY the test-owned behaviour, Playground copy, run folders, and <c>PoRobotTrain</c> test brain folder.
///      Never modifies or deletes <c>unitree_r1_a5</c> or any real R1 asset.
/// </summary>
public sealed class UniteR1StandWorkflowTests(ITestOutputHelper output) : IAsyncLifetime
{
    public const string Marker = "e2e_test";
    public const string ModelId = "unitree_r1_a5";
    public const string Skill = "air_step";
    public const string BehaviourTitle = "E2E TEST R1 leg lift on stand";
    public const string BehaviourId = "unitree_r1_a5_e2e_test_r1_leg_lift_on_stand";
    private const string LegacyRightLegId = "unitree_r1_a5_e2e_test_r1_right_leg_lift";

    internal static string BaseUrl =>
        (Environment.GetEnvironmentVariable("E2E_LOCAL_URL") ?? "http://localhost:8002").TrimEnd('/');

    internal static string PoRobotTrainUrl =>
        (Environment.GetEnvironmentVariable("E2E_POROBOTTRAIN_URL") ?? "http://127.0.0.1:5080").TrimEnd('/');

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

    [UniteR1StandFact]
    [Trait("Category", "UniteR1Stand")]
    public async Task LocalR1Stand_TrainRightLegLiftView3DPlaygroundDeployAndTestInPoRobotTrain()
    {
        var keepArtifacts = Environment.GetEnvironmentVariable("E2E_KEEP_ARTIFACTS") == "1";
        var sandboxDir = Environment.GetEnvironmentVariable("E2E_SANDBOX_DIR");
        sandboxDir.Should().NotBeNullOrWhiteSpace("UNITE R1 stand E2E must run inside a hermetic sandbox (set E2E_SANDBOX_DIR)");
        var baseUrl = BaseUrl;
        var poRobotUrl = PoRobotTrainUrl;
        var repoRoot = FindRepoRoot();
        var poRobotRoot = Path.Combine(Directory.GetParent(repoRoot)!.FullName, "PoRobotTrain");
        Directory.Exists(poRobotRoot).Should().BeTrue($"expected sibling PoRobotTrain repo at {poRobotRoot}");

        Log($"UNITE R1 stand E2E: UNITE={baseUrl}, PoRobotTrain={poRobotUrl}, sandbox={sandboxDir}, model={ModelId}, skill={Skill}.");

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
            // Pre-cleanup any leftover test-owned artifacts from prior interrupted runs.
            await RemoveLeftoversAsync(page, baseUrl, brainName: null);
            CleanRunFolders(repoRoot);
            CleanPoRobotTrainBrain(poRobotRoot, brainName: null);

            // ── 1. Add R1 stand behaviour (air_kick) via /global/home UI ──
            Log($"Step 1: Opening {baseUrl}/global/home and adding '{BehaviourTitle}' ({Skill}) to {ModelId}...");
            await page.GotoAsync($"{baseUrl}/global/home", new() { WaitUntil = WaitUntilState.Load, Timeout = 120_000 });
            await page.GetByRole(AriaRole.Heading, new() { Name = "UNITE Home", Exact = true }).WaitForAsync(new() { Timeout = 60_000 });
            await page.Locator(".global-hostbar[data-env='local']").WaitForAsync(new() { Timeout = 30_000 });

            var modelRow = page.Locator(".unite-models-grid tbody tr", new() { HasText = ModelId }).First;
            await modelRow.WaitForAsync(new() { Timeout = 60_000 });
            await modelRow.Locator("button[aria-label^='Add behavior to ']").ClickAsync();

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

            await behForm.Locator("input[name='bf-title']").FillAsync(BehaviourTitle);
            await behForm.Locator("textarea[name='bf-requirements']").FillAsync(
                "Lift the legs up and down on the stand (gantry). E2E TEST throwaway R1 behaviour.");

            await behForm.Locator("button[type='submit']").ClickAsync();
            await behForm.WaitForAsync(new() { State = WaitForSelectorState.Detached, Timeout = 60_000 });
            Log($"  Behaviour '{BehaviourTitle}' saved.");

            // ── 2. Queue via Start on /global/home, then manually click Train on /global/factory ──
            Log("Step 2: Queuing behaviour on /global/home via Start...");
            await page.ReloadAsync(new() { WaitUntil = WaitUntilState.Load, Timeout = 120_000 });
            await page.GetByRole(AriaRole.Heading, new() { Name = "UNITE Home", Exact = true }).WaitForAsync(new() { Timeout = 60_000 });
            await EnsureModelExpandedAsync(page, ModelId);

            var startBtn = page.Locator($"button[aria-label='Start {BehaviourTitle}']");
            await startBtn.WaitForAsync(new() { Timeout = 30_000 });
            await startBtn.ClickAsync();
            await page.Locator(".unite-toast").First.WaitForAsync(new() { Timeout = 30_000 });
            Log($"  Queued: {(await page.Locator(".unite-toast").First.InnerTextAsync()).Replace('\n', ' ').Trim()}");

            Log("Step 2b: Navigating to /global/factory and manually clicking Train...");
            await page.GotoAsync($"{baseUrl}/global/factory", new() { WaitUntil = WaitUntilState.Load, Timeout = 120_000 });
            await page.GetByRole(AriaRole.Heading, new() { Name = "Software Factory", Exact = true }).WaitForAsync(new() { Timeout = 60_000 });

            var queueRow = page.Locator(".training-queue tbody tr", new() { HasText = BehaviourTitle }).First;
            await queueRow.WaitForAsync(new() { Timeout = 30_000 });
            var trainBtn = queueRow.Locator("button[aria-label^='Train ']").First;
            await trainBtn.WaitForAsync(new() { Timeout = 20_000 });
            await trainBtn.ClickAsync();
            Log("  Clicked Train on /global/factory; waiting for training launch acknowledgement...");

            try
            {
                await page.Locator("button[aria-label^='Stop training:']").First.WaitForAsync(new() { Timeout = 45_000 });
                Log("  Training is now running on GPU in Software Factory.");
            }
            catch (TimeoutException)
            {
                Log("  Stop button did not stay visible for 45s (checking /global/home).");
            }

            // ── 3. Wait for GPU training to finish, open View 3D, and Mark Complete ──
            Log("Step 3: Waiting for GPU release-tier training to finish on /global/home (up to 20 min)...");
            await page.GotoAsync($"{baseUrl}/global/home", new() { WaitUntil = WaitUntilState.Load, Timeout = 120_000 });
            await page.GetByRole(AriaRole.Heading, new() { Name = "UNITE Home", Exact = true }).WaitForAsync(new() { Timeout = 60_000 });

            var view3dBtn = await WaitForView3DAsync(page, baseUrl, TimeSpan.FromMinutes(20));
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
            var published = await WaitForPublishedBrainAsync(sandboxDir!, TimeSpan.FromSeconds(30));
            brainName = published.Name;
            brainName.Should().Contain(ModelId).And.Contain(Marker);
            Log($"  Published brain in sandbox store: {brainName} (sha={published.PolicySha256}, scope={published.Scope}, ready={published.Ready})");
            if (!string.IsNullOrWhiteSpace(published.Diagnostics))
                Log($"  Publish diagnostics:\n{published.Diagnostics}");
            published.Ready.Should().BeTrue($"PoRobotTrain only accepts brains marked ready=true. Diagnostics: {published.Diagnostics}");
            published.Scope.Should().Be("posture", "air_step is a gantry posture skill");

            // ── 4. Verify in The Playground ──
            Log($"Step 4: Opening /playground?brain={brainName}...");
            await page.GotoAsync($"{baseUrl}/playground?brain={Uri.EscapeDataString(brainName)}", new() { WaitUntil = WaitUntilState.Load, Timeout = 120_000 });
            await page.GetByRole(AriaRole.Heading, new() { Name = "The Playground", Exact = true }).WaitForAsync(new() { Timeout = 60_000 });
            await page.Locator("canvas.pg-canvas").WaitForAsync(new() { Timeout = 60_000 });

            var creatureGroup = page.Locator(".pg-creature-group", new() { HasText = ModelId }).First;
            await creatureGroup.WaitForAsync(new() { Timeout = 30_000 });
            var brainRow = page.Locator(".pg-brain-row", new() { HasText = brainName }).First;
            try
            {
                await brainRow.WaitForAsync(new() { Timeout = 15_000 });
            }
            catch (TimeoutException)
            {
                var expandBtn = creatureGroup.Locator("button.pg-expand-btn[aria-expanded='false']");
                if (await expandBtn.CountAsync() > 0)
                    await expandBtn.First.ClickAsync();
                await brainRow.WaitForAsync(new() { Timeout = 15_000 });
            }

            var spawnBtn = page.Locator($"button[aria-label='Spawn {brainName} in Playground']:not([disabled])");
            var removeBtn = page.Locator($"button[aria-label='Remove {brainName} in Playground']");
            await spawnBtn.Or(removeBtn).First.WaitForAsync(new() { Timeout = 30_000 });
            if (await removeBtn.CountAsync() == 0)
                await spawnBtn.ClickAsync();
            await removeBtn.WaitForAsync(new() { Timeout = 30_000 });

            var watched = await WatchPlaygroundAgentAsync(page, brainRow, TimeSpan.FromSeconds(90));
            Log($"  R1 stand brain is live in The Playground: {watched.Describe()}.");
            watched.Steps.Should().BeTrue("the spawned R1 stand brain must step in The Playground");

            // ── 5. Deploy to local PoRobotTrain via export-to-repo ──
            Log($"Step 5: Deploying {brainName} to local PoRobotTrain (with acceptance check)...");
            var exportHeaders = new Dictionary<string, string>
            {
                ["X-Management-Request"] = "1",
                ["X-Fake-User"] = "browser-test",
            };
            var exportResp = await page.Context.APIRequest.PostAsync(
                $"{baseUrl}/api/global/brains/{Uri.EscapeDataString(brainName)}/export-to-repo",
                new()
                {
                    Headers = exportHeaders,
                    Timeout = 300_000,
                    DataObject = new
                    {
                        repo = "PoRobotTrain",
                        adoptCreature = true,
                        runAccept = true,
                        includeUe5Presets = false,
                    },
                });
            var exportText = await exportResp.TextAsync();
            exportResp.Ok.Should().BeTrue($"export-to-repo must succeed with HTTP 2xx (got {exportResp.Status}): {exportText}");
            var exportJson = JsonNode.Parse(exportText)?.AsObject();
            var exportOk = exportJson?["ok"]?.GetValue<bool>() == true;
            var exportOutput = exportJson?["output"]?.GetValue<string>() ?? "";
            Log($"  Export output:\n{exportOutput}");
            exportOk.Should().BeTrue($"export-to-repo reported ok=false: {exportOutput}");

            var deployedDir = Path.Combine(poRobotRoot, "unite", "brains", brainName);
            var deployedOnnx = Path.Combine(deployedDir, "policy.onnx");
            var deployedSidecar = Path.Combine(deployedDir, "policy.json");
            File.Exists(deployedOnnx).Should().BeTrue($"expected deployed ONNX at {deployedOnnx}");
            File.Exists(deployedSidecar).Should().BeTrue($"expected deployed sidecar at {deployedSidecar}");
            var sidecarNode = JsonNode.Parse(await File.ReadAllTextAsync(deployedSidecar))?.AsObject();
            sidecarNode?["ready"]?.GetValue<bool>().Should().BeTrue("deployed sidecar must have ready=true");
            sidecarNode?["posture"]?.GetValue<string>().Should().Be("gantry", "deployed sidecar must have posture='gantry'");
            Log($"  Verified deployed files in {deployedDir}.");

            // ── 6. Verify in PoRobotTrain UI: behaviour list + 3D preview rehearsal ──
            Log($"Step 6: Opening PoRobotTrain at {poRobotUrl}/ and verifying behaviour list + 3D rehearsal...");
            var poRobotPage = await context.NewPageAsync();
            var poRobotGuard = PlaywrightErrorGuard.Watch(poRobotPage);
            Exception? poGuardException = null;
            try
            {
                await poRobotPage.GotoAsync($"{poRobotUrl}/", new() { WaitUntil = WaitUntilState.Load, Timeout = 60_000 });
                var standChip = poRobotPage.Locator(".env-bar .po-chip", new() { HasText = "On stand" }).First;
                await standChip.WaitForAsync(new() { Timeout = 30_000 });
                if (await standChip.GetAttributeAsync("aria-pressed") != "true")
                    await standChip.ClickAsync();

                // Verify it appears in the Behaviour Library (Whole-body brains tab) as GANTRY + READY.
                var step2Lib = poRobotPage.Locator(".hs-col--virtual .step2-lib");
                await step2Lib.Locator("summary").First.ClickAsync();
                var brainsTab = step2Lib.Locator(".lib-tabs .po-chip").Nth(1);
                await brainsTab.WaitForAsync(new() { Timeout = 15_000 });
                await brainsTab.ClickAsync();

                var libCard = step2Lib.Locator(".lib-skill", new() { HasText = brainName }).First;
                await libCard.WaitForAsync(new() { Timeout = 20_000 });
                var pillsText = (await libCard.Locator(".lib-pills").InnerTextAsync()).ToUpperInvariant();
                pillsText.Should().Contain("GANTRY").And.Contain("READY", $"library card for {brainName} must be GANTRY and READY");
                Log($"  Verified Behaviour Library card for {brainName}: {pillsText.Replace('\n', ' ').Trim()}");

                // Collapse library to keep viewport tidy, then pick from the Behaviour Picker dropdown.
                await step2Lib.Locator("summary").First.ClickAsync();
                var picker = poRobotPage.Locator(".bp .rz-dropdown").First;
                await picker.WaitForAsync(new() { Timeout = 15_000 });
                await picker.ClickAsync();

                var filterInput = poRobotPage.Locator(".rz-dropdown-panel .rz-dropdown-filter");
                if (await filterInput.CountAsync() > 0 && await filterInput.First.IsVisibleAsync())
                    await filterInput.First.FillAsync(brainName);

                // BehaviourPicker renders ShortName ("Air Step") visually and puts brainName in the inner [title] attribute.
                var pickerItem = poRobotPage.Locator(
                    $".rz-dropdown-panel .rz-dropdown-item:has([title*='{brainName}']), .rz-dropdown-items .rz-dropdown-item:has([title*='{brainName}'])").First;
                await pickerItem.WaitForAsync(new() { Timeout = 15_000 });
                var itemClass = await pickerItem.GetAttributeAsync("class") ?? "";
                var itemText = (await pickerItem.InnerTextAsync()).Replace('\n', ' ').Trim();
                itemClass.Should().NotContain("rz-state-disabled", $"dropdown item for {brainName} must be enabled");
                itemText.Should().NotContain("needs training", $"dropdown item for {brainName} must be playable");
                await pickerItem.ClickAsync();
                Log($"  Selected from Behaviour Picker dropdown: {itemText} ({brainName})");

                await poRobotPage.Locator(".hs-col--virtual canvas.twin-canvas").WaitForAsync(new() { Timeout = 30_000 });

                // Open Tune tab, select Right (+0.5) if shown, set duration to 3 s, and run virtual 3D preview.
                var tuneTab = poRobotPage.Locator(".virt-tabs .po-chip", new() { HasText = "Tune" }).First;
                await tuneTab.WaitForAsync(new() { Timeout = 15_000 });
                await tuneTab.ClickAsync();

                var rightChip = poRobotPage.Locator(".scope-picker .po-chip", new() { HasText = "Right" }).First;
                if (await rightChip.CountAsync() > 0 && await rightChip.IsVisibleAsync())
                {
                    await rightChip.ClickAsync();
                    Log("  Selected Right (+0.5) leg command.");
                }

                var durationInput = poRobotPage.Locator("input[aria-label='Stage duration in seconds'], [aria-label='Stage duration in seconds'] input").First;
                await durationInput.WaitForAsync(new() { Timeout = 15_000 });
                await durationInput.FillAsync("3");
                await durationInput.PressAsync("Tab");

                var previewBtn = poRobotPage.Locator(".hs-col--virtual .rc-act__btn--big").First;
                await previewBtn.WaitForAsync(new() { Timeout = 15_000 });
                var previewLabel = (await previewBtn.InnerTextAsync()).Trim();
                Log($"  Clicking PoRobotTrain preview button: '{previewLabel}'...");
                await previewBtn.ClickAsync();

                var toast = poRobotPage.Locator(".rc-toast--virtual").First;
                var deadline = DateTimeOffset.UtcNow.AddSeconds(90);
                var finishedCleanly = false;
                var lastToast = "";
                while (DateTimeOffset.UtcNow < deadline)
                {
                    if (await toast.CountAsync() > 0)
                    {
                        var text = (await toast.InnerTextAsync()).Replace('\n', ' ').Trim();
                        var cls = await toast.GetAttributeAsync("class") ?? "";
                        if (text != lastToast)
                        {
                            Log($"  PoRobotTrain toast: {text}");
                            lastToast = text;
                        }
                        if (text.Contains("Virtual preview finished cleanly", StringComparison.OrdinalIgnoreCase))
                        {
                            finishedCleanly = true;
                            break;
                        }
                        if (text.Contains("stopped:", StringComparison.OrdinalIgnoreCase) || cls.Contains("why", StringComparison.Ordinal))
                            throw new InvalidOperationException($"PoRobotTrain virtual preview failed: {text}");
                    }
                    await Task.Delay(500);
                }

                finishedCleanly.Should().BeTrue($"PoRobotTrain 3D preview must finish cleanly within 90 s (last toast: {lastToast})");
                var benchFacts = (await poRobotPage.Locator(".hs-col--virtual .bench-facts").First.InnerTextAsync()).Replace('\n', ' ').Trim();
                Log($"  PoRobotTrain 3D preview passed. Bench facts: {benchFacts}");
            }
            finally
            {
                try
                {
                    await poRobotGuard.DisposeAsync();
                }
                catch (Exception ex)
                {
                    poGuardException = ex;
                }
                finally
                {
                    await poRobotPage.CloseAsync();
                }
            }

            if (poGuardException is not null)
                ExceptionDispatchInfo.Capture(poGuardException).Throw();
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
                        Log("Cleanup: removing Playground copy, test R1 behaviour, run folders, and PoRobotTrain test brain...");
                        await RemoveLeftoversAsync(page, baseUrl, brainName);
                    }
                    catch (Exception ex)
                    {
                        Log($"  API cleanup warning: {ex.Message}");
                    }

                    CleanRunFolders(repoRoot);
                    CleanPoRobotTrainBrain(poRobotRoot, brainName);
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

    private async Task<ILocator> WaitForView3DAsync(IPage page, string baseUrl, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        var last = "";
        var headers = new Dictionary<string, string> { ["X-Fake-User"] = "browser-test" };
        while (DateTimeOffset.UtcNow < deadline)
        {
            // Fail fast via inventory API: /global/home row text can show "Queued" even after a training run failed.
            try
            {
                var invResp = await page.Context.APIRequest.GetAsync($"{baseUrl}/api/global/inventory", new() { Headers = headers });
                if (invResp.Ok)
                {
                    var invRoot = JsonNode.Parse(await invResp.TextAsync());
                    if (invRoot?["items"] is JsonArray invItems)
                    {
                        var failedRun = invItems.OfType<JsonObject>().FirstOrDefault(item =>
                            string.Equals(item["category"]?.GetValue<string>(), "training", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(item["behaviourId"]?.GetValue<string>(), BehaviourId, StringComparison.OrdinalIgnoreCase)
                            && string.IsNullOrWhiteSpace(item["policySha256"]?.GetValue<string>())
                            && item["status"]?.GetValue<string>() is "Failed" or "Stopped");
                        if (failedRun is not null)
                        {
                            var st = failedRun["status"]?.GetValue<string>();
                            var det = failedRun["details"]?.GetValue<string>();
                            var id = failedRun["id"]?.GetValue<string>();
                            throw new InvalidOperationException($"R1 stand training {id} ended with status '{st}' ({det}).");
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is PlaywrightException or JsonException)
            {
                // Transient poll error: keep checking UI.
            }

            await EnsureModelExpandedAsync(page, ModelId);
            var viewBtn = page.Locator($"button[aria-label='View 3D: {BehaviourTitle}']").First;
            if (await viewBtn.CountAsync() > 0 && await viewBtn.IsVisibleAsync())
            {
                // Make sure the run isn't still actively training before clicking View 3D.
                var row = page.Locator(".unite-child-grid tbody tr", new() { HasText = BehaviourTitle }).First;
                var rowTxt = await row.CountAsync() > 0 ? (await row.InnerTextAsync()).Replace('\n', ' ').Trim() : "";
                if (!rowTxt.Contains("Training now", StringComparison.OrdinalIgnoreCase)
                    && !rowTxt.Contains("Running", StringComparison.OrdinalIgnoreCase))
                    return viewBtn;
            }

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
                    throw new InvalidOperationException($"R1 stand training did not finish cleanly: {rowText}");
            }

            await Task.Delay(TimeSpan.FromSeconds(15));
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

    private sealed record PublishedBrain(string Name, string PolicySha256, bool Ready, string Scope, string Diagnostics);

    private static async Task<PublishedBrain> WaitForPublishedBrainAsync(string sandboxDir, TimeSpan timeout)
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
                            if (name is not null
                                && name.Contains(ModelId, StringComparison.OrdinalIgnoreCase)
                                && name.Contains(Marker, StringComparison.OrdinalIgnoreCase))
                            {
                                var sha = b?["policy_sha256"]?.GetValue<string>() ?? "";
                                var ready = b?["ready"]?.GetValue<bool>() == true;
                                var scope = b?["scope"]?.GetValue<string>() ?? "";
                                var diag = ReadPublishDiagnostics(sandboxDir, sha);
                                return new PublishedBrain(name, sha, ready, scope, diag);
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or JsonException)
                {
                    // Writer may still be flushing.
                }
            }

            await Task.Delay(1000);
        }

        throw new TimeoutException($"No published test brain for '{ModelId}' appeared in {brainsPath} within {timeout.TotalSeconds:0} s.");
    }

    private static string ReadPublishDiagnostics(string sandboxDir, string sha)
    {
        if (string.IsNullOrWhiteSpace(sha))
            return "";
        var cacheDir = Path.Combine(sandboxDir, "brains_cache", ModelId, sha);
        var parts = new List<string>();
        try
        {
            var sidecarPath = Path.Combine(cacheDir, "policy.json");
            if (File.Exists(sidecarPath))
            {
                var sc = JsonNode.Parse(File.ReadAllText(sidecarPath))?.AsObject();
                if (sc?["not_ready_reasons"] is JsonArray reasons && reasons.Count > 0)
                    parts.Add("not_ready_reasons: " + string.Join(" | ", reasons.Select(r => r?.ToString())));
            }

            var cardPath = Path.Combine(cacheDir, "policy.training.json");
            if (File.Exists(cardPath))
            {
                var card = JsonNode.Parse(File.ReadAllText(cardPath))?.AsObject();
                if (card?["eval"]?["corners"] is JsonObject corners)
                {
                    foreach (var kv in corners)
                    {
                        var c = kv.Value as JsonObject;
                        var pass = c?["pass"]?.GetValue<bool>() == true;
                        parts.Add($"corner {kv.Key}: pass={pass} track_rms={c?["track_rms_rad"]} peak_torque={c?["peak_torque_frac"]} peak_speed={c?["peak_joint_speed_rad_s"]} limit_hits={c?["joint_limit_hits_per_min"]} falls={c?["falls_per_min"]}");
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            parts.Add($"(diag read error: {ex.Message})");
        }
        return string.Join("\n", parts);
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

        ready.Should().NotBeNull("the spawned R1 stand brain must finish loading in The Playground");
        return new PlaygroundWatch(readouts.Count > 1 || pictureChanged, max, readouts.Count, pictureChanged, ready!);
    }

    private async Task RemoveLeftoversAsync(IPage page, string baseUrl, string? brainName)
    {
        AssertTestOwned(BehaviourId);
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
                if (id is not null
                    && (string.Equals(id, BehaviourId, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(id, LegacyRightLegId, StringComparison.OrdinalIgnoreCase)))
                {
                    AssertTestOwned(id);
                    var url = $"{baseUrl}/api/global/behaviours/{Uri.EscapeDataString(id)}";
                    await api.PostAsync($"{url}/stop", new() { Headers = headers });
                    await api.DeleteAsync(url, new() { Headers = headers });
                    Log($"  Deleted behaviour {id}.");
                }
            }
        }
    }

    private void CleanRunFolders(string repoRoot)
    {
        var runsRoot = Path.Combine(repoRoot, "unite", "behaviour_runs");
        if (!Directory.Exists(runsRoot))
            return;
        var prefix = BehaviourId + "_";
        var legacyPrefix = LegacyRightLegId + "_";
        foreach (var dir in Directory.EnumerateDirectories(runsRoot))
        {
            var name = Path.GetFileName(dir);
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && !name.StartsWith(legacyPrefix, StringComparison.OrdinalIgnoreCase))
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

    private void CleanPoRobotTrainBrain(string poRobotRoot, string? brainName)
    {
        var brainsRoot = Path.Combine(poRobotRoot, "unite", "brains");
        if (!Directory.Exists(brainsRoot))
            return;

        var removed = false;
        foreach (var dir in Directory.EnumerateDirectories(brainsRoot))
        {
            var name = Path.GetFileName(dir);
            var isTarget = (brainName is not null && string.Equals(name, brainName, StringComparison.OrdinalIgnoreCase))
                           || name.StartsWith(BehaviourId, StringComparison.OrdinalIgnoreCase)
                           || name.StartsWith(LegacyRightLegId, StringComparison.OrdinalIgnoreCase);
            if (!isTarget)
                continue;
            AssertTestOwned(name);
            try
            {
                Directory.Delete(dir, recursive: true);
                removed = true;
                Log($"  Removed PoRobotTrain test brain {name}.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log($"  PoRobotTrain brain cleanup warning ({name}): {ex.Message}");
            }
        }

        if (!removed)
            return;

        var py = Path.Combine(poRobotRoot, ".venv", "Scripts", "python.exe");
        var regScript = Path.Combine(poRobotRoot, "scripts", "agent_registry.py");
        if (File.Exists(py) && File.Exists(regScript))
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo(py, $"\"{regScript}\"")
                {
                    WorkingDirectory = poRobotRoot,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                p?.WaitForExit(30_000);
                Log($"  Refreshed PoRobotTrain agents/registry.json (exit {p?.ExitCode}).");
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Log($"  Registry refresh warning: {ex.Message}");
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
