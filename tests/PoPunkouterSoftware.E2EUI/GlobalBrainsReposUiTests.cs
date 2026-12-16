using Microsoft.Playwright;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>
/// Consolidated UNITE redirects and the streamlined Training page linking back to Home's Add drawer.
/// </summary>
public class GlobalBrainsReposUiTests : IAsyncLifetime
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

    private async Task LegacyLinks_ConsolidateOntoHomeAndTraining()
    {
        var page = await NewPageAsync();
        foreach (var (old, expected) in new[]
                 {
                     ("/global/brains", @"/global/home$"),
                     ("/global/rl", @"/global/home$"),
                     ("/global/contract", @"/global/home$"),
                     ("/global/history", @"/global/factory$"),
                 })
        {
            await page.GotoAsync($"{BaseUrl}{old}", new() { WaitUntil = WaitUntilState.NetworkIdle });
            await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(expected), new() { Timeout = 40_000 });
            await Assertions.Expect(page.Locator("iframe.global-report")).ToHaveCountAsync(0);
        }
    }

    private async Task Training_LinksToHome_ToAddThings(string label, int width, int height, bool isMobile)
    {
        var page = await NewPageAsync(width, height, isMobile);
        await page.GotoAsync($"{BaseUrl}/global/factory", new() { WaitUntil = WaitUntilState.NetworkIdle });

        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToHaveTextAsync("Training", new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator("#training-active-title")).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator("#suggestions-title")).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator(".suggestions li a:not([href^='/global/home?add='])")).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator("input[type=file]")).ToHaveCountAsync(0);
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeLessThanOrEqualTo(1, $"Training must not scroll sideways at {label}");

        // Suggested items open Home's Add drawer filled in, and clear the query string once used.
        await page.GotoAsync($"{BaseUrl}/global/home?add=behaviour&title=Walk%20backwards&text=Walk%20backwards%20slowly", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page.Locator("input[name=bf-title]")).ToHaveValueAsync("Walk backwards", new() { Timeout = 40_000 });
        await Assertions.Expect(page).Not.ToHaveURLAsync(new System.Text.RegularExpressions.Regex("add="));

        // Home adds a behavior to a model already in the list: the R1 row's button opens the same form, empty, for the R1.
        await page.GotoAsync($"{BaseUrl}/global/home", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await page.GetByRole(AriaRole.Button, new() { Name = "Add a behavior to Unitree R1" }).ClickAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator("input[name=bf-title]")).ToHaveValueAsync("", new() { Timeout = 40_000 });
        await Assertions.Expect(page.GetByText("Add behaviour · Unitree R1")).ToBeVisibleAsync();
    }

    [LiveAppFact]
    public async Task GlobalBrainsReposUiTests_Group01()
    {
        await Step.RunAsync("LegacyLinks_ConsolidateOntoHomeAndTraining", () => LegacyLinks_ConsolidateOntoHomeAndTraining());
        await Step.RunAsync("Training_LinksToHome_ToAddThings", () => Training_LinksToHome_ToAddThings("desktop", 1440, 1000, false));
        await Step.RunAsync("Training_LinksToHome_ToAddThings", () => Training_LinksToHome_ToAddThings("mobile", 390, 844, true));
    }
}
