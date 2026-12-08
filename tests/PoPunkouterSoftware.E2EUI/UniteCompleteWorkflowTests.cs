using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit.Abstractions;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>
/// Opt-in gate for the full UNITE 6-step Chrome workflow test: skipped during normal fast E2EUI sweeps unless
/// <c>E2E_UNITE_WORKFLOW=1</c> is set (via <c>pwsh ./scripts/e2e-unite-chrome.ps1</c>).
/// </summary>
public sealed class UniteWorkflowFactAttribute : FactAttribute
{
    public UniteWorkflowFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("E2E_UNITE_WORKFLOW") != "1")
        {
            Skip = "Full UNITE Chrome workflow test is opt-in. Run: pwsh ./scripts/e2e-unite-chrome.ps1";
            return;
        }

        using var http = LiveAppProbe.NewClient();
        if (!LiveAppProbe.IsLive(http))
            Skip = LiveAppProbe.NoAppReason;
    }
}

/// <summary>
/// Complete 6-step UNITE workflow driven purely through Chrome (Playwright) against the local PC dev server,
/// verifying every step end-to-end and cleaning up all local, consumer-repo, and Azure brain-store artifacts afterward:
///   1. /global/discover   — Create a non-skinned 3-segment worm from code + verify live 3D preview + build UNITE contract
///   2. /global/behaviours — Add the Crawl behaviour from Ready to add and pick it
///   3. /global/start      — Start release-tier GPU training on This laptop (MuJoCo Warp)
///   4. /global/training   — Monitor until Finished and click View in 3D
///   5. /global/results    — Verify 10/10 corners + portable contract, Watch live 3D WASM+ONNX player, Mark Complete
///   6. /global/export     — Adopt &amp; Export to PoBasketballUnreal with UE5 presets + Prove it works in the app
///   7. Cleanup            — Delete model via Step 1 UI, remove test brain &amp; blobs from stpobrains, revert PoBasketballUnreal
/// </summary>
public sealed class UniteCompleteWorkflowTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string ModelId = "e2e_chrome_spider";
    private const string TargetRepo = "PoBasketballUnreal";
    private static readonly string BaseUrl = LiveApp.BaseUrl;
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

    [UniteWorkflowFact]
    [Trait("Category", "FullUniteWorkflow")]
    public async Task CompleteUniteWorkflow_CreateTrainWatchApproveExportAndCleanup_InChrome()
    {
        var keepArtifacts = Environment.GetEnvironmentVariable("E2E_KEEP_ARTIFACTS") == "1";
        var isSandbox = Environment.GetEnvironmentVariable("UNITE_SANDBOX") == "1";
        var repoRoot = FindRepoRoot();
        var workspaceRoot = Directory.GetParent(repoRoot)!.FullName;
        var basketballRoot = Path.Combine(workspaceRoot, TargetRepo);
        Directory.Exists(basketballRoot).Should().BeTrue($"{TargetRepo} must exist beside PoPunkouterSoftware at {basketballRoot}");

        var page = await _browser.NewPageAsync(new()
        {
            ViewportSize = new() { Width = 1440, Height = 1000 },
        });
        await GlobalPlaywrightHelper.RouteFakeUserAsync(page, BaseUrl);

        string? behaviourId = null;
        string? runId = null;
        string? brainName = null;
        Exception? guardException = null;
        // Allow SignalR's initial WebSocket upgrade probe (Playwright HTTP routes cannot attach X-Fake-User to WS frames,
        // so SignalR cleanly falls back to LongPolling where X-Fake-User IS attached and live push works).
        var guard = PlaywrightErrorGuard.Watch(page, "/hubs/refresh");

        try
        {
            // ── Step 1: /global/discover — Create non-skinned Spider model + 3D preview + UNITE build ──
            Log("Step 1: Opening /global/discover and creating non-skinned 8-legged spider model...");
            await page.GotoAsync($"{BaseUrl}/global/discover", new() { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 60_000 });
            await page.GetByRole(AriaRole.Heading, new() { Name = "Step 1 · Pick model" }).WaitForAsync(new() { Timeout = 30_000 });

            var addBtn = page.Locator("button.discover-add-model");
            await addBtn.WaitForAsync(new() { Timeout = 15_000 });
            await addBtn.ClickAsync();

            var panel = page.Locator(".model-import");
            await panel.WaitForAsync(new() { Timeout = 15_000 });

            var modeDropdown = panel.Locator(".rz-dropdown[aria-label='How to add the model']");
            await modeDropdown.WaitForAsync(new() { Timeout = 15_000 });
            await RadzenUi.PickAsync(page, modeDropdown, "Quick preset from code (worm, spider, chair, cabinet)");

            var presetDropdown = panel.Locator(".rz-dropdown[aria-label='Kind of non-skinned preset']");
            await presetDropdown.WaitForAsync(new() { Timeout = 15_000 });
            await RadzenUi.PickAsync(page, presetDropdown, "Spider (articulated legs)");

            var idInput = panel.Locator("input[name='mp-id']");
            await idInput.WaitForAsync(new() { Timeout = 15_000 });
            await idInput.FillAsync(ModelId);

            // Allow overwriting if a prior interrupted run left the model id on disk.
            await panel.Locator("label[for='mp-force']").ClickAsync();

            // Verify live Three.js 3D preview before building.
            await panel.GetByRole(AriaRole.Button, new() { Name = "Preview in 3D" }).ClickAsync();
            var previewCanvas = panel.Locator("canvas.model-preview__canvas");
            await previewCanvas.WaitForAsync(new() { Timeout = 60_000 });
            var previewStats = await panel.Locator(".model-preview__bar").InnerTextAsync();
            Log($"  3D preview rendered: {previewStats.Trim()}");
            previewStats.Should().Contain("arachnid").And.Contain("24 motors");

            // Build the model into UNITE (creature.xml, contract.json, role_map.json, gallery gif).
            await panel.GetByRole(AriaRole.Button, new() { Name = "Build the model" }).ClickAsync();
            var doneBox = panel.Locator(".model-import__done");
            await doneBox.WaitForAsync(new() { Timeout = 180_000 });
            var doneText = await doneBox.InnerTextAsync();
            Log($"  Build complete: {doneText.Trim()}");
            doneText.Should().Contain($"{ModelId} is ready in UNITE.");

            // Navigate to Step 2 via the drawer's "Pick this model" link.
            await doneBox.Locator("a.po-link-btn").ClickAsync();

            // ── Step 2: /global/behaviours — Add Stand behaviour (arachnid catalog skill) and pick it ──
            Log("Step 2: Adding Stand behaviour on /global/behaviours...");
            await page.GetByRole(AriaRole.Heading, new() { Name = "Step 2 · Pick behaviour" }).WaitForAsync(new() { Timeout = 30_000 });

            var pickLink = page.Locator("a.behaviours-pick").First;
            if (await pickLink.CountAsync() == 0)
            {
                var addStand = page.Locator("button[aria-label='Add Stand']");
                await addStand.WaitForAsync(new() { Timeout = 20_000 });
                await addStand.ClickAsync();

                var submitBehaviour = page.Locator("form.behaviour-form button[type='submit']");
                await submitBehaviour.WaitForAsync(new() { Timeout = 15_000 });
                await submitBehaviour.ClickAsync();
            }

            await pickLink.WaitForAsync(new() { Timeout = 30_000 });
            var pickHref = await pickLink.GetAttributeAsync("href") ?? "";
            var bMatch = Regex.Match(pickHref, @"[?&]behaviour=([^&]+)");
            bMatch.Success.Should().BeTrue($"Pick link href '{pickHref}' should carry ?behaviour=");
            behaviourId = Uri.UnescapeDataString(bMatch.Groups[1].Value);
            Log($"  Picked behaviour '{behaviourId}' ({pickHref})");

            await pickLink.ClickAsync();

            // ── Step 3: /global/start — Launch release-tier GPU training on This laptop ──
            Log("Step 3: Starting release-tier GPU training on /global/start...");
            await page.GetByRole(AriaRole.Heading, new() { Name = "Step 3 · Start training" }).WaitForAsync(new() { Timeout = 30_000 });

            var startSection = page.Locator(".training-start");
            await startSection.WaitForAsync(new() { Timeout = 20_000 });

            // Choose "This laptop" radio option (MuJoCo Warp GPU).
            await startSection.GetByText("This laptop", new() { Exact = true }).ClickAsync();
            await startSection.GetByText("NVIDIA GPU", new() { Exact = false }).WaitForAsync(new() { Timeout = 15_000 });

            // Click the primary Start button (Quick test stays unchecked -> release tier -> portable: true).
            var startBtn = startSection.Locator(".behaviour-actions").First.Locator("button").First;
            var startLabel = (await startBtn.InnerTextAsync()).Trim();
            Log($"  Clicking '{startLabel}'...");
            await startBtn.ClickAsync();

            var runningSection = page.Locator(".training-now");
            await runningSection.WaitForAsync(new() { Timeout = 30_000 });
            runId = (await runningSection.Locator(".global-mono").First.InnerTextAsync()).Trim();
            runId.Should().NotBeNullOrWhiteSpace("Step 3 must show the newly started laptop run id");
            Log($"  Training running: runId={runId}");

            // Navigate to Step 4 via the in-page link.
            await runningSection.Locator("a", new() { HasTextString = "Step 4" }).ClickAsync();

            // ── Step 4: /global/training — Wait for live SignalR push to Finished and open Step 5 ──
            Log($"Step 4: Monitoring training on /global/training (SignalR live push, sandbox={isSandbox})...");
            await page.GetByRole(AriaRole.Heading, new() { Name = "Step 4 · Training status" }).WaitForAsync(new() { Timeout = 30_000 });

            var deadline = DateTimeOffset.UtcNow.AddMinutes(isSandbox ? 5 : 25);
            var pollInterval = TimeSpan.FromSeconds(isSandbox ? 3 : 15);
            var finished = false;
            while (DateTimeOffset.UtcNow < deadline)
            {
                var row = page.Locator(".training-progress-grid tbody tr").First;
                if (await row.CountAsync() > 0)
                {
                    var rowText = (await row.InnerTextAsync()).Replace('\n', ' ').Trim();
                    Log($"  [{DateTimeOffset.UtcNow:HH:mm:ss}] Step 4 row: {rowText}");
                    if (rowText.Contains("Finished", StringComparison.OrdinalIgnoreCase))
                    {
                        finished = true;
                        break;
                    }

                    if (rowText.Contains("Failed", StringComparison.OrdinalIgnoreCase)
                        || rowText.Contains("Stopped", StringComparison.OrdinalIgnoreCase))
                    {
                        var note = await row.Locator("[title]").First.GetAttributeAsync("title") ?? "";
                        throw new InvalidOperationException($"Training did not finish cleanly: {rowText} (note: {note})");
                    }
                }

                await Task.Delay(pollInterval);
                var refreshBtn = page.Locator(".global-toolbar").GetByRole(AriaRole.Button, new() { Name = "Refresh" });
                if (await refreshBtn.IsEnabledAsync())
                    await refreshBtn.ClickAsync();
            }

            finished.Should().BeTrue($"Run '{runId}' must finish before deadline");

            var view3dLink = page.Locator(".training-progress-grid a", new() { HasTextString = "View in 3D" }).First;
            await view3dLink.WaitForAsync(new() { Timeout = 15_000 });
            await view3dLink.ClickAsync();

            // ── Step 5: /global/results — Verify contract, Watch in 3D, Mark Complete ──
            Log("Step 5: Verifying trained brain, watching 3D player, and Marking Complete...");
            await page.GetByRole(AriaRole.Heading, new() { Name = "Step 5 · View finished behaviour" }).WaitForAsync(new() { Timeout = 30_000 });

            var resultItem = page.Locator(".results-item").First;
            await resultItem.WaitForAsync(new() { Timeout = 20_000 });
            var resultText = await resultItem.InnerTextAsync();
            Log($"  Step 5 summary: {resultText.Replace('\n', ' ').Trim()}");
            resultText.Should().Contain("meets the contract");
            if (!isSandbox)
            {
                resultText.Should().Contain("portable");
                var cornerLabel = await resultItem.Locator(".corner-grid").GetAttributeAsync("aria-label") ?? "";
                Log($"  10-environment grid: {cornerLabel}");
                cornerLabel.Should().Contain("10 of 10 held up");
            }

            // Step 5 auto-opens the live browser 3D player for the selected run (or click "Watch in 3D" if collapsed).
            var watchBtn = resultItem.GetByRole(AriaRole.Button, new() { Name = "Watch in 3D" });
            if (await watchBtn.CountAsync() > 0)
                await watchBtn.ClickAsync();
            await page.Locator("canvas.ul-canvas").WaitForAsync(new() { Timeout = 45_000 });
            var clockEl = page.Locator(".ul-hud-clock");
            await clockEl.WaitForAsync(new() { Timeout = 45_000 });
            var simTime = await WaitForSimTimeAsync(clockEl, minSeconds: 0.25, timeoutSeconds: 30);
            Log($"  Live 3D WASM+ONNX player running: t = {simTime.ToString("0.00", CultureInfo.InvariantCulture)} s");
            simTime.Should().BeGreaterThanOrEqualTo(0.25);

            // Mark Complete (publishes to local cache / stpobrains + generates run report + updates brains index).
            await resultItem.Locator("button", new() { HasTextString = "Mark Complete" }).ClickAsync();
            await resultItem.Locator("button", new() { HasTextString = "Yes, mark Complete" }).ClickAsync();

            var exportLink = resultItem.Locator("a", new() { HasTextString = "Export to repos" }).First;
            await exportLink.WaitForAsync(new() { Timeout = 180_000 });
            brainName = $"{behaviourId}_v1";
            Log($"  Marked Complete as '{brainName}'; opening Step 6...");
            await exportLink.ClickAsync();

            // ── Step 6: /global/export — Adopt & Export to PoBasketballUnreal + Prove it works ──
            Log($"Step 6: Adopting & exporting '{brainName}' to {TargetRepo} on /global/export...");
            await page.GetByRole(AriaRole.Heading, new() { Name = "Step 6 · Export to repos" }).WaitForAsync(new() { Timeout = 30_000 });

            var exportRow = page.Locator(".results-item").Filter(new() { HasTextString = brainName }).First;
            await exportRow.WaitForAsync(new() { Timeout = 20_000 });

            var repoDropdown = exportRow.Locator(".rz-dropdown.results-target");
            await RadzenUi.PickAsync(page, repoDropdown, TargetRepo);

            // Click Adopt & Export (Auto-adopt, Prove it works in the app, and UE5 presets all default to checked).
            var adoptExportBtn = exportRow.Locator("button", new() { HasTextString = "Adopt & Export" });
            await adoptExportBtn.WaitForAsync(new() { Timeout = 15_000 });
            await adoptExportBtn.ClickAsync();

            var acceptPanel = exportRow.Locator(".accept-panel");
            await acceptPanel.WaitForAsync(new() { Timeout = 240_000 });

            var tone = await acceptPanel.GetAttributeAsync("data-tone");
            var acceptText = (await acceptPanel.InnerTextAsync()).Replace('\n', ' ').Trim();
            Log($"  Step 6 acceptance panel (tone={tone}): {acceptText}");
            tone.Should().Be("good", $"Step 6 acceptance in {TargetRepo} failed: {acceptText}");
            acceptText.Should().Contain($"Works in {TargetRepo}");

            var failedChecks = await acceptPanel.Locator(".accept-checks li[data-ok='false']").CountAsync();
            failedChecks.Should().Be(0, "every Step 6 acceptance check must pass");

            var clipImg = acceptPanel.Locator("img.accept-clip");
            await clipImg.WaitForAsync(new() { Timeout = 30_000 });
            var clipWidth = await clipImg.EvaluateAsync<int>("img => img.complete ? img.naturalWidth : 0");
            clipWidth.Should().BeGreaterThan(0, "acceptance proof GIF must render in Chrome");

            // Verify exported files landed cleanly in PoBasketballUnreal.
            var exportedBrainDir = Path.Combine(basketballRoot, "unite", "brains", brainName);
            File.Exists(Path.Combine(exportedBrainDir, "policy.onnx")).Should().BeTrue();
            File.Exists(Path.Combine(exportedBrainDir, "policy.json")).Should().BeTrue();
            File.Exists(Path.Combine(exportedBrainDir, "policy.training.json")).Should().BeTrue();
            File.Exists(Path.Combine(exportedBrainDir, "train_log.csv")).Should().BeTrue();
            File.Exists(Path.Combine(basketballRoot, "sim", "unite", $"{ModelId}.gen.py")).Should().BeTrue();
            File.ReadAllText(Path.Combine(basketballRoot, "contracts.lock.json")).Should().Contain($"\"{ModelId}\"");
            Log($"  Verified exported brain + adopted contract in {TargetRepo}.");

            // ── Step 7a: Undeploy from PoBasketballUnreal, then delete model via Step 1 UI (verifies Delete model button too) ──
            if (!keepArtifacts)
            {
                Log($"Step 7a: Reverting {TargetRepo} export, then deleting test model via Step 1 UI...");
                RevertTargetRepo(basketballRoot, brainName);
                await DeleteModelViaUiAsync(page);
            }
        }
        finally
        {
            // Dispose error guard before closing page, and always run disk/Azure cleanup afterward even if guard fails.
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
                await page.CloseAsync();
                if (!keepArtifacts)
                {
                    CleanupEverything(repoRoot, basketballRoot, runId, brainName, isSandbox);
                }
            }
        }

        if (guardException is not null)
            ExceptionDispatchInfo.Capture(guardException).Throw();
    }

    private async Task DeleteModelViaUiAsync(IPage page)
    {
        await page.GotoAsync($"{BaseUrl}/global/discover", new() { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 60_000 });
        var card = page.Locator($"article[aria-label='Robot model {ModelId}']");
        if (await card.CountAsync() == 0)
            return;

        await card.Locator("button", new() { HasTextString = "Delete model" }).ClickAsync();
        await card.Locator("button", new() { HasTextString = "Yes, delete model" }).ClickAsync();
        await card.WaitForAsync(new() { State = WaitForSelectorState.Detached, Timeout = 60_000 });
        var status = await page.Locator(".discover-delete-done").InnerTextAsync();
        Log($"  UI delete succeeded: {status.Trim()}");
    }

    private static async Task<double> WaitForSimTimeAsync(ILocator clockEl, double minSeconds, int timeoutSeconds)
    {
        var end = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
        double last = 0;
        while (DateTimeOffset.UtcNow < end)
        {
            var text = await clockEl.InnerTextAsync();
            var m = Regex.Match(text, @"t\s*=\s*([0-9]+(?:\.[0-9]+)?)\s*s");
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

    private void CleanupEverything(string repoRoot, string basketballRoot, string? runId, string? brainName, bool isSandbox)
    {
        Log($"Step 7b: Running full cleanup (sandbox={isSandbox})...");
        var py = ResolvePython(repoRoot);
        var uniteDir = Path.Combine(repoRoot, "docs", "unite");
        var toolsDir = Path.Combine(uniteDir, "tools");

        // 1. Signal STOP if a laptop training process is somehow still active.
        if (!string.IsNullOrWhiteSpace(runId))
        {
            var runDir = Path.Combine(uniteDir, "behaviour_runs", runId);
            if (Directory.Exists(runDir))
            {
                Try(() => File.WriteAllText(Path.Combine(runDir, "STOP"), "e2e-cleanup"));
                Thread.Sleep(1500);
                Try(() => Directory.Delete(runDir, recursive: true));
            }
        }

        // 2. Remove published brain from index / Azure stpobrains (in sandbox mode, only the temp sandbox dir is used).
        if (!isSandbox)
        {
            if (!string.IsNullOrWhiteSpace(brainName))
            {
                var brainsJson = Path.Combine(uniteDir, "brains.json");
                if (File.Exists(brainsJson) && File.ReadAllText(brainsJson).Contains($"\"{brainName}\"", StringComparison.Ordinal))
                {
                    RunTool(py, $"\"{Path.Combine(toolsDir, "brains.py")}\" remove {brainName}", toolsDir);
                }
            }

            var azExe = FindOnPath("az.cmd") ?? FindOnPath("az");
            if (azExe is not null)
            {
                RunTool(
                    azExe,
                    $"storage blob delete-batch -s brains --pattern \"_models/{ModelId}/*\" --account-name stpobrains --auth-mode login --only-show-errors",
                    repoRoot);
            }
        }
        else if (Environment.GetEnvironmentVariable("UNITE_SANDBOX_DIR") is { Length: > 0 } sandboxDir)
        {
            TryDeleteDir(sandboxDir);
        }

        // 4. Delete leftover creature folder, gallery files, run reports, and acceptance folder in PoPunkouterSoftware.
        TryDeleteDir(Path.Combine(uniteDir, "creatures", ModelId));
        if (!string.IsNullOrWhiteSpace(brainName))
            TryDeleteDir(Path.Combine(uniteDir, "accept_runs", TargetRepo, brainName));

        var galleryDir = Path.Combine(repoRoot, "src", "PoPunkouterSoftware.Api", "App_Data", "global", "unite_gallery");
        if (Directory.Exists(galleryDir))
        {
            foreach (var f in Directory.GetFiles(galleryDir, $"{ModelId}.*"))
                Try(() => File.Delete(f));
            var rtDir = Path.Combine(galleryDir, "runtime");
            if (Directory.Exists(rtDir))
            {
                foreach (var f in Directory.GetFiles(rtDir, $"{ModelId}.*"))
                    Try(() => File.Delete(f));
            }
        }

        var reportsDir = Path.Combine(uniteDir, "run_reports");
        if (Directory.Exists(reportsDir))
        {
            foreach (var f in Directory.GetFiles(reportsDir, $"*{ModelId}*"))
                Try(() => File.Delete(f));
        }

        // 5. Revert PoBasketballUnreal artifacts (contracts.lock.json, gen.py, pycache, brain dir, registry).
        RevertTargetRepo(basketballRoot, brainName);

        // 6. Refresh local snapshots (App_Data/global/unite.json and brains.json) so git/dev state matches.
        var buildScript = Path.Combine(repoRoot, "scripts", "global", "build_global_data.py");
        RunTool(py, $"-X utf8 \"{buildScript}\" --only unite", repoRoot);
        if (!isSandbox)
            RunTool(py, $"-X utf8 \"{buildScript}\" --only brains", repoRoot);
        Log("Cleanup complete.");
    }

    private static void RevertTargetRepo(string basketballRoot, string? brainName)
    {
        if (!string.IsNullOrWhiteSpace(brainName))
            TryDeleteDir(Path.Combine(basketballRoot, "unite", "brains", brainName));

        Try(() =>
        {
            var genPy = Path.Combine(basketballRoot, "sim", "unite", $"{ModelId}.gen.py");
            if (File.Exists(genPy))
                File.Delete(genPy);
            var pyCache = Path.Combine(basketballRoot, "sim", "unite", "__pycache__");
            if (Directory.Exists(pyCache))
            {
                foreach (var f in Directory.GetFiles(pyCache, $"{ModelId}.*"))
                    File.Delete(f);
            }
        });

        Try(() => RemoveCreatureFromLock(Path.Combine(basketballRoot, "contracts.lock.json"), ModelId));
        if (!string.IsNullOrWhiteSpace(brainName))
            Try(() => RemovePolicyFromRegistry(Path.Combine(basketballRoot, "agents", "registry.json"), brainName));
    }

    private static void RemoveCreatureFromLock(string lockPath, string creatureId)
    {
        if (!File.Exists(lockPath))
            return;
        var root = JsonNode.Parse(File.ReadAllText(lockPath)) as JsonObject;
        if (root?["creatures"] is not JsonArray arr)
            return;
        var changed = false;
        for (var i = arr.Count - 1; i >= 0; i--)
        {
            if (string.Equals(arr[i]?["id"]?.GetValue<string>(), creatureId, StringComparison.Ordinal))
            {
                arr.RemoveAt(i);
                changed = true;
            }
        }

        if (changed)
            File.WriteAllText(lockPath, root.ToJsonString(PrettyJson) + "\n");
    }

    private static void RemovePolicyFromRegistry(string registryPath, string brainName)
    {
        if (!File.Exists(registryPath))
            return;
        var root = JsonNode.Parse(File.ReadAllText(registryPath)) as JsonObject;
        if (root?["policies"] is not JsonArray arr)
            return;
        var changed = false;
        for (var i = arr.Count - 1; i >= 0; i--)
        {
            if (string.Equals(arr[i]?["name"]?.GetValue<string>(), brainName, StringComparison.Ordinal))
            {
                arr.RemoveAt(i);
                changed = true;
            }
        }

        if (changed)
            File.WriteAllText(registryPath, root.ToJsonString(PrettyJson) + "\n");
    }

    private static string ResolvePython(string repoRoot)
    {
        var venvPy = Path.Combine(repoRoot, "scripts", "global", ".local", "envs", "robottrain", "Scripts", "python.exe");
        return File.Exists(venvPy) ? venvPy : "python";
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PoPunkouterSoftware.sln"))
                || Directory.Exists(Path.Combine(dir.FullName, "docs", "unite")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate PoPunkouterSoftware repository root.");
    }

    private static string? FindOnPath(string exe)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), exe);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private void RunTool(string fileName, string arguments, string workingDir)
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
                return;
            var stdout = p.StandardOutput.ReadToEnd();
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(120_000);
            if (p.ExitCode != 0)
                Log($"  Cleanup command exited {p.ExitCode}: {fileName} {arguments}\n{stdout}\n{stderr}");
        }
        catch (Exception ex)
        {
            Log($"  Cleanup command warning ({fileName}): {ex.Message}");
        }
    }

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
        catch
        {
            // Best-effort cleanup so later cleanup steps still execute.
        }
    }

    private void Log(string message) => output.WriteLine(message);
}
