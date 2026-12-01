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

    private async Task Header_ShowsTheOwnerLinks_AndTheTabsGroupEveryTool()
    {
        var page = await NewPageAsync(Helper.Connected);
        await page.GotoAsync($"{BaseUrl}/global", new() { WaitUntil = WaitUntilState.NetworkIdle });

        foreach (var (label, href) in new[] { ("Azure", "/azure"), ("Users", "/users"), ("Unite", "/global") })
            await Assertions.Expect(page.Locator($".po-header a.po-header__link[href='{href}']")).ToHaveTextAsync(label);

        // Six sections, not fourteen pages: the tabs are the menu, so the hub has no tile grid.
        var tabs = page.Locator("nav.global-tabs a.global-tab");
        await Assertions.Expect(tabs.First).ToBeVisibleAsync(new() { Timeout = 40_000 });
        (await tabs.AllInnerTextsAsync()).Should().Equal("Hub", "Health", "Training", "Brains", "Apps", "Reference");
        await Assertions.Expect(page.Locator("a.global-tile")).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator("nav.global-views")).ToHaveCountAsync(0);
        await CaptureAsync(page, "global-hub-desktop.png");

        // The hub's CI number opens Fleet already filtered to the failing repos.
        await page.Locator("a.app-kpi[href='/global/fleet?filter=ci']").ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "CI failing", Exact = true }))
            .ToHaveAttributeAsync("aria-pressed", "true", new() { Timeout = 40_000 });

        // A section that groups pages shows its views; every old URL is one of them.
        await tabs.Filter(new() { HasText = "Health" }).ClickAsync();
        var views = page.Locator("nav.global-views a");
        await Assertions.Expect(views).ToHaveCountAsync(4, new() { Timeout = 40_000 });
        foreach (var href in new[] { "/global/fleet", "/global/briefing", "/global/disk", "/global/pc" })
            await Assertions.Expect(page.Locator($"nav.global-views a[href='{href}']")).ToHaveCountAsync(1);
        await page.Locator("nav.global-views a[href='/global/disk']").ClickAsync();
        await Assertions.Expect(page.Locator("nav.global-views a[href='/global/disk']")).ToHaveAttributeAsync("aria-current", "page");
        await Assertions.Expect(page.Locator("nav.global-tabs a.global-tab.is-active")).ToHaveTextAsync("Health");

        // Training is the R1 loop in order; Brains is one page whose old URLs open its views.
        await tabs.Filter(new() { HasText = "Training" }).ClickAsync();
        (await page.Locator("nav.global-views a").AllInnerTextsAsync()).Should().Equal("Behaviours", "Progress", "Live 3D", "Queue", "Run reports", "RL dashboard");
        await page.GotoAsync($"{BaseUrl}/global/vault", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page.Locator("nav.global-views a[href='/global/brains']")).ToHaveAttributeAsync("aria-current", "page", new() { Timeout = 40_000 });
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToHaveTextAsync("Brains");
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
        await Step.RunAsync("Header_ShowsTheOwnerLinks_AndTheTabsGroupEveryTool", () => Header_ShowsTheOwnerLinks_AndTheTabsGroupEveryTool());
        _actions.Clear();
        _tokens.Clear();
        await Step.RunAsync("Queue_Connected_LaunchSendsIdsAndHours_NeverACommand", () => Queue_Connected_LaunchSendsIdsAndHours_NeverACommand());
        _actions.Clear();
        _tokens.Clear();
        await Step.RunAsync("Queue_CloudRun_NeedsAConfirmationThatNamesTheCost", () => Queue_CloudRun_NeedsAConfirmationThatNamesTheCost());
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
