using System.Text.Json;
using Microsoft.Playwright;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>
/// Showroom, Ship Board and Idea Incubator in a real browser.
/// </summary>
/// <remarks>
/// GitHub is never reached: raw/media.githubusercontent.com are routed to a 1×1 PNG (or a 404
/// where a test needs a missing picture). The local helper is a Playwright route as in
/// <see cref="GlobalUiTests"/>, so saving and pushing only record what the page would send.
/// </remarks>
public class GlobalStationUiTestsC : IAsyncLifetime
{
    private const string HelperToken = "browser-test-token-0123456789abcdef";
    private static readonly string BaseUrl = LiveApp.BaseUrl;
    private static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    private IPlaywright _pw = null!;
    private IBrowser _browser = null!;
    private readonly List<PlaywrightErrorGuard> _guards = [];
    private readonly List<JsonElement> _actions = [];
    private readonly List<string> _imageRequests = [];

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

    private async Task<(IBrowserContext Context, IPage Page)> NewPageAsync(
        bool helperConnected = true, bool imagesMissing = false, int width = 1440, int height = 1000, bool isMobile = false)
    {
        var context = await _browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = width, Height = height },
            IsMobile = isMobile,
            HasTouch = isMobile,
            // Copy JSON writes to the clipboard; a denied write logs a console error the error guard fails on.
            Permissions = ["clipboard-read", "clipboard-write"],
        });
        var page = await context.NewPageAsync();
        await GlobalPlaywrightHelper.RouteFakeUserAsync(page, BaseUrl);
        if (imagesMissing)
        {
            // The wall's own thumbnails gone too (a deploy without App_Data/global/showroom).
            await page.RouteAsync($"{BaseUrl}/api/global/showroom/**", route => route.FulfillAsync(new() { Status = 404, Body = "" }));
        }

        await page.RouteAsync("https://*.githubusercontent.com/**", async route =>
        {
            _imageRequests.Add(route.Request.Url);
            if (imagesMissing)
                await route.FulfillAsync(new() { Status = 404, Body = "" });
            else
                await route.FulfillAsync(new() { Status = 200, ContentType = "image/png", BodyBytes = TinyPng });
        });
        await GlobalPlaywrightHelper.StubLocalHelperAsync(page, HelperToken, helperConnected, _actions, preserveExistingToken: true);

        // The missing-picture test serves 404s on purpose; every other page must stay error-free.
        if (!imagesMissing)
            _guards.Add(PlaywrightErrorGuard.Watch(page));
        return (context, page);
    }

    private static async Task CaptureAsync(IPage page, string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "popunkoutersoftware-e2eui-shots");
        Directory.CreateDirectory(dir);
        await page.ScreenshotAsync(new() { Path = Path.Combine(dir, name), FullPage = false });
    }

    private static async Task<int> SidewaysOverflowAsync(IPage page) =>
        await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");

    // ─── Showroom ───────────────────────────────────────────────────────────────

    private async Task Showroom_ShowsSmallThumbnails_AndPagesThroughTheOriginalsOnGitHub(string label, int width, int height, bool isMobile)
    {
        var (context, page) = await NewPageAsync(helperConnected: false, width: width, height: height, isMobile: isMobile);
        await page.GotoAsync($"{BaseUrl}/global/showroom", new() { WaitUntil = WaitUntilState.NetworkIdle });

        // The wall draws the crawler's small WebP copies, never the multi-megabyte originals.
        var hero = page.Locator(".sr-hero img[src^='/api/global/showroom/']").First;
        await Assertions.Expect(hero).ToBeVisibleAsync(new() { Timeout = 40_000 });
        (await hero.GetAttributeAsync("src")).Should().MatchRegex("/api/global/showroom/[0-9a-f]{16}-h\\.webp$");
        (await page.Locator(".sr-thumb img[src^='/api/global/showroom/']").CountAsync()).Should().BeGreaterThan(0);
        await Assertions.Expect(page.GetByText("only captures pushed to GitHub appear")).ToBeVisibleAsync();
        (await SidewaysOverflowAsync(page)).Should().BeLessThanOrEqualTo(1, $"the wall must not scroll sideways at {label}");
        await CaptureAsync(page, $"global-showroom-{label}.png");

        // The first card with a reel of 2+ pages through it with the keyboard.
        var card = page.Locator(".sr-card").Filter(new() { Has = page.Locator(".sr-thumbs") }).First;
        await card.Locator(".sr-hero").ClickAsync();
        var dialog = page.GetByRole(AriaRole.Dialog);
        await Assertions.Expect(dialog).ToBeVisibleAsync();
        await Assertions.Expect(dialog.Locator(".sr-caption")).ToContainTextAsync("(1/");
        var original = await dialog.Locator("img").GetAttributeAsync("src");
        original.Should().MatchRegex("^https://(raw|media)\\.githubusercontent\\.com/", "the lightbox shows the original");
        original.Should().NotContain("/PoBox/PoBox/", "the path inside the repo drops the repo folder");
        await page.Keyboard.PressAsync("ArrowRight");
        await Assertions.Expect(dialog.Locator(".sr-caption")).ToContainTextAsync("(2/");
        await page.Keyboard.PressAsync("ArrowLeft");
        await Assertions.Expect(dialog.Locator(".sr-caption")).ToContainTextAsync("(1/");
        if (!isMobile)
            await CaptureAsync(page, "global-showroom-lightbox.png");
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(dialog).ToHaveCountAsync(0);

        // Filters narrow the wall.
        var all = await page.Locator(".sr-card").CountAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Blazor", Exact = true }).ClickAsync();
        var blazor = await page.Locator(".sr-card").CountAsync();
        blazor.Should().BeGreaterThan(0).And.BeLessThan(all);
        await Assertions.Expect(page.Locator(".sr-card .global-tag").First).ToHaveTextAsync("Blazor");
        await context.CloseAsync();
    }

    private async Task Showroom_APictureThatWillNotLoad_ShowsAQuietPlaceholder()
    {
        var (context, page) = await NewPageAsync(helperConnected: false, imagesMissing: true);
        await page.GotoAsync($"{BaseUrl}/global/showroom", new() { WaitUntil = WaitUntilState.NetworkIdle });

        var placeholder = page.Locator(".sr-hero .sr-missing").First;
        await Assertions.Expect(placeholder).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(placeholder).ToHaveTextAsync("picture not on GitHub");
        // A failed thumbnail goes straight to the placeholder; it never falls back to a multi-megabyte original.
        (await page.Locator(".sr-hero img").CountAsync()).Should().Be(0, "every hero, thumbnail or not, ends as the placeholder");
        await context.CloseAsync();
    }

    [LiveAppFact]
    public async Task GlobalStationUiTestsC_Group01()
    {
        await Step.RunAsync("Showroom_ShowsSmallThumbnails_AndPagesThroughTheOriginalsOnGitHub", () => Showroom_ShowsSmallThumbnails_AndPagesThroughTheOriginalsOnGitHub("desktop", 1440, 1000, false));
        _actions.Clear();
        await Step.RunAsync("Showroom_ShowsSmallThumbnails_AndPagesThroughTheOriginalsOnGitHub", () => Showroom_ShowsSmallThumbnails_AndPagesThroughTheOriginalsOnGitHub("mobile", 390, 844, true));
        _actions.Clear();
        _imageRequests.Clear();
        await Step.RunAsync("Showroom_APictureThatWillNotLoad_ShowsAQuietPlaceholder", () => Showroom_APictureThatWillNotLoad_ShowsAQuietPlaceholder());
    }
}
