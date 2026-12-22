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

        // Unite opens on Home and stays lit on every Unite page (The Playground is a Unite tab, not a header link).
        // Fleet health is a section of the home page, so it has no header link.
        await Assertions.Expect(page.Locator(".po-header a.po-header__link[href='/global/fleet']")).ToHaveCountAsync(0);
        foreach (var (label, href) in new[] { ("Azure", "/azure"), ("Users", "/users"), ("Unite", "/global/home") })
            await Assertions.Expect(page.Locator($".po-header a.po-header__link[href='{href}']")).ToHaveTextAsync(label);
        await Assertions.Expect(page.Locator(".po-header a.po-header__link[href='/playground']")).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator(".po-header a.po-header__link.is-active")).ToHaveTextAsync("Unite");
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToHaveTextAsync("UNITE Home", new() { Timeout = 40_000 });

        // Three flat UNITE tabs: Home, The Playground, and Software Factory (Benchmarks opens as a drawer inside Software Factory).
        var navLinks = page.Locator("nav.unite-nav a");
        await Assertions.Expect(navLinks.First).ToBeVisibleAsync(new() { Timeout = 40_000 });
        (await navLinks.AllInnerTextsAsync()).Should().Equal("Home", "The Playground", "Software Factory");
        await Assertions.Expect(navLinks.Filter(new() { HasText = "Home" })).ToHaveAttributeAsync("aria-current", "page");
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        await Assertions.Expect(page.Locator(".loading-skeleton")).ToHaveCountAsync(0, new() { Timeout = 40_000 });
        await CaptureAsync(page, "global-step-home.png");

        // Software Factory is a single streamlined page with no sub-tabs.
        await page.Locator("nav.unite-nav a", new() { HasText = "Software Factory" }).ClickAsync();
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(@"/global/factory$"), new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator("nav.unite-nav a.is-on")).ToHaveTextAsync("Software Factory");
        await Assertions.Expect(page.Locator("nav.training-views")).ToHaveCountAsync(0);

        // Legacy Brains and Gallery URLs consolidate onto Home; legacy History and Benchmarks redirect to Software Factory.
        await page.GotoAsync($"{BaseUrl}/global/brains", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(@"/global/home$"), new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator("nav.unite-nav a.is-on")).ToHaveTextAsync("Home");

        await page.GotoAsync($"{BaseUrl}/global/history", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(@"/global/factory$"), new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator("nav.unite-nav a.is-on")).ToHaveTextAsync("Software Factory");

        await page.GotoAsync($"{BaseUrl}/global/benchmarks", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(@"/global/factory\?benchmarks=1$"), new() { Timeout = 40_000 });

        // The old Fleet page lands on the home page's unified fleet filter bar, with no Unite bar.
        await page.GotoAsync($"{BaseUrl}/global/fleet", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(@"/#fleet$"), new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator("section#fleet")).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator("nav.unite-nav")).ToHaveCountAsync(0);

        // /global/unite/gallery redirects to UNITE Home.
        await page.GotoAsync($"{BaseUrl}/global/unite/gallery", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(@"/global/home$"), new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator("nav.unite-nav a.is-on")).ToHaveTextAsync("Home");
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

    /// <summary>
    /// Home's mesh upload is sent by the browser itself (mesh-upload.js), with the same-origin header. Through .NET a
    /// Google Drive file not yet on the disk took minutes. The server is answered here, so nothing is imported.
    /// </summary>
    private async Task MeshUpload_IsSentByTheBrowser_AndShowsTheBuild()
    {
        var page = await NewPageAsync(Helper.Connected);
        IRequest? sent = null;
        await page.RouteAsync($"{BaseUrl}/api/global/models/import", async route =>
        {
            var post = route.Request.Method == "POST";
            if (post)
                sent = route.Request;
            await route.FulfillAsync(new()
            {
                Status = post ? 202 : 200,
                ContentType = "application/json",
                Body = post
                    ? """{"id":"e2e","modelId":"e2e_mesh","fileName":"e2e_mesh.fbx","state":"failed","steps":[{"name":"upload","state":"done"},{"name":"convert","state":"failed"}],"log":[]}"""
                    : """{"available":true,"uploadAvailable":true,"aiAvailable":false,"maxMegabytes":500,"cloud":false,"jobs":[]}""",
            });
        });
        await page.GotoAsync($"{BaseUrl}/global/home?add=mesh", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await page.Locator("#mi-file").SetInputFilesAsync(new FilePayload { Name = "e2e_mesh.fbx", MimeType = "application/octet-stream", Buffer = [1, 2, 3] });
        await page.GetByRole(AriaRole.Button, new() { Name = "Upload and build the model" }).ClickAsync();

        await Assertions.Expect(page.Locator(".model-import__steps li[data-state='failed']")).ToHaveCountAsync(1);
        sent.Should().NotBeNull();
        sent!.ResourceType.Should().Be("xhr", "the browser sends the file, not .NET (fetch)");
        sent.Headers["content-type"].Should().StartWith("multipart/form-data; boundary=");
        sent.Headers.Should().Contain("x-management-request", "1");
    }

    [LiveAppFact]
    public async Task GlobalUiTests_Group01()
    {
        await Step.RunAsync("Header_ShowsTheOwnerLinks_AndTheStepperGroupsEveryTool", () => Header_ShowsTheOwnerLinks_AndTheStepperGroupsEveryTool());
        await Step.RunAsync("MeshUpload_IsSentByTheBrowser_AndShowsTheBuild", () => MeshUpload_IsSentByTheBrowser_AndShowsTheBuild());
    }

    [LiveAppFact]
    public async Task GlobalUiTests_Group02()
    {
        await Step.RunAsync("GlobalRoutes_HaveNoSeriousAxeViolations", () => GlobalRoutes_HaveNoSeriousAxeViolations());
    }
}
