using System.Text.Json;
using Microsoft.Playwright;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>
/// UNITE Home master-detail Radzen grid in a real browser: parent models with complete/in-progress training,
/// centered Export modal on clicking a model row with complete behaviors, and centered 3D modal on clicking a complete behavior.
/// </summary>
public class GlobalStationUiTestsB : IAsyncLifetime
{
    private const string HelperToken = "browser-test-token-0123456789abcdef";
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

    private async Task<(IBrowserContext Context, IPage Page)> NewPageAsync(bool connected, int width = 1440, int height = 1000, bool isMobile = false)
    {
        var context = await _browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = width, Height = height },
            IsMobile = isMobile,
            HasTouch = isMobile,
        });
        await GlobalPlaywrightHelper.RouteFakeUserAsync(context, BaseUrl);
        await GlobalPlaywrightHelper.StubLocalHelperAsync(context, HelperToken, connected, _actions);

        var page = await context.NewPageAsync();
        await GlobalPlaywrightHelper.StubExportAvailableAsync(page, BaseUrl);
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

    private async Task Home_MasterDetailGrid_OpensExportAnd3DModals()
    {
        var (context, page) = await NewPageAsync(connected: false, 1280, 900, isMobile: false);
        var sha = new string('a', 64);
        await page.RouteAsync($"{BaseUrl}/api/global/inventory", route => route.FulfillAsync(new()
        {
            ContentType = "application/json",
            Body = JsonSerializer.Serialize(new
            {
                generated = DateTimeOffset.UtcNow,
                isLocalPc = true,
                modelCount = 2,
                items = new object[]
                {
                    new { category = "model", categoryLabel = "Model", id = "unitree_r1_a5", name = "Unitree R1", modelId = "unitree_r1_a5", status = "Deployed", tone = "good", details = "biped · 26 joints" },
                    new { category = "model", categoryLabel = "Model", id = "idle_bot", name = "Idle Bot", modelId = "idle_bot", status = "Ready to train", tone = "info" },
                    new { category = "behaviour", categoryLabel = "Behaviour", id = "r1_walk", behaviourId = "r1_walk", name = "Walk", modelId = "unitree_r1_a5", skill = "walk", status = "Complete", tone = "good", publishedBrain = "r1_walk_v1", publishedSha256 = sha, policySha256 = sha, inStore = true, details = "walk · v1" },
                    new { category = "behaviour", categoryLabel = "Behaviour", id = "r1_jump", behaviourId = "r1_jump", name = "Jump", modelId = "unitree_r1_a5", skill = "jump", status = "In progress", tone = "warn", details = "jump · no version yet" },
                },
            }),
        }));

        await page.GotoAsync($"{BaseUrl}/global/home", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page.Locator(".unite-models-grid")).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator(".unite-models-grid")).ToContainTextAsync("Unitree R1");
        await Assertions.Expect(page.Locator(".unite-models-grid")).Not.ToContainTextAsync("Idle Bot");

        // Expand parent model row: only Complete behaviors appear under it (Walk, not Jump).
        await page.Locator(".unite-models-grid .rz-cell-toggle").First.ClickAsync();
        await Assertions.Expect(page.Locator(".unite-child-grid")).ToContainTextAsync("Walk", new() { Timeout = 15_000 });
        await Assertions.Expect(page.Locator(".unite-child-grid")).Not.ToContainTextAsync("Jump");

        // Click the parent model row to open the centered Export modal with the repo dropdown.
        await page.Locator(".unite-models-grid .unite-model-name", new() { HasText = "Unitree R1" }).ClickAsync();
        await Assertions.Expect(page.Locator(".unite-export-modal")).ToBeVisibleAsync(new() { Timeout = 15_000 });
        await Assertions.Expect(page.Locator(".unite-export-modal .unite-pack__select")).ToBeVisibleAsync();
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(page.Locator(".unite-export-modal")).ToHaveCountAsync(0, new() { Timeout = 15_000 });

        // Click a complete behavior row to open the centered 3D modal (viewer-only).
        await page.Locator(".unite-child-grid .unite-home-name", new() { HasText = "Walk" }).ClickAsync();
        await Assertions.Expect(page.Locator(".uwm")).ToBeVisibleAsync(new() { Timeout = 15_000 });
        await Assertions.Expect(page.Locator(".uwm").GetByRole(AriaRole.Button, new() { Name = "Mark Complete" })).ToHaveCountAsync(0);
        await CaptureAsync(page, "global-home-3d-modal.png");

        (await SidewaysOverflowAsync(page)).Should().BeLessThanOrEqualTo(1, "/global/home must not scroll sideways");
        await context.CloseAsync();
    }

    [LiveAppFact]
    public async Task GlobalStationUiTestsB_Group01()
    {
        await Step.RunAsync("Home_MasterDetailGrid_OpensExportAnd3DModals", () => Home_MasterDetailGrid_OpensExportAnd3DModals());
    }
}
