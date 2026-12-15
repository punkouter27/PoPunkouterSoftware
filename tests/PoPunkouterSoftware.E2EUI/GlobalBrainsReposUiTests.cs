using Microsoft.Playwright;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>
/// The Brains "Apps" view, reached through the legacy /global/rl redirect and the older ?view= links, and the triage list
/// that moved from it to Training.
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

    private async Task Apps_And_LegacyLinks_WorkWithoutIframes()
    {
        var page = await NewPageAsync();
        await page.GotoAsync($"{BaseUrl}/global/rl", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(@"/global/brains\?view=apps$"), new() { Timeout = 40_000 });
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Brains per repo", Exact = true }))
            .ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator("iframe.global-report")).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator(".rl-repos a[href='/global/brains?view=store']").First).ToBeVisibleAsync();

        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Adoption by repo", Exact = true })).ToBeVisibleAsync(new() { Timeout = 40_000 });

        // Older addresses still open the part they named, scrolled into view.
        foreach (var (old, heading) in new[] { ("/global/brains?view=deployed", "Deployed packages"), ("/global/contract#adoption", "Adoption by repo") })
        {
            await page.GotoAsync("about:blank");
            await page.GotoAsync($"{BaseUrl}{old}", new() { WaitUntil = WaitUntilState.NetworkIdle });
            await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = heading, Exact = true })).ToBeInViewportAsync(new() { Timeout = 40_000 });
            await Assertions.Expect(page.Locator("nav.brains-views a.is-on")).ToHaveTextAsync("Apps");
        }
    }

    private async Task Training_LinksToHome_ToAddThings(string label, int width, int height, bool isMobile)
    {
        var page = await NewPageAsync(width, height, isMobile);
        await page.GotoAsync($"{BaseUrl}/global/factory", new() { WaitUntil = WaitUntilState.NetworkIdle });

        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToHaveTextAsync("Training", new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator(".factory-head, .app-empty-state").First).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator(".suggestions li a:not([href^='/global/home?add='])")).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator("input[type=file]")).ToHaveCountAsync(0);
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeLessThanOrEqualTo(1, $"Training must not scroll sideways at {label}");

        // Everything new is added on Home: a link opens its form, filled in, and is used up so a reload stays closed.
        await page.GotoAsync($"{BaseUrl}/global/home?add=behaviour&title=Walk%20backwards&text=Walk%20backwards%20slowly", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page.Locator("input[name=bf-title]")).ToHaveValueAsync("Walk backwards", new() { Timeout = 40_000 });
        await Assertions.Expect(page).Not.ToHaveURLAsync(new System.Text.RegularExpressions.Regex("add="));
    }

    [LiveAppFact]
    public async Task GlobalBrainsReposUiTests_Group01()
    {
        await Step.RunAsync("Apps_And_LegacyLinks_WorkWithoutIframes", () => Apps_And_LegacyLinks_WorkWithoutIframes());
        await Step.RunAsync("Training_LinksToHome_ToAddThings", () => Training_LinksToHome_ToAddThings("desktop", 1440, 1000, false));
        await Step.RunAsync("Training_LinksToHome_ToAddThings", () => Training_LinksToHome_ToAddThings("mobile", 390, 844, true));
    }
}
