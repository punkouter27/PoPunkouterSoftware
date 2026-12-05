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

    // ─── Ship Board ─────────────────────────────────────────────────────────────

    private async Task ShipBoard_EditsAreKeptLocally_CopiedAsJson_AndDiscarded()
    {
        var (context, page) = await NewPageAsync();
        await page.GotoAsync($"{BaseUrl}/global/readiness", new() { WaitUntil = WaitUntilState.NetworkIdle });

        var app = page.Locator(".rb-app").First;
        await Assertions.Expect(app).ToBeVisibleAsync(new() { Timeout = 40_000 });
        var repo = (await app.Locator(".rb-hd strong").InnerTextAsync()).Trim();

        // Each card's checklist opens on its own button (UI audit 2026-12-01); closed cards show none.
        await Assertions.Expect(page.Locator(".rb-ck")).ToHaveCountAsync(0);
        await app.Locator(".rb-open").ClickAsync();

        // unknown → yes → no → unknown → yes, with the keyboard as well as the mouse.
        var item = app.Locator(".rb-ck").First;
        await item.ClickAsync();
        await Assertions.Expect(item).ToHaveAttributeAsync("aria-label", new System.Text.RegularExpressions.Regex(": yes\\."));
        await item.FocusAsync();
        await page.Keyboard.PressAsync("Enter");
        await Assertions.Expect(item).ToHaveAttributeAsync("aria-label", new System.Text.RegularExpressions.Regex(": no\\."));
        await item.ClickAsync();
        await Assertions.Expect(item).ToHaveAttributeAsync("aria-label", new System.Text.RegularExpressions.Regex(": not answered\\."));
        await item.ClickAsync();
        await Assertions.Expect(page.GetByText("unsaved changes")).ToBeVisibleAsync();

        // Local edits survive a reload, as on the old page.
        await page.ReloadAsync(new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page.GetByText("unsaved changes")).ToBeVisibleAsync(new() { Timeout = 40_000 });
        var cardAgain = page.Locator(".rb-app").Filter(new() { HasText = repo }).First;
        await cardAgain.Locator(".rb-open").ClickAsync();
        await Assertions.Expect(cardAgain.Locator(".rb-ck").First).ToHaveAttributeAsync("aria-label", new System.Text.RegularExpressions.Regex(": yes\\."));

        // The local helper is retired: the board is saved by copying readiness.json into the repo, never pushed from here.
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Save to config" })).ToHaveCountAsync(0);
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Push to the live site" })).ToHaveCountAsync(0);
        await page.GetByRole(AriaRole.Button, new() { Name = "Copy JSON" }).ClickAsync();
        await Assertions.Expect(page.Locator(".global-output")).ToContainTextAsync("readiness.json");
        await CaptureAsync(page, "global-readiness-desktop.png");

        await page.GetByRole(AriaRole.Button, new() { Name = "Discard my edits" }).ClickAsync();
        await Assertions.Expect(page.GetByText("unsaved changes")).ToHaveCountAsync(0);
        await page.ReloadAsync(new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page.Locator(".rb-app").First).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(page.GetByText("unsaved changes")).ToHaveCountAsync(0);
        await context.CloseAsync();
    }

    private async Task ShipBoard_StageSelect_MovesTheCard_AndClosestToShippingIsListed()
    {
        var (context, page) = await NewPageAsync(helperConnected: false);
        await page.GotoAsync($"{BaseUrl}/global/readiness", new() { WaitUntil = WaitUntilState.NetworkIdle });

        var app = page.Locator(".rb-app").First;
        await Assertions.Expect(app).ToBeVisibleAsync(new() { Timeout = 40_000 });
        var repo = (await app.Locator(".rb-hd strong").InnerTextAsync()).Trim();
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Save to config" })).ToHaveCountAsync(0);

        await app.Locator(".rb-open").ClickAsync();
        await RadzenUi.PickAsync(page, app.Locator(".rb-select"), "Shipped");
        var shipped = page.GetByRole(AriaRole.Region, new() { Name = "Shipped" });
        await Assertions.Expect(shipped.Locator(".rb-app").Filter(new() { HasText = repo })).ToHaveCountAsync(1);
        await Assertions.Expect(page.Locator(".rb-closest li").First).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator(".rb-closest")).Not.ToContainTextAsync(repo + " ");
        await page.GetByRole(AriaRole.Button, new() { Name = "Discard my edits" }).ClickAsync();
        await Assertions.Expect(page.GetByText("unsaved changes")).ToHaveCountAsync(0);
        await context.CloseAsync();
    }

    private async Task ShipBoard_OnAPhone_TheColumnsStack_AndNothingScrollsSideways()
    {
        var (context, page) = await NewPageAsync(helperConnected: false, width: 390, height: 844, isMobile: true);
        await page.GotoAsync($"{BaseUrl}/global/readiness", new() { WaitUntil = WaitUntilState.NetworkIdle });

        await Assertions.Expect(page.Locator(".rb-app").First).ToBeVisibleAsync(new() { Timeout = 40_000 });
        (await SidewaysOverflowAsync(page)).Should().BeLessThanOrEqualTo(1);
        // On a phone the five stage columns stack in one column, so the board never scrolls sideways either.
        var inner = await page.Locator(".rb-board").EvaluateAsync<int>("b => b.scrollWidth - b.clientWidth");
        inner.Should().BeLessThanOrEqualTo(1, "the stage columns stack on a phone");
        var columnLefts = await page.Locator(".rb-col").EvaluateAllAsync<double[]>("cols => cols.map(c => Math.round(c.getBoundingClientRect().left))");
        columnLefts.Distinct().Should().ContainSingle("every stage column starts at the same left edge when stacked");
        await CaptureAsync(page, "global-readiness-mobile.png");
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

    [LiveAppFact]
    public async Task GlobalStationUiTestsC_Group02()
    {
        await Step.RunAsync("ShipBoard_EditsAreKeptLocally_CopiedAsJson_AndDiscarded", () => ShipBoard_EditsAreKeptLocally_CopiedAsJson_AndDiscarded());
        _actions.Clear();
        _imageRequests.Clear();
        await Step.RunAsync("ShipBoard_StageSelect_MovesTheCard_AndClosestToShippingIsListed", () => ShipBoard_StageSelect_MovesTheCard_AndClosestToShippingIsListed());
        await Step.RunAsync("ShipBoard_OnAPhone_TheColumnsStack_AndNothingScrollsSideways", () => ShipBoard_OnAPhone_TheColumnsStack_AndNothingScrollsSideways());
    }
}
