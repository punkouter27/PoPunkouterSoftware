using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>
/// End-to-end 3D viewer check for the UNITE v3 3-segment worm (<c>worm3</c>): opens <c>/global/unite/live?creature=worm3</c>,
/// verifies MuJoCo 4.1.0 WASM + <c>worm3.gen.js</c> + <c>skin.glb</c> initialize with zero console/page errors,
/// and confirms the live 3D simulation advances time.
/// </summary>
public sealed class UniteWormE2eUiTests : IAsyncLifetime
{
    private static readonly string BaseUrl = LiveApp.BaseUrl;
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

    [LiveAppFact]
    public async Task Worm3_LoadsAndStepsInLive3DViewer()
    {
        var page = await _browser.NewPageAsync(new() { ViewportSize = new() { Width = 1440, Height = 1000 } });
        await page.RouteAsync($"{BaseUrl}/**", route => route.ContinueAsync(new()
        {
            Headers = new Dictionary<string, string>(route.Request.Headers) { ["X-Fake-User"] = "browser-test" },
        }));
        _guards.Add(PlaywrightErrorGuard.Watch(page));

        await page.GotoAsync($"{BaseUrl}/global/unite/live?creature=worm3", new() { WaitUntil = WaitUntilState.NetworkIdle });

        var canvas = page.Locator("canvas.ul-canvas");
        await Assertions.Expect(canvas).ToBeVisibleAsync(new() { Timeout = 45_000 });
        await Assertions.Expect(page.Locator(".ul-overlay")).ToHaveCountAsync(0, new() { Timeout = 45_000 });
        await Assertions.Expect(page.Locator(".ul-error")).ToHaveCountAsync(0);

        // Start playback if paused, then confirm the simulation clock advances past t = 0.0 s.
        var playBtn = page.GetByRole(AriaRole.Button, new() { Name = "Play", Exact = true });
        if (await playBtn.CountAsync() > 0 && await playBtn.IsEnabledAsync())
            await playBtn.ClickAsync();

        await Assertions.Expect(page.Locator(".ul-clock"))
            .ToHaveTextAsync(new Regex(@"t = (?!0\.0 s)\d+\.\d s"), new() { Timeout = 15_000 });
    }
}
