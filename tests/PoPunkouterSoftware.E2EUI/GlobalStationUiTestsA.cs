using System.Text.Json;
using Microsoft.Playwright;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>
/// Unified Home grid with owner-only Fleet health filters & columns in a real browser.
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

    private async Task Fleet_ShowsAlertsAndKpiFilters(string label, int width, int height, bool isMobile)
    {
        var page = await NewPageAsync(connected: false, width, height, isMobile);
        await page.GotoAsync($"{BaseUrl}/", new() { WaitUntil = WaitUntilState.NetworkIdle });

        // Exactly one unified portfolio + fleet table on the home page.
        await Assertions.Expect(page.Locator(".portfolio-stack")).ToHaveCountAsync(1, new() { Timeout = 40_000 });
        var fleet = page.Locator("section#fleet");
        var table = page.Locator(".portfolio-stack__table");

        var glance = page.Locator(".portfolio-summary a.fleet-glance");
        await Assertions.Expect(glance).ToBeVisibleAsync(new() { Timeout = 40_000 });
        (await glance.GetAttributeAsync("href")).Should().EndWith("#fleet");

        await Assertions.Expect(fleet.Locator(".global-kpis a.app-kpi")).ToHaveCountAsync(4, new() { Timeout = 40_000 });
        if (!isMobile)
        {
            foreach (var header in new[] { "Alerts", "Git", "CI (latest)" })
                await Assertions.Expect(table.GetByRole(AriaRole.Columnheader, new() { Name = header, Exact = true })).ToBeVisibleAsync();
        }

        var all = await table.Locator("tbody tr.portfolio-stack__row").CountAsync();
        await fleet.GetByRole(AriaRole.Button, new() { Name = "RL games", Exact = true }).ClickAsync();
        var rl = await table.Locator("tbody tr.portfolio-stack__row").CountAsync();
        rl.Should().BeGreaterThan(0).And.BeLessThan(all);

        await fleet.GetByRole(AriaRole.Button, new() { Name = "Needs attention" }).ClickAsync();
        var flagged = table.Locator("tbody tr.portfolio-stack__row");
        (await flagged.CountAsync()).Should().BeGreaterThan(0);
        (await flagged.Locator("text=all clear").CountAsync()).Should().Be(0, "every row under Needs attention has something to look at");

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
