using Microsoft.Playwright;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>
/// The consolidated Brains views (Store, Gallery, By repo, Deployed packages) and redirects from legacy RL/Benchmarks URLs.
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
        _guards.Add(PlaywrightErrorGuard.Watch(page));
        return page;
    }

    private async Task ByRepo_And_LegacyRedirects_WorkWithoutIframes()
    {
        var page = await NewPageAsync();
        await page.GotoAsync($"{BaseUrl}/global/rl", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(@"/global/brains\?view=repos$"), new() { Timeout = 40_000 });
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Brains per repo", Exact = true }))
            .ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator("iframe.global-report")).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator(".rl-repos a[href='/global/brains?view=store']").First).ToBeVisibleAsync();

        await page.Locator("nav.brains-views a", new() { HasText = "Deployed packages" }).ClickAsync();
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex("view=deployed"));
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Deployed packages", Exact = true })).ToBeVisibleAsync(new() { Timeout = 40_000 });
    }

    private async Task ByRepo_HasWhatToTrainNext_WithoutSidewaysScroll(string label, int width, int height, bool isMobile)
    {
        var page = await NewPageAsync(width, height, isMobile);
        await page.GotoAsync($"{BaseUrl}/global/brains?view=repos", new() { WaitUntil = WaitUntilState.NetworkIdle });

        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToHaveTextAsync("Brains", new() { Timeout = 40_000 });
        var next = page.Locator("details.train-next");
        await Assertions.Expect(next).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await next.Locator("summary").ClickAsync();
        await Assertions.Expect(next.Locator(".rl-next-item").First).ToBeVisibleAsync();
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeLessThanOrEqualTo(1, $"By repo must not scroll sideways at {label}");
    }

    [LiveAppFact]
    public async Task GlobalRlUiTests_Group01()
    {
        await Step.RunAsync("ByRepo_And_LegacyRedirects_WorkWithoutIframes", () => ByRepo_And_LegacyRedirects_WorkWithoutIframes());
        await Step.RunAsync("ByRepo_HasWhatToTrainNext_WithoutSidewaysScroll", () => ByRepo_HasWhatToTrainNext_WithoutSidewaysScroll("desktop", 1440, 1000, false));
        await Step.RunAsync("ByRepo_HasWhatToTrainNext_WithoutSidewaysScroll", () => ByRepo_HasWhatToTrainNext_WithoutSidewaysScroll("mobile", 390, 844, true));
    }
}
