using Microsoft.Playwright;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>
/// /global/rl opens on its own native summary and shows GLOBAL's two RL reports (Full report, History)
/// in a sandboxed frame only when chosen; training reports live under Brains (/global/reports). GitHub images are answered locally so the run never depends on it.
/// </summary>
public class GlobalRlUiTests : IAsyncLifetime
{
    private static readonly string BaseUrl = LiveApp.BaseUrl;
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private IPlaywright _pw = null!;
    private IBrowser _browser = null!;
    private readonly List<PlaywrightErrorGuard> _guards = [];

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

    private async Task<IPage> NewPageAsync(int width = 1440, int height = 1000, bool isMobile = false)
    {
        var page = await _browser.NewPageAsync(new()
        {
            ViewportSize = new() { Width = width, Height = height },
            IsMobile = isMobile,
            HasTouch = isMobile,
        });
        await page.RouteAsync($"{BaseUrl}/**", route => route.ContinueAsync(new()
        {
            Headers = new Dictionary<string, string>(route.Request.Headers) { ["X-Fake-User"] = "browser-test" },
        }));
        await page.RouteAsync("https://raw.githubusercontent.com/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "image/png",
            BodyBytes = Png,
        }));
        await page.RouteAsync("http://127.0.0.1:5050/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            Headers = new Dictionary<string, string> { ["Access-Control-Allow-Origin"] = "*" },
            ContentType = "application/json",
            Body = """{"ok": true, "authorized": false}""",
        }));
        _guards.Add(PlaywrightErrorGuard.Watch(page));
        return page;
    }

    private static async Task CaptureAsync(IPage page, string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "popunkoutersoftware-e2eui-shots");
        Directory.CreateDirectory(dir);
        await page.ScreenshotAsync(new() { Path = Path.Combine(dir, name) });
    }

    private async Task Summary_IsNative_AndTheFullReportLoadsInASandboxedFrameOnlyWhenChosen()
    {
        var page = await NewPageAsync();
        await page.GotoAsync($"{BaseUrl}/global/rl", new() { WaitUntil = WaitUntilState.NetworkIdle });

        // The default view is the page's own summary: no 330 KB frame until a report is chosen.
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "What to train next", Exact = true }))
            .ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator("iframe.global-report")).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator(".rl-repos a[href^='/global/vault?repo=']").First).ToBeVisibleAsync();
        (await page.Locator(".global-kpis .app-kpi").CountAsync()).Should().BeLessThanOrEqualTo(4);
        await CaptureAsync(page, "global-rl-summary-desktop.png");

        await page.GetByRole(AriaRole.Link, new() { Name = "Full report", Exact = true }).ClickAsync();
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex("view=full"));
        var frame = page.Locator("iframe.global-report");
        await Assertions.Expect(frame).ToBeVisibleAsync(new() { Timeout = 40_000 });
        (await frame.GetAttributeAsync("sandbox")).Should().NotContain("allow-same-origin");
        (await frame.GetAttributeAsync("loading")).Should().BeNull("the visible frame must not wait for lazy loading");
        var report = page.FrameLocator("iframe.global-report");
        await Assertions.Expect(report.GetByRole(AriaRole.Heading, new() { NameRegex = new("What Should I Train Next") }).First)
            .ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(report.GetByRole(AriaRole.Heading, new() { NameRegex = new("Can I Move This Agent") }).First)
            .ToBeAttachedAsync();
        await Assertions.Expect(report.Locator("nav.top-nav")).ToHaveCountAsync(0);
        await CaptureAsync(page, "global-rl-overview-desktop.png");
    }

    private async Task History_And_Summary_ViewsSwitchFromTheChips()
    {
        var page = await NewPageAsync();
        await page.GotoAsync($"{BaseUrl}/global/rl?view=benchmarks", new() { WaitUntil = WaitUntilState.NetworkIdle });

        await page.GetByRole(AriaRole.Link, new() { Name = "History", Exact = true }).ClickAsync();
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex("view=history"));
        var report = page.FrameLocator("iframe.global-report");
        await Assertions.Expect(report.GetByRole(AriaRole.Heading, new() { NameRegex = new("RL Agent Progress Over Time") }).First)
            .ToBeVisibleAsync(new() { Timeout = 40_000 });

        await page.GetByRole(AriaRole.Link, new() { Name = "Summary", Exact = true }).ClickAsync();
        await Assertions.Expect(page.Locator("iframe.global-report")).ToHaveCountAsync(0);
        await Assertions.Expect(page.GetByText("shipped policies").First).ToBeVisibleAsync(new() { Timeout = 40_000 });
    }

    private async Task TrainingReports_LiveUnderBrains_AndTheOldRlViewRedirects()
    {
        var page = await NewPageAsync();
        await page.GotoAsync($"{BaseUrl}/global/rl?view=runs", new() { WaitUntil = WaitUntilState.NetworkIdle });

        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex("/global/reports"), new() { Timeout = 40_000 });
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Training reports", Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator("nav.global-views a[aria-current='page']", new() { HasText = "Run reports" })).ToHaveCountAsync(1);
        await Assertions.Expect(page.Locator("iframe.global-report")).ToBeVisibleAsync(new() { Timeout = 40_000 });
    }

    private async Task Hub_LeavesTheReportsToTheTabs_WithoutSidewaysScroll(string label, int width, int height, bool isMobile)
    {
        var page = await NewPageAsync(width, height, isMobile);
        await page.GotoAsync($"{BaseUrl}/global", new() { WaitUntil = WaitUntilState.NetworkIdle });

        // The hub leaves navigation to the stepper above and does not duplicate the PC/glossary links.
        await Assertions.Expect(page.Locator("details summary", new() { HasText = "Glossary" })).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator("details summary", new() { HasText = "Reports & prompts" })).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator("nav.global-steps a.global-step", new() { HasText = "Training status" })).ToHaveCountAsync(1);
        await Assertions.Expect(page.Locator("nav.global-extras a.global-extra", new() { HasText = "More" })).ToHaveCountAsync(1);
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeLessThanOrEqualTo(1, $"the hub must not scroll sideways at {label}");
        await CaptureAsync(page, $"global-hub-{label}.png");

        // The deep link the list carried still opens its document.
        await page.GotoAsync($"{BaseUrl}/global/standards?open=portability-contract", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page.Locator("details#portability-contract[open]")).ToBeVisibleAsync(new() { Timeout = 40_000 });
    }

    [LiveAppFact]
    public async Task GlobalRlUiTests_Group01()
    {
        await Step.RunAsync("Summary_IsNative_AndTheFullReportLoadsInASandboxedFrameOnlyWhenChosen", () => Summary_IsNative_AndTheFullReportLoadsInASandboxedFrameOnlyWhenChosen());
        await Step.RunAsync("History_And_Summary_ViewsSwitchFromTheChips", () => History_And_Summary_ViewsSwitchFromTheChips());
    }

    [LiveAppFact]
    public async Task GlobalRlUiTests_Group02()
    {
        await Step.RunAsync("TrainingReports_LiveUnderBrains_AndTheOldRlViewRedirects", () => TrainingReports_LiveUnderBrains_AndTheOldRlViewRedirects());
        await Step.RunAsync("Hub_LeavesTheReportsToTheTabs_WithoutSidewaysScroll", () => Hub_LeavesTheReportsToTheTabs_WithoutSidewaysScroll("desktop", 1440, 1000, false));
        await Step.RunAsync("Hub_LeavesTheReportsToTheTabs_WithoutSidewaysScroll", () => Hub_LeavesTheReportsToTheTabs_WithoutSidewaysScroll("mobile", 390, 844, true));
    }

}
