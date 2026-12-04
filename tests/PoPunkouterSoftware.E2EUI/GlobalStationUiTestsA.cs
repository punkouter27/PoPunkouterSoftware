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

    private async Task Fleet_ShowsAlertsKpisFeedAndUncommittedFiles(string label, int width, int height, bool isMobile)
    {
        var page = await NewPageAsync(connected: false, width, height, isMobile);
        await page.GotoAsync($"{BaseUrl}/global/fleet", new() { WaitUntil = WaitUntilState.NetworkIdle });

        // Four actionable tiles; disk lives on Disk only.
        await Assertions.Expect(page.GetByText("repos with unpushed commits")).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator(".global-kpis .app-kpi")).ToHaveCountAsync(4);
        await Assertions.Expect(page.GetByText("on disk (all folders)")).ToHaveCountAsync(0);
        // Branch, uncommitted count and commit activity share the Git column; on a phone Git, Last commit and Tests hide
        // (is-secondary) so Repo, Alerts and CI fit without sideways scrolling.
        var secondary = new[] { "Git", "Last commit", "Tests" };
        foreach (var header in new[] { "Alerts", "CI (latest)" })
            await Assertions.Expect(page.GetByRole(AriaRole.Columnheader, new() { Name = header, Exact = true })).ToBeVisibleAsync();
        foreach (var header in secondary)
        {
            var cell = page.GetByRole(AriaRole.Columnheader, new() { Name = header, Exact = true });
            if (isMobile)
                await Assertions.Expect(cell).ToBeHiddenAsync();
            else
                await Assertions.Expect(cell).ToBeVisibleAsync();
        }
        await Assertions.Expect(page.GetByRole(AriaRole.Columnheader, new() { Name = "Disk", Exact = true })).ToHaveCountAsync(0);

        await Assertions.Expect(page.GetByText("Latest commits across the fleet")).ToHaveCountAsync(0);
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Uncommitted files" })).ToBeVisibleAsync();

        // Without the helper each row offers a copyable "code <path>" instead of the PC buttons.
        // (a desktop action: on a phone there is no VS Code to open it in)
        var copy = page.GetByRole(AriaRole.Button, new() { Name = "Copy VS Code command" }).First;
        if (isMobile)
            await Assertions.Expect(copy).ToBeHiddenAsync();
        else
            await Assertions.Expect(copy).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Code", Exact = true })).ToHaveCountAsync(0);

        var all = await page.Locator(".fleet-table tbody tr").CountAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "RL games", Exact = true }).ClickAsync();
        var rl = await page.Locator(".fleet-table tbody tr").CountAsync();
        rl.Should().BeGreaterThan(0).And.BeLessThan(all);

        await page.GetByRole(AriaRole.Button, new() { Name = "Needs attention" }).ClickAsync();
        var flagged = page.Locator(".fleet-table tbody tr");
        (await flagged.CountAsync()).Should().BeGreaterThan(0);
        (await flagged.Locator("text=all clear").CountAsync()).Should().Be(0, "every row under Needs attention has something to look at");

        await AssertNoSidewaysScrollAsync(page, label);
        await CaptureAsync(page, $"global-fleet-{label}.png");
    }

    [LiveAppFact]
    public async Task GlobalStationUiTestsA_Group01()
    {
        await Step.RunAsync("Fleet_ShowsAlertsKpisFeedAndUncommittedFiles", () => Fleet_ShowsAlertsKpisFeedAndUncommittedFiles("desktop", 1440, 1000, false));
        _actions.Clear();
        await Step.RunAsync("Fleet_ShowsAlertsKpisFeedAndUncommittedFiles", () => Fleet_ShowsAlertsKpisFeedAndUncommittedFiles("mobile", 390, 844, true));
    }
}
