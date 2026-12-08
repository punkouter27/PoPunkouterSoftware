using System.Text.Json;
using Deque.AxeCore.Playwright;
using Microsoft.Playwright;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>
/// The owner's /global pages in a real browser, including the buttons that act on the PC.
/// </summary>
/// <remarks>
/// The local helper (scripts/global/local_helper.py, 127.0.0.1:5050) is stood in for by a
/// Playwright route, so nothing is ever started on the machine running the tests: the tests
/// prove that the page finds the helper, shows the PC buttons only when it is connected, and
/// sends job ids and hours (never a command). The helper's own rules are covered by
/// scripts/global/test_local_helper.py.
/// </remarks>
public class GlobalUiTests : IAsyncLifetime
{
    private const string HelperToken = "browser-test-token-0123456789abcdef";
    private static readonly string BaseUrl = LiveApp.BaseUrl;
    private static readonly double[] StubCurve = [10.0, 300.0, 700.0, 812.4];

    private IPlaywright _pw = null!;
    private IBrowser _browser = null!;
    private readonly List<PlaywrightErrorGuard> _guards = [];
    private readonly List<JsonElement> _actions = [];
    private readonly List<string?> _tokens = [];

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
        foreach (var guard in _guards)
            await guard.DisposeAsync();
        await _browser.DisposeAsync();
        _pw.Dispose();
    }

    private enum Helper
    {
        Connected,
        NeedsToken,
    }

    /// <summary>A signed-in page whose calls to 127.0.0.1:5050 are answered here, not by a real helper.</summary>
    private async Task<IPage> NewPageAsync(Helper helper, int width = 1440, int height = 1000, bool isMobile = false)
    {
        var page = await _browser.NewPageAsync(new()
        {
            ViewportSize = new() { Width = width, Height = height },
            IsMobile = isMobile,
            HasTouch = isMobile,
        });
        // Same-origin requests only: the fake-user header must not be sent to the helper address.
        await GlobalPlaywrightHelper.RouteFakeUserAsync(page, BaseUrl);
        await GlobalPlaywrightHelper.StubExportAvailableAsync(page, BaseUrl);
        await GlobalPlaywrightHelper.StubLocalHelperAsync(page, HelperToken, helper == Helper.Connected, _actions, _tokens);

        _guards.Add(PlaywrightErrorGuard.Watch(page));
        return page;
    }

    private static async Task CaptureAsync(IPage page, string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "popunkoutersoftware-e2eui-shots");
        Directory.CreateDirectory(dir);
        await page.ScreenshotAsync(new() { Path = Path.Combine(dir, name), FullPage = false });
    }

    private async Task Header_ShowsTheOwnerLinks_AndTheStepperGroupsEveryTool()
    {
        var page = await NewPageAsync(Helper.Connected);
        await page.GotoAsync($"{BaseUrl}/global", new() { WaitUntil = WaitUntilState.NetworkIdle });

        // /global is Step 1 (Pick model); Unite stays lit on every Unite page, Fleet on the workspace pages.
        foreach (var (label, href) in new[] { ("Azure", "/azure"), ("Users", "/users"), ("Unite", "/global"), ("Fleet", "/global/fleet") })
            await Assertions.Expect(page.Locator($".po-header a.po-header__link[href='{href}']")).ToHaveTextAsync(label);
        await Assertions.Expect(page.Locator(".po-header a.po-header__link.is-active")).ToHaveTextAsync("Unite");
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToHaveTextAsync("Step 1 · Pick model", new() { Timeout = 40_000 });

        // The six numbered steps, then the training jobs pill and Reference beside them: no More menu, no views row.
        var steps = page.Locator("nav.global-steps a.global-step");
        await Assertions.Expect(steps.First).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(steps.Filter(new() { HasText = "Pick model" })).ToHaveAttributeAsync("aria-current", "step");
        // (all six labels, the locked ones included: a locked step is a span, not a link)
        (await page.Locator("nav.global-steps .global-step__label").AllInnerTextsAsync()).Should().Equal(
            "Pick model", "Pick behaviour", "Start training", "Training status", "View finished behaviour", "Brains & export");
        (await page.Locator("nav.global-extras a.global-extra").AllInnerTextsAsync()).Should().Equal("Reference");
        await Assertions.Expect(page.Locator("nav.global-extras details.global-jobs > summary")).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator("nav.global-views")).ToHaveCountAsync(0);
        await CaptureAsync(page, "global-home-desktop.png");

        // Reference is the contract with adoption by repo and the documents under it.
        await page.Locator("nav.global-extras a.global-extra", new() { HasText = "Reference" }).ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToHaveTextAsync("UNITE reference", new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator("nav.global-extras a.global-extra.is-active")).ToHaveTextAsync("Reference");
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Adoption by repo", Exact = true })).ToBeVisibleAsync(new() { Timeout = 40_000 });

        // Fleet has its own header link and tabs instead of the stepper.
        await page.Locator(".po-header a.po-header__link[href='/global/fleet']").ClickAsync();
        await Assertions.Expect(page.Locator(".po-header a.po-header__link.is-active")).ToHaveTextAsync("Fleet", new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator("nav.global-steps")).ToHaveCountAsync(0);
        (await page.Locator("nav.global-fleet-tabs a").AllInnerTextsAsync()).Should().Equal("Repos & CI", "Ship board", "Showroom");
        await Assertions.Expect(page.Locator("nav.global-fleet-tabs a[href='/global/fleet']")).ToHaveAttributeAsync("aria-current", "page");
        await page.GotoAsync($"{BaseUrl}/global", new() { WaitUntil = WaitUntilState.NetworkIdle });

        // Each step is one page with a short "Step N" heading and no views row. Pick behaviour needs a model, Start
        // training a model and a behaviour, and View finished behaviour a finished run picked on Step 4, so with no picks
        // all three are locked in the stepper and a bare visit goes back.
        foreach (var (step, heading) in new[]
                 {
                     ("Pick model", "Step 1 · Pick model"),
                     ("Training status", "Step 4 · Training status"), ("Brains & export", "Step 6 · Brains & export"),
                 })
        {
            await steps.Filter(new() { HasText = step }).ClickAsync();
            await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToHaveTextAsync(heading, new() { Timeout = 40_000 });
            await Assertions.Expect(steps.Filter(new() { HasText = step })).ToHaveAttributeAsync("aria-current", "step");
            await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
            await Assertions.Expect(page.Locator(".loading-skeleton")).ToHaveCountAsync(0, new() { Timeout = 40_000 });
            await CaptureAsync(page, $"global-step-{step.Replace(' ', '-').ToLowerInvariant()}.png");
        }
        await Assertions.Expect(page.Locator("nav.global-steps span.global-step.is-locked")).ToHaveCountAsync(3);
        await page.GotoAsync($"{BaseUrl}/global/results?model=g1&behaviour=g1_walk", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(@"/global/training\?model=g1&behaviour=g1_walk&from=5$"), new() { Timeout = 40_000 });
        // A redirected visit says why it landed here (?from=<step>), instead of switching pages without a word.
        await Assertions.Expect(page.Locator("p.global-step-prompt", new() { HasText = "Step 5" })).ToBeVisibleAsync();
        await page.GotoAsync($"{BaseUrl}/global/start", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(@"/global/discover\?from=3$"), new() { Timeout = 40_000 });
        await page.GotoAsync($"{BaseUrl}/global/start?model=g1", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(@"/global/behaviours\?model=g1&from=3$"), new() { Timeout = 40_000 });

        // The picks ride in the URL: every step link keeps ?model= and ?behaviour=.
        await page.GotoAsync($"{BaseUrl}/global/training?model=g1&behaviour=g1_walk", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(steps.Filter(new() { HasText = "Start training" }))
            .ToHaveAttributeAsync("href", "/global/start?model=g1&behaviour=g1_walk", new() { Timeout = 40_000 });

        // The 3D player is part of Step 5 (one page): the old viewer URL is Step 5, and without a run picked it goes to Step 4.
        await page.GotoAsync($"{BaseUrl}/global/unite/live?model=g1", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(@"/global/training\?model=g1&from=5$"), new() { Timeout = 40_000 });
        // Step 6 is one page whose old URLs open its views.
        await page.GotoAsync($"{BaseUrl}/global/unite/gallery", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page.Locator("nav.brains-views a[href='/global/brains?view=gallery']")).ToHaveAttributeAsync("aria-current", "page", new() { Timeout = 40_000 });
        await Assertions.Expect(steps.Filter(new() { HasText = "Brains & export" })).ToHaveAttributeAsync("aria-current", "step");
    }

    // Step 4 · Training status, Step 5 · View finished behaviour and Step 6 · Export to repos with the API stood in for:
    // Step 4 lists only the runs that finished with a brain that plays, and picking one opens Step 5 for that run. There a
    // Complete version offers Watch in 3D, its 10 environments and a link to Step 6; a candidate offers Mark Complete. Step 6 lists only the
    // Complete version, with Export to repo (only the UNITE consumer repos); exporting sends just the repo name. Nothing
    // reaches the real export endpoint, so nothing is fetched on this machine.
    private async Task Results_ShowTheTraining_AndExportSendsOnlyTheRepoName(string label, int width, int height, bool isMobile)
    {
        var page = await NewPageAsync(Helper.Connected, width, height, isMobile);
        var sha = new string('a', 64);
        var other = new string('b', 64);
        var body = JsonSerializer.Serialize(new
        {
            generated = DateTimeOffset.UtcNow,
            canComplete = true,
            canExport = true,
            targets = new[]
            {
                new { repo = "PoBoxUnreal", folder = "unite/brains" }, new { repo = "PoRaceUnreal", folder = "unite/brains" },
                new { repo = "PoSlapUnreal", folder = "unite/brains" }, new { repo = "PoRobotTrain", folder = "unite/brains" },
            },
            results = new object[]
            {
                new
                {
                    behaviourId = "r1_walk", behaviourTitle = "Walk", creature = "unitree_r1_a5", skill = "walk", behaviourStatus = "complete",
                    version = 1, brainName = "r1_walk_v1", inStore = true, requirements = "Walk.", finishedAt = DateTimeOffset.UtcNow.AddHours(-3),
                    durationMinutes = 150.0, finalReturn = 812.4, fallsPerMinute = 0.4, episodeSeconds = 14.6, curve = StubCurve,
                    result = new
                    {
                        policySha256 = sha, runId = "r1_walk_a", target = "cloud", tier = "release", portable = true, envSteps = 10_000_000,
                        meetsContract = true, corners = new Dictionary<string, bool> { ["nominal"] = true, ["push"] = true, ["slope"] = false },
                        checks = Array.Empty<object>(),
                    },
                },
                new
                {
                    behaviourId = "r1_stand", behaviourTitle = "Stand", creature = "unitree_r1_a5", skill = "stand", behaviourStatus = "in-progress",
                    inStore = false, requirements = "Stand.", finishedAt = DateTimeOffset.UtcNow.AddHours(-1), canMarkComplete = true, curve = Array.Empty<double>(),
                    result = new
                    {
                        policySha256 = other, runId = "r1_stand_b", target = "laptop", tier = "release", envSteps = 10_000_000, meetsContract = true,
                        corners = new Dictionary<string, bool>(), checks = Array.Empty<object>(), contractMajor = 1, currentContractMajor = 2,
                    },
                },
                new
                {
                    behaviourId = "r1_walk", behaviourTitle = "Walk", creature = "unitree_r1_a5", skill = "walk", behaviourStatus = "complete",
                    inStore = false, requirements = "Walk.", finishedAt = DateTimeOffset.UtcNow.AddHours(-9), canMarkComplete = true, curve = Array.Empty<double>(),
                    result = new
                    {
                        policySha256 = new string('c', 64), runId = "r1_walk_old", target = "cloud", tier = "release", envSteps = 10_000_000,
                        meetsContract = true, corners = new Dictionary<string, bool>(), checks = Array.Empty<object>(),
                    },
                },
            },
        });
        await page.RouteAsync("**/api/global/results", route => route.FulfillAsync(new() { Status = 200, ContentType = "application/json", Body = body }));
        // Step 4: the Walk run finished with a brain, the Stand run's brain is built for an older UNITE major (it does not
        // play), and a newer Stand run is still training. One row per behaviour, its newest run: Walk (r1_walk_a, not the
        // older r1_walk_old) with its 3D link, and Stand (r1_stand_c, training) without one.
        var progress = JsonSerializer.Serialize(new
        {
            generated = DateTimeOffset.UtcNow,
            runs = new object[]
            {
                new { behaviourId = "r1_walk", behaviourTitle = "Walk", creature = "unitree_r1_a5", skill = "walk", runId = "r1_walk_a", target = "cloud", state = "finished", startedAt = DateTimeOffset.UtcNow.AddHours(-6), iterations = 500, percent = 100.0 },
                new { behaviourId = "r1_walk", behaviourTitle = "Walk", creature = "unitree_r1_a5", skill = "walk", runId = "r1_walk_old", target = "cloud", state = "finished", startedAt = DateTimeOffset.UtcNow.AddHours(-12), iterations = 500, percent = 100.0 },
                new { behaviourId = "r1_stand", behaviourTitle = "Stand", creature = "unitree_r1_a5", skill = "stand", runId = "r1_stand_b", target = "laptop", state = "finished", startedAt = DateTimeOffset.UtcNow.AddHours(-2), iterations = 500, percent = 100.0 },
                new { behaviourId = "r1_stand", behaviourTitle = "Stand", creature = "unitree_r1_a5", skill = "stand", runId = "r1_stand_c", target = "laptop", state = "running", startedAt = DateTimeOffset.UtcNow.AddMinutes(-5), iterations = 500, percent = 10.0 },
            },
        });
        await page.RouteAsync("**/api/global/training/progress", route => route.FulfillAsync(new() { Status = 200, ContentType = "application/json", Body = progress }));
        await page.RouteAsync("**/api/global/brains/*/acceptance?*", route => route.FulfillAsync(new() { Status = 204 })); // none ran yet
        await page.RouteAsync("**/api/global/brains/*/export-to-repo", async route =>
        {
            _actions.Add(JsonDocument.Parse(route.Request.PostData ?? "{}").RootElement.Clone());
            _tokens.Add(route.Request.Url);
            await route.FulfillAsync(new()
            {
                Status = 200,
                ContentType = "application/json",
                Body = "{\"ok\":true,\"mode\":\"export-to-repo\",\"output\":\"FETCHED r1_walk_v1 (release)\"}",
            });
        });

        await page.GotoAsync($"{BaseUrl}/global/training?model=unitree_r1_a5", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToHaveTextAsync("Step 4 · Training status", new() { Timeout = 40_000 });
        var pick = page.GetByRole(AriaRole.Link, new() { NameRegex = new("^(View in|Watch) 3D: ") });
        await Assertions.Expect(pick).ToHaveCountAsync(1, new() { Timeout = 40_000 });
        await Assertions.Expect(pick).ToHaveAttributeAsync("aria-label", new System.Text.RegularExpressions.Regex("^(View in|Watch) 3D: r1_walk_a$"));
        // Step 4 lists every behaviour that started (owner, 2026-12-03): Stand's newest run is still training, so its row
        // shows the progress and no 3D link (its only finished brain is for an older UNITE major and does not play).
        // The page draws the table on a wide screen and a card list on a phone; only one is shown.
        await Assertions.Expect(page.GetByText("training · 10%").Filter(new() { Visible = true }).First).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await pick.ClickAsync();
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(@"/global/results\?model=unitree_r1_a5&behaviour=r1_walk&run=r1_walk_a$"), new() { Timeout = 40_000 });
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToHaveTextAsync("Step 5 · View finished behaviour", new() { Timeout = 40_000 });
        var items = page.Locator("li.results-item");
        await Assertions.Expect(items).ToHaveCountAsync(1);

        var version = items.Filter(new() { HasText = "Walk" });
        await Assertions.Expect(version.Locator("svg.results-curve")).ToHaveAttributeAsync("aria-label", new System.Text.RegularExpressions.Regex("from 10.0 to 812.4"));
        await Assertions.Expect(version.Locator(".results-facts")).ToContainTextAsync("2.5 h");
        // The 3D player opens on this page (Watch in 3D, or an environment): no separate viewer page, no picker.
        await Assertions.Expect(version.Locator(".corner-grid button")).ToHaveCountAsync(3);
        // A picked run opens with its player showing (and playing once the brain has loaded).
        await Assertions.Expect(version.GetByRole(AriaRole.Button, new() { Name = "Hide the 3D player: r1_walk_v1" }))
            .ToHaveAttributeAsync("aria-expanded", "true");
        await Assertions.Expect(page.Locator(".rz-dropdown")).ToHaveCountAsync(0);
        await Assertions.Expect(version.GetByRole(AriaRole.Link, new() { Name = "Export r1_walk_v1 to repos" }))
            .ToHaveAttributeAsync("href", "/global/brains?model=unitree_r1_a5&behaviour=r1_walk");
        var resultsOverflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        resultsOverflow.Should().BeLessThanOrEqualTo(1, $"View finished behaviour must not scroll sideways at {label}");
        await CaptureAsync(page, $"global-results-{label}.png");

        // A candidate (opened straight by its run) offers Mark Complete.
        await page.GotoAsync($"{BaseUrl}/global/results?model=unitree_r1_a5&behaviour=r1_stand&run=r1_stand_b", new() { WaitUntil = WaitUntilState.NetworkIdle });
        items = page.Locator("li.results-item");
        await Assertions.Expect(items).ToHaveCountAsync(1, new() { Timeout = 40_000 });
        await Assertions.Expect(items.Filter(new() { HasText = "Stand" }).GetByRole(AriaRole.Button, new() { NameRegex = new("^Mark Stand ") })).ToBeVisibleAsync();
        // A brain built for an older UNITE major (R46) is marked and not offered to the 3D viewer, which would refuse it.
        await Assertions.Expect(items.Filter(new() { HasText = "Stand" })).ToContainTextAsync("Built for UNITE v1 — retrain to play");
        await Assertions.Expect(items.Filter(new() { HasText = "Stand" }).GetByRole(AriaRole.Button, new() { NameRegex = new("^Watch in 3D") })).ToHaveCountAsync(0);

        await page.GotoAsync($"{BaseUrl}/global/brains", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToHaveTextAsync("Step 6 · Brains & export", new() { Timeout = 40_000 });
        items = page.Locator("li.results-item");
        await Assertions.Expect(items).ToHaveCountAsync(1);
        version = items.Filter(new() { HasText = "Walk" });
        await Assertions.Expect(page.Locator(".results-checks")).ToContainTextAsync("the other repos are copy only");

        var export = version.GetByRole(AriaRole.Button, new() { Name = "Export r1_walk_v1 to the chosen repo" });
        await Assertions.Expect(export).ToBeDisabledAsync();
        await RadzenUi.PickAsync(page, version.Locator(".results-target"), "PoRobotTrain");
        await Assertions.Expect(export).ToBeEnabledAsync();
        await export.ClickAsync();
        await Assertions.Expect(version.Locator("pre.global-output")).ToContainTextAsync("FETCHED r1_walk_v1", new() { Timeout = 20_000 });

        _actions.Should().ContainSingle();
        // The repo name plus the three export switches (all booleans): never a path or a command.
        _actions[0].EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("repo", "adoptCreature", "runAccept", "includeUe5Presets");
        _actions[0].GetProperty("repo").GetString().Should().Be("PoRobotTrain");
        _actions[0].GetProperty("adoptCreature").GetBoolean().Should().BeTrue();
        _actions[0].GetProperty("runAccept").GetBoolean().Should().BeTrue("'Prove it works in the app' is on by default (accept_app.py runs for every target)");
        _actions[0].GetProperty("includeUe5Presets").ValueKind.Should().BeOneOf(System.Text.Json.JsonValueKind.True, System.Text.Json.JsonValueKind.False);
        _tokens.Single().Should().EndWith("/api/global/brains/r1_walk_v1/export-to-repo");

        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeLessThanOrEqualTo(1, $"Export to repos must not scroll sideways at {label}");
        await CaptureAsync(page, $"global-export-{label}.png");
    }

    /// <summary>
    /// axe's WCAG 2.1 A/AA rules over every /global page (serious and critical only), the same gate the five core
    /// routes have. The 2026-12-01 audit found eight pages failing it unseen: inline code at 4.26:1, unlabelled
    /// Radzen progress bars and checkbox (Radzen drops a lowercase aria-label; it needs AriaLabel), and scroll
    /// boxes a keyboard could not reach.
    /// </summary>
    private async Task GlobalRoutes_HaveNoSeriousAxeViolations()
    {
        var page = await NewPageAsync(Helper.Connected);
        var found = new List<string>();
        foreach (var (route, _, ready) in RouteTable.InGroup("global"))
        {
            await page.GotoAsync($"{BaseUrl}{route}", new() { WaitUntil = WaitUntilState.NetworkIdle });
            await page.WaitForSelectorAsync(ready, new() { Timeout = 40_000 });
            await page.WaitForFunctionAsync("() => !document.querySelector('.rzi:not([aria-hidden])')");
            await page.EvaluateAsync(@"() => Promise.all(document.getAnimations()
                .filter(a => a.timeline === document.timeline && a.effect?.getTiming().iterations !== Infinity)
                .map(a => a.finished.catch(() => {})))");
            var result = await page.RunAxe(new Deque.AxeCore.Commons.AxeRunOptions
            {
                RunOnly = new Deque.AxeCore.Commons.RunOnlyOptions { Type = "tag", Values = ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"] },
            });
            found.AddRange(result.Violations
                .Where(v => v.Impact is "serious" or "critical")
                .Select(v => $"{route} [{v.Impact}] {v.Id}: {v.Nodes.Length} node(s), e.g. {v.Nodes[0].Html[..Math.Min(200, v.Nodes[0].Html.Length)]}"));
        }

        found.Should().BeEmpty("axe found serious/critical WCAG violations on /global pages");
    }

    [LiveAppFact]
    public async Task GlobalUiTests_Group01()
    {
        await Step.RunAsync("Header_ShowsTheOwnerLinks_AndTheStepperGroupsEveryTool", () => Header_ShowsTheOwnerLinks_AndTheStepperGroupsEveryTool());
        _actions.Clear();
        _tokens.Clear();
        await Step.RunAsync("Results_ShowTheTraining_AndExportSendsOnlyTheRepoName", () => Results_ShowTheTraining_AndExportSendsOnlyTheRepoName("desktop", 1440, 1000, false));
        _actions.Clear();
        _tokens.Clear();
        await Step.RunAsync("Results_ShowTheTraining_AndExportSendsOnlyTheRepoName", () => Results_ShowTheTraining_AndExportSendsOnlyTheRepoName("mobile", 390, 844, true));
    }

    [LiveAppFact]
    public async Task GlobalUiTests_Group02()
    {
        await Step.RunAsync("GlobalRoutes_HaveNoSeriousAxeViolations", () => GlobalRoutes_HaveNoSeriousAxeViolations());
    }
}
