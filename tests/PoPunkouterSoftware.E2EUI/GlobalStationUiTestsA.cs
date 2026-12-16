using System.Text.Json;
using Microsoft.Playwright;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>
/// Fleet Health, Briefing, Disk and Lessons, ported from GLOBAL's station pages, in a real browser.
/// The local helper is a Playwright route (as in <see cref="GlobalUiTests"/>), so nothing ever runs
/// on the machine: "connected" answers like the helper, "offline" answers that no helper is there.
/// </summary>
public class GlobalStationUiTestsA : IAsyncLifetime
{
    private const string HelperToken = "browser-test-token-0123456789abcdef";
    private const string Workspace = @"C:\work\_CODEMATT";
    private static readonly string BaseUrl = LiveApp.BaseUrl;

    private IPlaywright _pw = null!;
    private IBrowser _browser = null!;
    private readonly List<PlaywrightErrorGuard> _guards = [];
    private readonly List<JsonElement> _actions = [];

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

    private async Task<IPage> NewPageAsync(bool connected, int width = 1440, int height = 1000, bool isMobile = false)
    {
        var page = await _browser.NewPageAsync(new()
        {
            ViewportSize = new() { Width = width, Height = height },
            IsMobile = isMobile,
            HasTouch = isMobile,
            Permissions = ["clipboard-read", "clipboard-write"],
        });
        await GlobalPlaywrightHelper.RouteFakeUserAsync(page, BaseUrl);
        await GlobalPlaywrightHelper.StubLocalHelperAsync(page, HelperToken, connected, _actions, offlineWhenDisconnected: true, workspace: Workspace);

        _guards.Add(PlaywrightErrorGuard.Watch(page));
        return page;
    }

    private static async Task CaptureAsync(IPage page, string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "popunkoutersoftware-e2eui-shots");
        Directory.CreateDirectory(dir);
        await page.ScreenshotAsync(new() { Path = Path.Combine(dir, name), FullPage = false });
    }

    private static async Task AssertNoSidewaysScrollAsync(IPage page, string label)
    {
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeLessThanOrEqualTo(1, $"the page must not scroll sideways at {label}");
    }

    // ─── Fleet Health ────────────────────────────────────────────────────────

    private async Task Fleet_ShowsAlertsAndKpiFilters(string label, int width, int height, bool isMobile)
    {
        var page = await NewPageAsync(connected: false, width, height, isMobile);
        await page.GotoAsync($"{BaseUrl}/", new() { WaitUntil = WaitUntilState.NetworkIdle });
        // Fleet health is a section of the home page (2026-12-16); every check stays inside it.
        var fleet = page.Locator("section#fleet");

        // The note on the freshness row sums the problems and links down to the section, filtered to the worst one.
        var glance = page.Locator(".portfolio-summary a.fleet-glance");
        await Assertions.Expect(glance).ToBeVisibleAsync(new() { Timeout = 40_000 });
        (await glance.GetAttributeAsync("href")).Should().EndWith("#fleet");

        // Four actionable tiles, each a link that filters the table; disk lives on Disk only.
        await Assertions.Expect(fleet.GetByText("repos with unpushed commits")).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(fleet.Locator(".global-kpis a.app-kpi")).ToHaveCountAsync(4);
        await Assertions.Expect(fleet.GetByText("on disk (all folders)")).ToHaveCountAsync(0);
        // On a phone Git, Last commit and CI hide (is-secondary); "no tests" is an alert badge, not a column.
        var secondary = new[] { "CI (latest)", "Git", "Last commit" };
        foreach (var header in new[] { "Alerts" })
            await Assertions.Expect(fleet.GetByRole(AriaRole.Columnheader, new() { Name = header, Exact = true })).ToBeVisibleAsync();
        foreach (var header in secondary)
        {
            var cell = fleet.GetByRole(AriaRole.Columnheader, new() { Name = header, Exact = true });
            if (isMobile)
                await Assertions.Expect(cell).ToBeHiddenAsync();
            else
                await Assertions.Expect(cell).ToBeVisibleAsync();
        }
        await Assertions.Expect(fleet.GetByRole(AriaRole.Columnheader, new() { Name = "Disk", Exact = true })).ToHaveCountAsync(0);
        await Assertions.Expect(fleet.GetByRole(AriaRole.Columnheader, new() { Name = "Tests", Exact = true })).ToHaveCountAsync(0);

        await Assertions.Expect(fleet.GetByText("Latest commits across the fleet")).ToHaveCountAsync(0);
        await Assertions.Expect(fleet.GetByRole(AriaRole.Heading, new() { Name = "Uncommitted files" })).ToHaveCountAsync(0);
        await Assertions.Expect(fleet.GetByRole(AriaRole.Button, new() { Name = "Copy VS Code command" })).ToHaveCountAsync(0);

        var all = await fleet.Locator(".fleet-table tbody tr").CountAsync();
        await fleet.GetByRole(AriaRole.Button, new() { Name = "RL games", Exact = true }).ClickAsync();
        var rl = await fleet.Locator(".fleet-table tbody tr").CountAsync();
        rl.Should().BeGreaterThan(0).And.BeLessThan(all);

        await fleet.GetByRole(AriaRole.Button, new() { Name = "Needs attention" }).ClickAsync();
        var flagged = fleet.Locator(".fleet-table tbody tr");
        (await flagged.CountAsync()).Should().BeGreaterThan(0);
        (await flagged.Locator("text=all clear").CountAsync()).Should().Be(0, "every row under Needs attention has something to look at");

        // A KPI tile is the filter: the unpushed tile narrows the table to repos with unpushed commits.
        await fleet.Locator(".global-kpis a.app-kpi[href*='fleet=unpushed']").ClickAsync();
        await Assertions.Expect(fleet.Locator(".global-kpis a.app-kpi[aria-current='true']")).ToHaveCountAsync(1);

        await AssertNoSidewaysScrollAsync(page, label);
        await CaptureAsync(page, $"global-fleet-{label}.png");
    }

    [LiveAppFact]
    public async Task GlobalStationUiTestsA_Group01()
    {
        await Step.RunAsync("Fleet_ShowsAlertsAndKpiFilters", () => Fleet_ShowsAlertsAndKpiFilters("desktop", 1440, 1000, false));
        _actions.Clear();
        await Step.RunAsync("Fleet_ShowsAlertsAndKpiFilters", () => Fleet_ShowsAlertsAndKpiFilters("mobile", 390, 844, true));
    }
}
