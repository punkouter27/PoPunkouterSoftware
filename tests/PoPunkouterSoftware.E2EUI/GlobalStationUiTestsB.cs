using System.Text.Json;
using Microsoft.Playwright;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>
/// The training queue planner and the brain vault in a real browser. The local helper is a Playwright
/// route (as in GlobalUiTests), so nothing runs on the machine: these tests prove what the pages
/// send — job ids, hours and brain paths, never a command — and that the planner and stars work
/// without the helper too.
/// </summary>
public class GlobalStationUiTestsB : IAsyncLifetime
{
    private const string HelperToken = "browser-test-token-0123456789abcdef";
    private static readonly string BaseUrl = LiveApp.BaseUrl;
    private static readonly string[] IdAndHours = ["hours", "id"];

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
            AcceptDownloads = true,
            // Copy buttons write to the clipboard; a denied write logs a console error the error guard fails on.
            Permissions = ["clipboard-read", "clipboard-write"],
        });
        await GlobalPlaywrightHelper.RouteFakeUserAsync(context, BaseUrl);
        await GlobalPlaywrightHelper.StubLocalHelperAsync(context, HelperToken, connected, _actions);

        var page = await context.NewPageAsync();
        _guards.Add(PlaywrightErrorGuard.Watch(page));
        return (context, page);
    }

    private static async Task CaptureAsync(IPage page, string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "popunkoutersoftware-e2eui-shots");
        Directory.CreateDirectory(dir);
        await page.ScreenshotAsync(new() { Path = Path.Combine(dir, name), FullPage = false });
    }

    private static readonly string[] StubBrainFiles = ["policy.onnx"];

    private static async Task<int> SidewaysOverflowAsync(IPage page) =>
        await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");

    // ─── Brain store ───────────────────────────────────────────────────────────

    private async Task Brains_Phone_Store_CopiesTheFetchCommand_AndSendsExportToStep6()
    {
        var (context, page) = await NewPageAsync(connected: false, 390, 844, isMobile: true);
        // The committed store snapshot can be empty, so the store is stood in for with one portable R1 brain.
        await page.RouteAsync($"{BaseUrl}/api/global/brains", route => route.FulfillAsync(new()
        {
            ContentType = "application/json",
            Body = JsonSerializer.Serialize(new
            {
                generated = DateTimeOffset.UtcNow,
                brains = new[]
                {
                    new
                    {
                        name = "r1_walk_v1", app = "PoRobotTrain", creature = "unitree_r1_a5", skill = "walk", status = "complete",
                        portable = true, policySha256 = new string('a', 64), files = StubBrainFiles,
                    },
                },
                runs = Array.Empty<object>(),
                skills = Array.Empty<object>(),
            }),
        }));
        await page.GotoAsync($"{BaseUrl}/global/brains?view=store", new() { WaitUntil = WaitUntilState.NetworkIdle });

        // The R1 skills list moved to Behaviours (UI audit 2026-12-01): the store comes first.
        await Assertions.Expect(page.Locator(".brains-brain").First).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator(".brains-skill")).ToHaveCountAsync(0);
        await Assertions.Expect(RadzenUi.Label(page.Locator(".brains-select"))).ToContainTextAsync("unitree_r1_a5");

        var brain = page.Locator(".brains-brain").Filter(new() { Has = page.GetByRole(AriaRole.Link, new() { NameRegex = new("^Export .+: the Complete brains of its model$") }) }).First;
        var sha = await brain.Locator(".global-mono[title]").GetAttributeAsync("title");
        sha.Should().MatchRegex("^[0-9a-f]{64}$");
        // Export to a repo has one home, Step 6's Complete view; the store links there, narrowed to the brain's model.
        await Assertions.Expect(brain.GetByRole(AriaRole.Link, new() { NameRegex = new("^Export .+: the Complete brains of its model$") }))
            .ToHaveAttributeAsync("href", new System.Text.RegularExpressions.Regex(@"^/global/brains\?model=[a-z0-9_]+$"));
        (await SidewaysOverflowAsync(page)).Should().BeLessThanOrEqualTo(1, "/global/brains must not scroll sideways on a phone");
        await CaptureAsync(page, "global-brains-mobile.png");

        // The local helper is retired: the page hands over a fetch command naming the brain's hash, and runs nothing itself.
        await brain.GetByRole(AriaRole.Button, new() { NameRegex = new("^Copy the fetch command for ") }).ClickAsync();
        var output = page.Locator(".global-output");
        await Assertions.Expect(output).ToContainTextAsync($"brains.py fetch {sha}");
        _actions.Should().BeEmpty("nothing is sent to a helper");
        await context.CloseAsync();
    }



    [LiveAppFact]
    public async Task GlobalStationUiTestsB_Group01()
    {
        await Step.RunAsync("Brains_Phone_Store_CopiesTheFetchCommand_AndSendsExportToStep6", () => Brains_Phone_Store_CopiesTheFetchCommand_AndSendsExportToStep6());
    }
}
