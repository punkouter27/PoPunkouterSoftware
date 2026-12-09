using System.Text.Json;
using Deque.AxeCore.Playwright;
using Microsoft.Playwright;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>
/// The owner's /global pages in a real browser, including the buttons that act on the PC.
/// </summary>
/// <remarks>
/// The local helper (scripts/global/local_helper.py, 127.0.0.1:5050) is stood in for by a
/// Playwright route, so nothing is ever started on the machine running the tests: the tests
/// prove that the page finds the helper, shows the PC buttons only when it is connected, and
/// sends job ids and hours (never a command). The helper's own rules are covered by
/// scripts/global/test_local_helper.py.
/// </remarks>
public class GlobalUiTests : IAsyncLifetime
{
    private const string HelperToken = "browser-test-token-0123456789abcdef";
    private static readonly string BaseUrl = LiveApp.BaseUrl;

    private IPlaywright _pw = null!;
    private IBrowser _browser = null!;
    private readonly List<PlaywrightErrorGuard> _guards = [];
    private readonly List<JsonElement> _actions = [];
    private readonly List<string?> _tokens = [];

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

    private enum Helper
    {
        Connected,
        NeedsToken,
    }

    /// <summary>A signed-in page whose calls to 127.0.0.1:5050 are answered here, not by a real helper.</summary>
    private async Task<IPage> NewPageAsync(Helper helper, int width = 1440, int height = 1000, bool isMobile = false)
    {
        var page = await _browser.NewPageAsync(new()
        {
            ViewportSize = new() { Width = width, Height = height },
            IsMobile = isMobile,
            HasTouch = isMobile,
        });
        // Same-origin requests only: the fake-user header must not be sent to the helper address.
        await GlobalPlaywrightHelper.RouteFakeUserAsync(page, BaseUrl);
        await GlobalPlaywrightHelper.StubExportAvailableAsync(page, BaseUrl);
        await GlobalPlaywrightHelper.StubLocalHelperAsync(page, HelperToken, helper == Helper.Connected, _actions, _tokens);

        _guards.Add(PlaywrightErrorGuard.Watch(page));
        return page;
    }

    private static async Task CaptureAsync(IPage page, string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "popunkoutersoftware-e2eui-shots");
        Directory.CreateDirectory(dir);
        await page.ScreenshotAsync(new() { Path = Path.Combine(dir, name), FullPage = false });
    }

    private async Task Header_ShowsTheOwnerLinks_AndTheStepperGroupsEveryTool()
    {
        var page = await NewPageAsync(Helper.Connected);
        // /global (the old hub) redirects to 0 Home.
        await page.GotoAsync($"{BaseUrl}/global", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(@"/global/home$"), new() { Timeout = 40_000 });

        // Unite opens on Home and stays lit on every Unite page (The Playground is a Unite tab, not a header link); Fleet on the workspace pages.
        foreach (var (label, href) in new[] { ("Azure", "/azure"), ("Users", "/users"), ("Unite", "/global/home"), ("Fleet", "/global/fleet") })
            await Assertions.Expect(page.Locator($".po-header a.po-header__link[href='{href}']")).ToHaveTextAsync(label);
        await Assertions.Expect(page.Locator(".po-header a.po-header__link[href='/playground']")).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator(".po-header a.po-header__link.is-active")).ToHaveTextAsync("Unite");
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToHaveTextAsync("UNITE Home", new() { Timeout = 40_000 });

        // The single UNITE page (0 Home), then The Playground, Brains, Deployed packages and Reference beside it: no More menu, no views row.
        var steps = page.Locator("nav.global-steps a.global-step");
        await Assertions.Expect(steps.First).ToBeVisibleAsync(new() { Timeout = 40_000 });
        (await page.Locator("nav.global-steps .global-step__label").AllInnerTextsAsync()).Should().Equal("Home");
        await Assertions.Expect(steps.Filter(new() { HasText = "Home" })).ToHaveAttributeAsync("aria-current", "step");
        (await page.Locator("nav.global-extras a.global-extra").AllInnerTextsAsync()).Should().Equal("The Playground", "Brains", "Deployed packages", "Reference");
        await Assertions.Expect(page.Locator("nav.global-views")).ToHaveCountAsync(0);
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        await Assertions.Expect(page.Locator(".loading-skeleton")).ToHaveCountAsync(0, new() { Timeout = 40_000 });
        await CaptureAsync(page, "global-step-home.png");

        // Reference is the contract with adoption by repo and the documents under it.
        await page.Locator("nav.global-extras a.global-extra", new() { HasText = "Reference" }).ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToHaveTextAsync("UNITE reference", new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator("nav.global-extras a.global-extra.is-active")).ToHaveTextAsync("Reference");
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Adoption by repo", Exact = true })).ToBeVisibleAsync(new() { Timeout = 40_000 });

        // Fleet has its own header link and tabs instead of the Unite bar.
        await page.Locator(".po-header a.po-header__link[href='/global/fleet']").ClickAsync();
        await Assertions.Expect(page.Locator(".po-header a.po-header__link.is-active")).ToHaveTextAsync("Fleet", new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator("nav.global-steps")).ToHaveCountAsync(0);
        (await page.Locator("nav.global-fleet-tabs a").AllInnerTextsAsync()).Should().Equal("Repos & CI", "Ship board", "Showroom");
        await Assertions.Expect(page.Locator("nav.global-fleet-tabs a[href='/global/fleet']")).ToHaveAttributeAsync("aria-current", "page");

        // The old step URLs land on 0 Home with their picks; Brains is one page whose old URLs open its views.
        await page.GotoAsync($"{BaseUrl}/global/results?model=g1&behaviour=g1_walk", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(@"/global/home\?model=g1&behaviour=g1_walk$"), new() { Timeout = 40_000 });
        await page.GotoAsync($"{BaseUrl}/global/unite/gallery", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page.Locator("nav.brains-views a[href='/global/brains?view=gallery']")).ToHaveAttributeAsync("aria-current", "page", new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator("nav.global-extras a.global-extra.is-active")).ToHaveTextAsync("Brains");
    }


    /// <summary>
    /// axe's WCAG 2.1 A/AA rules over every /global page (serious and critical only), the same gate the five core
    /// routes have. The 2026-12-01 audit found eight pages failing it unseen: inline code at 4.26:1, unlabelled
    /// Radzen progress bars and checkbox (Radzen drops a lowercase aria-label; it needs AriaLabel), and scroll
    /// boxes a keyboard could not reach.
    /// </summary>
    private async Task GlobalRoutes_HaveNoSeriousAxeViolations()
    {
        var page = await NewPageAsync(Helper.Connected);
        var found = new List<string>();
        foreach (var (route, _, ready) in RouteTable.InGroup("global"))
        {
            await page.GotoAsync($"{BaseUrl}{route}", new() { WaitUntil = WaitUntilState.NetworkIdle });
            await page.WaitForSelectorAsync(ready, new() { Timeout = 40_000 });
            await page.WaitForFunctionAsync("() => !document.querySelector('.rzi:not([aria-hidden])')");
            await page.EvaluateAsync(@"() => Promise.all(document.getAnimations()
                .filter(a => a.timeline === document.timeline && a.effect?.getTiming().iterations !== Infinity)
                .map(a => a.finished.catch(() => {})))");
            var result = await page.RunAxe(new Deque.AxeCore.Commons.AxeRunOptions
            {
                RunOnly = new Deque.AxeCore.Commons.RunOnlyOptions { Type = "tag", Values = ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"] },
            });
            found.AddRange(result.Violations
                .Where(v => v.Impact is "serious" or "critical")
                .Select(v => $"{route} [{v.Impact}] {v.Id}: {v.Nodes.Length} node(s), e.g. {v.Nodes[0].Html[..Math.Min(200, v.Nodes[0].Html.Length)]}"));
        }

        found.Should().BeEmpty("axe found serious/critical WCAG violations on /global pages");
    }

    [LiveAppFact]
    public async Task GlobalUiTests_Group01()
    {
        await Step.RunAsync("Header_ShowsTheOwnerLinks_AndTheStepperGroupsEveryTool", () => Header_ShowsTheOwnerLinks_AndTheStepperGroupsEveryTool());
    }

    [LiveAppFact]
    public async Task GlobalUiTests_Group02()
    {
        await Step.RunAsync("GlobalRoutes_HaveNoSeriousAxeViolations", () => GlobalRoutes_HaveNoSeriousAxeViolations());
    }
}
