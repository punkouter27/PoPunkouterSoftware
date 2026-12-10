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
/// Complete single-page UNITE workflow driven purely through Chrome (Playwright) on <c>/global/home</c> (UNITE Home)
/// against the local PC dev server, using a programmatically generated 3-segment worm that learns to move forward:
///   1. Create model  — + Add model drawer -> 3-segment worm preset -> live 3D preview -> build UNITE contract
///   2. Add behaviour — + Behaviour drawer under the worm model -> "Move forward" (crawl)
///   3. Train         — 2. Train tab in right Inspector -> launch laptop training + monitor until Finished on /global/home
///   4. Watch & Pack  — 3. Test in 3D -> verify live 3D WASM+ONNX player -> Mark Complete
///   5. Deploy        — 4. Ship tab -> check PoBasketballUnreal -> Copy &amp; check + verify acceptance clip &amp; files
///   6. Cleanup       — Revert PoBasketballUnreal, delete worm model on /global/home UI, purge sandbox/test artifacts
/// </summary>
public sealed class UniteCompleteWorkflowTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string ModelId = "e2e_chrome_worm";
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
        await GlobalPlaywrightHelper.RouteFakeUserAsync(page, BaseUrl, stubRefreshHub: false);

        string? runId = null;
        string? brainName = null;
        var hadDeployedJson = File.Exists(Path.Combine(basketballRoot, "unite", "deployed.json"));
        var hadUniteData = Directory.Exists(Path.Combine(basketballRoot, "unite", "data"));
        Exception? guardException = null;
        // Allow SignalR's initial WebSocket upgrade probe (Playwright HTTP routes cannot attach X-Fake-User to WS frames,
        // so SignalR cleanly falls back to LongPolling where X-Fake-User IS attached and live push works).
        var guard = PlaywrightErrorGuard.Watch(page, "/hubs/refresh");

        try
        {
            // ── 1. /global/home — Create non-skinned 3-segment worm from code + live 3D preview + build UNITE contract ──
            Log("Step 1: Opening /global/home (UNITE Home) and creating 3-segment worm model...");
            await page.GotoAsync($"{BaseUrl}/global/home", new() { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 60_000 });
            await page.GetByRole(AriaRole.Heading, new() { Name = "UNITE Home", Exact = true }).WaitForAsync(new() { Timeout = 30_000 });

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

            var segInput = panel.Locator("input[name='mp-segments']");
            await segInput.WaitForAsync(new() { Timeout = 15_000 });
            await segInput.FillAsync("3");

            // The model id and "replace" sit under Advanced.
            await panel.Locator("details.model-import__advanced > summary").ClickAsync();
            var idInput = panel.Locator("input[name='mp-id']");
            await idInput.WaitForAsync(new() { Timeout = 15_000 });
            await idInput.FillAsync(ModelId);

            // Allow overwriting if a prior interrupted run left the model id on disk.
            await panel.Locator("label[for='mp-force']").ClickAsync();

            // Verify live Three.js 3D preview before building.
            await panel.GetByRole(AriaRole.Button, new() { Name = "Preview in 3D" }).ClickAsync();
            await panel.Locator("canvas.model-preview__canvas").WaitForAsync(new() { Timeout = 60_000 });
            var previewStats = await panel.Locator(".model-preview__bar").InnerTextAsync();
            Log($"  3D preview rendered: {previewStats.Trim()}");
            previewStats.Should().Contain("worm").And.Contain("4 motors");

            // Build the 3-segment worm into UNITE. The drawer stays open: it says what was built and offers the next step.
            await panel.GetByRole(AriaRole.Button, new() { Name = "Build the model" }).ClickAsync();
            var addBehBtn = panel.GetByRole(AriaRole.Button, new() { Name = "Add a behaviour", Exact = true });
            await addBehBtn.WaitForAsync(new() { Timeout = 180_000 });
            var modelCard = page.Locator($"article[aria-label='Robot model {ModelId}']");
            await modelCard.WaitForAsync(new() { Timeout = 30_000 });
            Log($"  3-segment worm '{ModelId}' created and visible on /global/home.");
            page.Url.Should().Contain("/global/home", "workflow stays on the single UNITE Home page");

            // ── 2. Add "Move forward" (crawl) behaviour: "Add a behaviour" in the same drawer ──
            Log("Step 2: Adding 'Move forward' (crawl) behaviour under e2e_chrome_worm...");
            await addBehBtn.ClickAsync();

            var behForm = page.Locator("form.behaviour-form");
            await behForm.WaitForAsync(new() { Timeout = 15_000 });
            await behForm.Locator("input[name='bf-title']").FillAsync("Move forward");
            await behForm.Locator("textarea[name='bf-requirements']").FillAsync("Crawl forward smoothly in a straight line without tipping over");
            // Blur so OnDescribed infers the 'crawl' skill for a worm before submit.
            await behForm.Locator("textarea[name='bf-requirements']").BlurAsync();
            await behForm.Locator("button[type='submit']").ClickAsync();

            // OnBehaviourSaved closes the drawer, adds Move forward indented under the worm, and opens 2. Train.
            var inspector = page.Locator(".unite-wb__inspector");
            var startSection = inspector.Locator(".training-start");
            await startSection.WaitForAsync(new() { Timeout = 30_000 });
            var childRow = modelCard.Locator(".unite-child-grid tbody tr", new() { HasTextString = "Move forward" }).First;
            await childRow.WaitForAsync(new() { Timeout = 20_000 });
            Log($"  Behaviour 'Move forward' added indented under '{ModelId}' and opened in 2. Train.");

            // ── 3. Launch laptop training in 2. Train tab and monitor until Finished on /global/home ──
            Log($"Step 3: Launching laptop training for '{ModelId}' Move forward (sandbox={isSandbox})...");
            await startSection.GetByText("This laptop", new() { Exact = true }).ClickAsync();
            await startSection.GetByText("NVIDIA GPU", new() { Exact = false }).WaitForAsync(new() { Timeout = 15_000 });

            var startBtn = startSection.Locator(".behaviour-actions").First.Locator("button").First;
            var startLabel = (await startBtn.InnerTextAsync()).Trim();
            Log($"  Clicking '{startLabel}'...");
            await startBtn.ClickAsync();

            var runningSection = inspector.Locator(".training-now");
            await runningSection.WaitForAsync(new() { Timeout = 30_000 });
            runId = (await runningSection.Locator(".global-mono").First.InnerTextAsync()).Trim();
            runId.Should().NotBeNullOrWhiteSpace("2. Train must show the newly started laptop run id");
            Log($"  Training running: runId={runId}");

            // Poll /global/home until the worm's training run row finishes and exposes Watch 3D.
            var deadline = DateTimeOffset.UtcNow.AddMinutes(isSandbox ? 5 : 25);
            var pollInterval = TimeSpan.FromSeconds(isSandbox ? 3 : 15);
            var finished = false;
            while (DateTimeOffset.UtcNow < deadline)
            {
                var runRow = modelCard.Locator(".unite-child-grid tbody tr", new() { HasTextString = runId }).First;
                if (await runRow.CountAsync() > 0)
                {
                    var rowText = (await runRow.InnerTextAsync()).Replace('\n', ' ').Trim();
                    Log($"  [{DateTimeOffset.UtcNow:HH:mm:ss}] Run row: {rowText}");
                    if (rowText.Contains("Finished", StringComparison.OrdinalIgnoreCase)
                        && await runRow.GetByRole(AriaRole.Button, new() { Name = "Watch 3D" }).CountAsync() > 0)
                    {
                        finished = true;
                        break;
                    }

                    if (rowText.Contains("Failed", StringComparison.OrdinalIgnoreCase)
                        || rowText.Contains("Stopped", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException($"Training did not finish cleanly: {rowText}");
                    }
                }

                await Task.Delay(pollInterval);
                var refreshBtn = page.Locator(".unite-home-head-actions").GetByRole(AriaRole.Button, new() { Name = "Refresh" });
                if (await refreshBtn.IsEnabledAsync())
                    await refreshBtn.ClickAsync();
            }

            finished.Should().BeTrue($"Run '{runId}' must finish and expose Watch 3D before deadline");

            // ── 4. Open 3. Test in 3D, watch the live 3D WASM+ONNX player, and Mark Complete ──
            Log("Step 4: Opening 3. Test in 3D, verifying live 3D simulation, and Marking Complete...");
            var finishedRunRow = modelCard.Locator(".unite-child-grid tbody tr", new() { HasTextString = runId }).First;
            await finishedRunRow.GetByRole(AriaRole.Button, new() { Name = "Watch 3D" }).ClickAsync();

            await inspector.Locator("canvas.ul-canvas").WaitForAsync(new() { Timeout = 45_000 });
            var clockEl = inspector.Locator(".ul-hud-clock");
            await clockEl.WaitForAsync(new() { Timeout = 45_000 });
            var simTime = await WaitForSimTimeAsync(clockEl, minSeconds: 0.25, timeoutSeconds: 30);
            Log($"  Live 3D WASM+ONNX player running in Inspector: t = {simTime.ToString("0.00", CultureInfo.InvariantCulture)} s");
            simTime.Should().BeGreaterThanOrEqualTo(0.25);

            var markCompleteBtn = inspector.GetByRole(AriaRole.Button, new() { Name = "Mark Complete", Exact = true });
            await markCompleteBtn.WaitForAsync(new() { Timeout = 15_000 });
            await markCompleteBtn.ClickAsync();

            // OnBrainPublishedAsync refreshes the grid and opens 4. Ship on the SAME row, which now carries its Complete brain.
            await inspector.GetByRole(AriaRole.Heading, new() { Name = "Copy to apps", Exact = true })
                .WaitForAsync(new() { Timeout = 180_000 });
            brainName = (await inspector.Locator(".ui-ship-brain").First.InnerTextAsync()).Trim();
            brainName.Should().NotBeNullOrWhiteSpace("4. Ship must name the brain that was just marked Complete");
            Log($"  Marked '{brainName}' Complete and auto-switched to 4. Ship on /global/home.");

            // ── 5. 4. Ship tab — Check PoBasketballUnreal -> Copy & check ──
            Log($"Step 5: Exporting '{brainName}' to {TargetRepo} from 4. Ship tab...");
            // Uncheck any other pre-checked repo so we only export to TargetRepo.
            foreach (var row in await inspector.Locator(".ui-app-row").AllAsync())
            {
                var labelText = (await row.InnerTextAsync()).Trim();
                var cb = row.Locator(".rz-chkbox-box");
                var isChecked = await row.EvaluateAsync<bool>(
                    "el => el.querySelector('.rz-chkbox-box')?.classList.contains('rz-state-active') === true " +
                    "|| el.querySelector('.rz-chkbox-box')?.getAttribute('aria-checked') === 'true' " +
                    "|| el.querySelector('input[type=\"checkbox\"]')?.checked === true");
                var shouldCheck = labelText.Contains(TargetRepo, StringComparison.OrdinalIgnoreCase);
                if (isChecked != shouldCheck)
                    await cb.ClickAsync();
            }

            var exportBtn = inspector.Locator("button", new() { HasTextString = "Copy & check (1)" });
            await exportBtn.WaitForAsync(new() { Timeout = 15_000 });
            await exportBtn.ClickAsync();

            var acceptPanel = inspector.Locator(".ui-accept-panel");
            var failLog = inspector.Locator(".action-result.is-bad");
            await inspector.Locator(".ui-accept-panel, .action-result.is-bad").First.WaitForAsync(new() { Timeout = 240_000 });
            if (await acceptPanel.CountAsync() == 0)
            {
                var errText = await failLog.CountAsync() > 0 ? (await failLog.First.InnerTextAsync()).Trim() : "(no log)";
                throw new InvalidOperationException($"Export to {TargetRepo} failed before acceptance panel appeared:\n{errText}");
            }

            var tone = await acceptPanel.GetAttributeAsync("data-tone");
            var acceptText = (await acceptPanel.InnerTextAsync()).Replace('\n', ' ').Trim();
            Log($"  4. Ship acceptance panel (tone={tone}): {acceptText}");
            tone.Should().Be("good", $"Acceptance in {TargetRepo} failed: {acceptText}");
            acceptText.Should().Contain($"Works in {TargetRepo}");

            var failedChecks = await acceptPanel.Locator(".ui-accept-checks li[data-ok='false']").CountAsync();
            failedChecks.Should().Be(0, "every acceptance check must pass");

            var clipImg = acceptPanel.Locator("img.accept-clip");
            await clipImg.WaitForAsync(new() { Timeout = 30_000 });
            var clipWidth = await clipImg.EvaluateAsync<int>("img => img.complete ? img.naturalWidth : 0");
            clipWidth.Should().BeGreaterThan(0, "acceptance proof GIF must render in Chrome");

            // Verify exported brain, physically deployed model, and adopted contract landed cleanly in PoBasketballUnreal.
            var exportedBrainDir = Path.Combine(basketballRoot, "unite", "brains", brainName);
            File.Exists(Path.Combine(exportedBrainDir, "policy.onnx")).Should().BeTrue();
            File.Exists(Path.Combine(exportedBrainDir, "policy.json")).Should().BeTrue();
            File.Exists(Path.Combine(exportedBrainDir, "policy.training.json")).Should().BeTrue();
            File.Exists(Path.Combine(exportedBrainDir, "train_log.csv")).Should().BeTrue();
            File.Exists(Path.Combine(basketballRoot, "unite", "models", ModelId, "contract.json")).Should().BeTrue();
            File.Exists(Path.Combine(basketballRoot, "sim", "unite", $"{ModelId}.gen.py")).Should().BeTrue();
            File.ReadAllText(Path.Combine(basketballRoot, "contracts.lock.json")).Should().Contain($"\"{ModelId}\"");
            Log($"  Verified exported brain + deployed model + adopted contract in {TargetRepo}.");
            page.Url.Should().Contain("/global/home", "entire start-to-finish workflow stayed on /global/home");

            // ── 6. Cleanup via /global/home UI: undeploy from PoBasketballUnreal, then delete model ──
            if (!keepArtifacts)
            {
                Log($"Step 6: Reverting {TargetRepo} export, then deleting test model on /global/home...");
                RevertTargetRepo(basketballRoot, brainName, hadDeployedJson, hadUniteData);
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
                    CleanupEverything(repoRoot, basketballRoot, runId, brainName, isSandbox, hadDeployedJson, hadUniteData);
                }
            }
        }

        if (guardException is not null)
            ExceptionDispatchInfo.Capture(guardException).Throw();
    }

    private async Task DeleteModelViaUiAsync(IPage page)
    {
        await page.GotoAsync($"{BaseUrl}/global/home", new() { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 60_000 });
        var card = page.Locator($"article[aria-label='Robot model {ModelId}']");
        if (await card.CountAsync() == 0)
            return;

        await card.Locator("button[aria-label^='Delete model']").ClickAsync();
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

    private void CleanupEverything(string repoRoot, string basketballRoot, string? runId, string? brainName,
        bool isSandbox, bool hadDeployedJson, bool hadUniteData)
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

        // 5. Revert PoBasketballUnreal artifacts (contracts.lock.json, gen.py, pycache, brain dir, deployed model, registry).
        RevertTargetRepo(basketballRoot, brainName, hadDeployedJson, hadUniteData);

        // 6. Refresh local snapshots (App_Data/global/unite.json and brains.json) so git/dev state matches.
        var buildScript = Path.Combine(repoRoot, "scripts", "global", "build_global_data.py");
        RunTool(py, $"-X utf8 \"{buildScript}\" --only unite", repoRoot);
        if (!isSandbox)
            RunTool(py, $"-X utf8 \"{buildScript}\" --only brains", repoRoot);
        Log("Cleanup complete.");
    }

    private static void RevertTargetRepo(string basketballRoot, string? brainName,
        bool hadDeployedJson = true, bool hadUniteData = true)
    {
        if (!string.IsNullOrWhiteSpace(brainName))
            TryDeleteDir(Path.Combine(basketballRoot, "unite", "brains", brainName));

        TryDeleteDir(Path.Combine(basketballRoot, "unite", "models", ModelId));
        Try(() =>
        {
            var modelsDir = Path.Combine(basketballRoot, "unite", "models");
            if (Directory.Exists(modelsDir) && !Directory.EnumerateFileSystemEntries(modelsDir).Any())
                Directory.Delete(modelsDir);
        });
        Try(() =>
        {
            var deployedPath = Path.Combine(basketballRoot, "unite", "deployed.json");
            if (File.Exists(deployedPath))
            {
                var root = JsonNode.Parse(File.ReadAllText(deployedPath)) as JsonObject;
                if (root?["models"] is JsonObject models)
                {
                    models.Remove(ModelId);
                    if (models.Count == 0 && !hadDeployedJson)
                        File.Delete(deployedPath);
                    else
                        File.WriteAllText(deployedPath, root.ToJsonString(PrettyJson) + "\n");
                }
            }
        });
        if (!hadUniteData)
            TryDeleteDir(Path.Combine(basketballRoot, "unite", "data"));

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
