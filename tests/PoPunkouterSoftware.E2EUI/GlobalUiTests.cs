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

        // Unite opens on Step 1 (Discover) and stays lit on every /global page, the hub included.
        foreach (var (label, href) in new[] { ("Azure", "/azure"), ("Users", "/users"), ("Unite", "/global/discover") })
            await Assertions.Expect(page.Locator($".po-header a.po-header__link[href='{href}']")).ToHaveTextAsync(label);
        await Assertions.Expect(page.Locator(".po-header a.po-header__link.is-active")).ToHaveTextAsync("Unite");

        // The six numbered steps of a model and its training, then UNITE Contract and More as small links beside them:
        // the stepper is the menu, so the hub has no tile grid.
        var steps = page.Locator("nav.global-steps a.global-step");
        await Assertions.Expect(steps.First).ToBeVisibleAsync(new() { Timeout = 40_000 });
        // (all six labels, the locked ones included: a locked step is a span, not a link)
        (await page.Locator("nav.global-steps .global-step__label").AllInnerTextsAsync()).Should().Equal(
            "Pick model", "Pick behaviour", "Start training", "Training status", "View finished behaviour", "Export to repos");
        (await page.Locator("nav.global-extras a.global-extra").AllInnerTextsAsync()).Should().Equal("UNITE Contract", "More");
        await Assertions.Expect(page.Locator("a.global-tile")).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator("nav.global-extras a.global-extra.is-active")).ToHaveTextAsync("More");
        await Assertions.Expect(page.Locator("nav.global-views a[href='/global']")).ToHaveAttributeAsync("aria-current", "page");
        await CaptureAsync(page, "global-hub-desktop.png");

        // The hub's CI number opens Fleet already filtered to the failing repos.
        await page.Locator("a.app-kpi[href='/global/fleet?filter=ci']").ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "CI failing", Exact = true }))
            .ToHaveAttributeAsync("aria-pressed", "true", new() { Timeout = 40_000 });

        // More groups everything else as views; every old URL is one of them.
        var views = page.Locator("nav.global-views a");
        await Assertions.Expect(views).ToHaveCountAsync(7, new() { Timeout = 40_000 });
        foreach (var href in new[] { "/global", "/global/fleet", "/global/brains", "/global/rl", "/global/unite", "/global/showroom", "/global/readiness" })
            await Assertions.Expect(page.Locator($"nav.global-views a[href='{href}']")).ToHaveCountAsync(1);
        await page.Locator("nav.global-views a[href='/global/rl']").ClickAsync();
        await Assertions.Expect(page.Locator("nav.global-views a[href='/global/rl']")).ToHaveAttributeAsync("aria-current", "page", new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator("nav.global-extras a.global-extra.is-active")).ToHaveTextAsync("More");

        // Each step is one page with a short "Step N" heading and no views row. Pick behaviour needs a model, Start
        // training a model and a behaviour, and View finished behaviour a finished run picked on Step 4, so with no picks
        // all three are locked in the stepper and a bare visit goes back.
        foreach (var (step, heading) in new[]
                 {
                     ("Pick model", "Step 1 · Pick model"),
                     ("Training status", "Step 4 · Training status"), ("Export to repos", "Step 6 · Export to repos"),
                 })
        {
            await steps.Filter(new() { HasText = step }).ClickAsync();
            await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToHaveTextAsync(heading, new() { Timeout = 40_000 });
            await Assertions.Expect(steps.Filter(new() { HasText = step })).ToHaveAttributeAsync("aria-current", "step");
            await Assertions.Expect(page.Locator("nav.global-views")).ToHaveCountAsync(0);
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
        // Brain store is one page whose old URLs open its views.
        await page.GotoAsync($"{BaseUrl}/global/unite/gallery", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page.Locator("nav.global-views a[href='/global/brains']")).ToHaveAttributeAsync("aria-current", "page", new() { Timeout = 40_000 });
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
                new { repo = "PoBoxUnreal", folder = "data/models" }, new { repo = "PoRaceUnreal", folder = "data/models" },
                new { repo = "PoSlapUnreal", folder = "data/models" }, new { repo = "PoRobotTrain", folder = "logs/unite" },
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
        var pick = page.GetByRole(AriaRole.Link, new() { NameRegex = new("^View in 3D: ") });
        await Assertions.Expect(pick).ToHaveCountAsync(1, new() { Timeout = 40_000 });
        await Assertions.Expect(pick).ToHaveAttributeAsync("aria-label", "View in 3D: r1_walk_a");
        // Step 4 lists every behaviour that started (owner, 2026-12-03): Stand's newest run is still training, so its row
        // shows the progress and no 3D link (its only finished brain is for an older UNITE major and does not play).
        await Assertions.Expect(page.GetByText("training · 10%")).ToBeVisibleAsync(new() { Timeout = 40_000 });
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
        await Assertions.Expect(version.GetByRole(AriaRole.Button, new() { Name = "Watch in 3D: r1_walk_v1" }))
            .ToHaveAttributeAsync("aria-expanded", "false");
        await Assertions.Expect(page.Locator(".rz-dropdown")).ToHaveCountAsync(0);
        await Assertions.Expect(version.GetByRole(AriaRole.Link, new() { Name = "Export r1_walk_v1 to repos" }))
            .ToHaveAttributeAsync("href", "/global/export?model=unitree_r1_a5&behaviour=r1_walk");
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

        await page.GotoAsync($"{BaseUrl}/global/export", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToHaveTextAsync("Step 6 · Export to repos", new() { Timeout = 40_000 });
        items = page.Locator("li.results-item");
        await Assertions.Expect(items).ToHaveCountAsync(1);
        version = items.Filter(new() { HasText = "Walk" });
        await Assertions.Expect(page.Locator(".results-foot")).ToContainTextAsync("the other repos are copy only");

        var export = version.GetByRole(AriaRole.Button, new() { Name = "Export r1_walk_v1 to the chosen repo" });
        await Assertions.Expect(export).ToBeDisabledAsync();
        await RadzenUi.PickAsync(page, version.Locator(".results-target"), "PoRobotTrain");
        await Assertions.Expect(export).ToBeEnabledAsync();
        await export.ClickAsync();
        await Assertions.Expect(version.Locator("pre.global-output")).ToContainTextAsync("FETCHED r1_walk_v1", new() { Timeout = 20_000 });

        _actions.Should().ContainSingle();
        _actions[0].EnumerateObject().Select(p => p.Name).Should().Equal("repo");
        _actions[0].GetProperty("repo").GetString().Should().Be("PoRobotTrain");
        _tokens.Single().Should().EndWith("/api/global/brains/r1_walk_v1/export-to-repo");

        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeLessThanOrEqualTo(1, $"Export to repos must not scroll sideways at {label}");
        await CaptureAsync(page, $"global-export-{label}.png");
    }

    private async Task Queue_Connected_LaunchSendsIdsAndHours_NeverACommand()
    {
        var page = await NewPageAsync(Helper.Connected);
        await page.RouteAsync("**/api/global/queue", async route =>
        {
            var resp = await route.FetchAsync();
            var body = (await resp.TextAsync()).Replace("\"localTrainingAvailable\":false", "\"localTrainingAvailable\":true");
            await route.FulfillAsync(new() { Status = 200, ContentType = "application/json", Body = body });
        });
        await page.RouteAsync("**/api/global/train/local", async route =>
        {
            _actions.Add(JsonDocument.Parse(route.Request.PostData ?? "{}").RootElement.Clone());
            await route.FulfillAsync(new()
            {
                Status = 200,
                ContentType = "application/json",
                Body = """{"ok": true, "output": "helper reply: done"}""",
            });
        });
        await page.GotoAsync($"{BaseUrl}/global/queue", new() { WaitUntil = WaitUntilState.NetworkIdle });

        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Dry run (starts nothing)" })).ToBeVisibleAsync(new() { Timeout = 40_000 });
        // The planner adds catalog jobs to tonight's queue with "+ Add" (as GLOBAL's gpu_queue.html did).
        await page.Locator(".queue-catalog button.queue-add").First.ClickAsync();
        await CaptureAsync(page, "global-queue-desktop.png");

        await page.GetByRole(AriaRole.Button, new() { Name = "Dry run (starts nothing)" }).ClickAsync();
        await Assertions.Expect(page.Locator(".global-output")).ToContainTextAsync("helper reply: done");

        var sent = _actions.Should().ContainSingle().Subject;
        sent.GetProperty("saveOnly").GetBoolean().Should().BeFalse();
        sent.GetProperty("dry").GetBoolean().Should().BeTrue();
        var job = sent.GetProperty("jobs").EnumerateArray().Should().ContainSingle().Subject;
        job.GetProperty("id").GetString().Should().NotBeNullOrEmpty();
        job.GetProperty("hours").GetDouble().Should().BeGreaterThan(0);
        sent.GetRawText().Should().NotContain("command", "the server takes every command from its own catalog");

        // A real start is two clicks: the first only arms the confirmation.
        await page.GetByRole(AriaRole.Button, new() { Name = "Start on this PC…" }).ClickAsync();
        _actions.Should().HaveCount(1, "arming the confirmation sends nothing");
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { NameRegex = new("^Yes, start 1 job") })).ToBeVisibleAsync();
    }

    private async Task Queue_CloudRun_NeedsAConfirmationThatNamesTheCost()
    {
        var page = await NewPageAsync(Helper.Connected);
        await page.GotoAsync($"{BaseUrl}/global/queue", new() { WaitUntil = WaitUntilState.NetworkIdle });

        // The cloud button talks to the API (one Spot VM per run), not to the PC helper.
        var send = page.GetByRole(AriaRole.Button, new() { Name = "Train in cloud…" }).First;
        await Assertions.Expect(send).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await send.ClickAsync();
        _actions.Should().BeEmpty("the first click only asks");

        var confirm = page.GetByRole(AriaRole.Button, new() { NameRegex = new("uses GCP credits") });
        await Assertions.Expect(confirm).ToBeVisibleAsync();
        await Assertions.Expect(confirm).ToContainTextAsync("CPU VM");
        await Assertions.Expect(confirm).ToContainTextAsync("~$");

        // The dry run beside it starts nothing and shows the VM script.
        await page.GetByRole(AriaRole.Button, new() { Name = "Dry run (shows the VM script)" }).First.ClickAsync();
        await Assertions.Expect(page.Locator(".global-output")).ToContainTextAsync("DRY RUN");
        _actions.Should().BeEmpty("cloud training never goes through the PC helper");
    }

    private async Task Queue_WithoutTheToken_ListsJobsButOffersNoWayToStartThem(string label, int width, int height, bool isMobile)
    {
        var page = await NewPageAsync(Helper.NeedsToken, width, height, isMobile);
        // "Start on this PC…" follows the server's localTrainingAvailable, not the helper (a dev server on the PC can
        // really train): pinned to "cannot" so the test means the same on a dev server and on a temp publish.
        await page.RouteAsync("**/api/global/queue", async route =>
        {
            var resp = await route.FetchAsync();
            var body = (await resp.TextAsync()).Replace("\"localTrainingAvailable\":true", "\"localTrainingAvailable\":false");
            await route.FulfillAsync(new() { Status = 200, ContentType = "application/json", Body = body });
        });
        await page.GotoAsync($"{BaseUrl}/global/queue", new() { WaitUntil = WaitUntilState.NetworkIdle });

        await Assertions.Expect(page.Locator(".queue-catalog button.queue-add").First).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Start on this PC…" })).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator(".global-list input[type=checkbox]")).ToHaveCountAsync(0);
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeLessThanOrEqualTo(1, $"the queue page must not scroll sideways at {label}");
        await CaptureAsync(page, $"global-queue-notoken-{label}.png");

        // Pasting the token on /global/pc connects without a reload.
        await page.GotoAsync($"{BaseUrl}/global/pc", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page.GetByText("Helper found")).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await page.Locator("#local-helper-token").FillAsync(HelperToken);
        await page.GetByRole(AriaRole.Button, new() { Name = "Connect" }).ClickAsync();
        await Assertions.Expect(page.GetByText("This PC is connected")).ToBeVisibleAsync();
    }

    private async Task Fleet_Connected_RowButtonsNameTheRepo()
    {
        var page = await NewPageAsync(Helper.Connected);
        await page.GotoAsync($"{BaseUrl}/global/fleet", new() { WaitUntil = WaitUntilState.NetworkIdle });

        var status = page.GetByRole(AriaRole.Button, new() { Name = "Status", Exact = true }).First;
        await Assertions.Expect(status).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await status.ClickAsync();
        await Assertions.Expect(page.Locator(".global-output")).ToContainTextAsync("helper reply: done");

        var sent = _actions.Should().ContainSingle().Subject;
        sent.GetProperty("action").GetString().Should().Be("git_status");
        sent.GetProperty("repo").GetString().Should().StartWith("Po");
        await CaptureAsync(page, "global-fleet-desktop.png");
    }

    private async Task ThisPc_Connected_OffersRefreshBenchmarksImportAndCloud()
    {
        var page = await NewPageAsync(Helper.Connected);
        await page.GotoAsync($"{BaseUrl}/global/pc", new() { WaitUntil = WaitUntilState.NetworkIdle });

        await Assertions.Expect(page.GetByText("This PC is connected")).ToBeVisibleAsync(new() { Timeout = 40_000 });
        foreach (var name in new[] { "Update everything (crawl, commit, push)", "Crawl only", "Check fit (copies nothing)", "Runner VM status", "Stop the runner VM", "Start the runner VM…" })
            await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { NameRegex = new("^Run all RL repos") })).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator(".global-output")).ToHaveCountAsync(0, new() { Timeout = 15_000 });
        // The pickers are filled from the fleet snapshot: RL repos to benchmark, brains to copy.
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "PoBox", Exact = true })).ToBeVisibleAsync();
        (await page.Locator("#pc-brains option").CountAsync()).Should().BeGreaterThan(10);

        await page.GetByRole(AriaRole.Button, new() { Name = "Runner VM status", Exact = true }).ClickAsync();
        await Assertions.Expect(page.Locator(".global-output")).ToContainTextAsync("helper reply: done");
        _actions.Should().ContainSingle().Which.GetProperty("command").GetString().Should().Be("status");
        await CaptureAsync(page, "global-pc-desktop.png");
    }

    private async Task Standards_RendersTheDocuments()
    {
        var page = await NewPageAsync(Helper.NeedsToken);
        await page.GotoAsync($"{BaseUrl}/global/standards", new() { WaitUntil = WaitUntilState.NetworkIdle });

        var docs = page.Locator("details.global-item");
        await Assertions.Expect(docs.First).ToBeVisibleAsync(new() { Timeout = 40_000 });
        (await docs.CountAsync()).Should().BeGreaterThanOrEqualTo(4);
        await docs.First.Locator("summary").ClickAsync();
        await Assertions.Expect(docs.First.Locator(".global-doc")).ToBeVisibleAsync();

        // The glossary (moved from the hub) is on top, and the prompts & notes group starts closed.
        await Assertions.Expect(page.Locator("#glossary dt")).ToHaveCountAsync(7);
        await Assertions.Expect(page.Locator("details#prompts-and-notes")).Not.ToHaveAttributeAsync("open", "");
        await CaptureAsync(page, "global-standards-desktop.png");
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
        await Step.RunAsync("Queue_Connected_LaunchSendsIdsAndHours_NeverACommand", () => Queue_Connected_LaunchSendsIdsAndHours_NeverACommand());
        _actions.Clear();
        _tokens.Clear();
        await Step.RunAsync("Queue_CloudRun_NeedsAConfirmationThatNamesTheCost", () => Queue_CloudRun_NeedsAConfirmationThatNamesTheCost());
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
        await Step.RunAsync("Queue_WithoutTheToken_ListsJobsButOffersNoWayToStartThem", () => Queue_WithoutTheToken_ListsJobsButOffersNoWayToStartThem("desktop", 1440, 1000, false));
        _actions.Clear();
        _tokens.Clear();
        await Step.RunAsync("Queue_WithoutTheToken_ListsJobsButOffersNoWayToStartThem", () => Queue_WithoutTheToken_ListsJobsButOffersNoWayToStartThem("mobile", 390, 844, true));
        _actions.Clear();
        _tokens.Clear();
        await Step.RunAsync("Fleet_Connected_RowButtonsNameTheRepo", () => Fleet_Connected_RowButtonsNameTheRepo());
    }

    [LiveAppFact]
    public async Task GlobalUiTests_Group03()
    {
        await Step.RunAsync("ThisPc_Connected_OffersRefreshBenchmarksImportAndCloud", () => ThisPc_Connected_OffersRefreshBenchmarksImportAndCloud());
        _actions.Clear();
        _tokens.Clear();
        await Step.RunAsync("Standards_RendersTheDocuments", () => Standards_RendersTheDocuments());
        _actions.Clear();
        _tokens.Clear();
        await Step.RunAsync("GlobalRoutes_HaveNoSeriousAxeViolations", () => GlobalRoutes_HaveNoSeriousAxeViolations());
    }

}
