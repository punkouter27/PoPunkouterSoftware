using Microsoft.Playwright;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>
/// The RL dashboard's parts after the 2026-12-08 consolidation: its per-repo summary and What to train next are the Brains
/// page's By repo view, GLOBAL's two RL reports (full report, History) open there in a sandboxed frame only when chosen,
/// and the machine speed table is its Speed & cost view. GitHub images are answered locally so the run never depends on it.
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
        await page.RouteWebSocketAsync(GlobalPlaywrightHelper.RefreshHubSocket, GlobalPlaywrightHelper.AnswerRefreshHub);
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

    private async Task ByRepo_IsNative_AndTheFullReportLoadsInASandboxedFrameOnlyWhenChosen()
    {
        var page = await NewPageAsync();
        // The old dashboard URL lands on the view that took it over.
        await page.GotoAsync($"{BaseUrl}/global/rl", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(@"/global/brains\?view=repos$"), new() { Timeout = 40_000 });

        // The By repo view is native: no 330 KB frame until a report is chosen.
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Brains per repo", Exact = true }))
            .ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator("iframe.global-report")).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator(".rl-repos a[href='/global/brains?view=store']").First).ToBeVisibleAsync();
        (await page.Locator(".global-kpis .app-kpi").CountAsync()).Should().BeLessThanOrEqualTo(4);
        await CaptureAsync(page, "global-brains-repos-desktop.png");

        await page.GetByRole(AriaRole.Link, new() { Name = "full report", Exact = true }).ClickAsync();
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex("view=report"));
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

    private async Task History_And_ByRepo_ViewsSwitchFromTheChips()
    {
        var page = await NewPageAsync();
        // The old Benchmarks URL lands on Speed & cost; its repo half is By repo.
        await page.GotoAsync($"{BaseUrl}/global/benchmarks", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(@"/global/brains\?view=speed$"), new() { Timeout = 40_000 });
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { NameRegex = new("^Where to train") })).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await page.Locator("nav.brains-views a", new() { HasText = "By repo" }).ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Latest repo benchmark attempt" })).ToBeVisibleAsync(new() { Timeout = 40_000 });

        await page.Locator("nav.brains-views a", new() { HasText = "History" }).ClickAsync();
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex("view=history"));
        var report = page.FrameLocator("iframe.global-report");
        await Assertions.Expect(report.GetByRole(AriaRole.Heading, new() { NameRegex = new("RL Agent Progress Over Time") }).First)
            .ToBeVisibleAsync(new() { Timeout = 40_000 });

        await page.Locator("nav.brains-views a", new() { HasText = "By repo" }).ClickAsync();
        await Assertions.Expect(page.Locator("iframe.global-report")).ToHaveCountAsync(0);
        await Assertions.Expect(page.GetByText("shipped policies").First).ToBeVisibleAsync(new() { Timeout = 40_000 });
    }

    private async Task ByRepo_HasWhatToTrainNext_WithoutSidewaysScroll(string label, int width, int height, bool isMobile)
    {
        var page = await NewPageAsync(width, height, isMobile);
        await page.GotoAsync($"{BaseUrl}/global/brains?view=repos", new() { WaitUntil = WaitUntilState.NetworkIdle });

        // By repo opens with the RL triage list folded in above the repos.
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToHaveTextAsync("Brains", new() { Timeout = 40_000 });
        var next = page.Locator("details.train-next");
        await Assertions.Expect(next).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await next.Locator("summary").ClickAsync();
        await Assertions.Expect(next.Locator(".rl-next-item").First).ToBeVisibleAsync();
        (await next.Locator(".rl-next-item").CountAsync()).Should().BeLessThanOrEqualTo(5);
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeLessThanOrEqualTo(1, $"By repo must not scroll sideways at {label}");
        await CaptureAsync(page, $"global-brains-repos-{label}.png");
    }

    [LiveAppFact]
    public async Task GlobalRlUiTests_Group01()
    {
        await Step.RunAsync("ByRepo_IsNative_AndTheFullReportLoadsInASandboxedFrameOnlyWhenChosen", () => ByRepo_IsNative_AndTheFullReportLoadsInASandboxedFrameOnlyWhenChosen());
        await Step.RunAsync("History_And_ByRepo_ViewsSwitchFromTheChips", () => History_And_ByRepo_ViewsSwitchFromTheChips());
    }

    [LiveAppFact]
    public async Task GlobalRlUiTests_Group02()
    {
        await Step.RunAsync("ByRepo_HasWhatToTrainNext_WithoutSidewaysScroll", () => ByRepo_HasWhatToTrainNext_WithoutSidewaysScroll("desktop", 1440, 1000, false));
        await Step.RunAsync("ByRepo_HasWhatToTrainNext_WithoutSidewaysScroll", () => ByRepo_HasWhatToTrainNext_WithoutSidewaysScroll("mobile", 390, 844, true));
    }
}
