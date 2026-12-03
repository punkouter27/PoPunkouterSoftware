using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>
/// End-to-end 3D check on Step 5 · View finished behaviour (the one page that shows a finished behaviour in 3D, owner
/// 2026-12-03): the 5-segment worm's crawl brain from its laptop run (docs/unite/behaviour_runs/worm_crawl_v3, git-ignored,
/// so the test skips on a machine without it) is picked, its 3D player opens, MuJoCo 4.1.0 WASM + <c>worm.gen.js</c> +
/// <c>skin.glb</c> start with zero console/page errors, the simulation clock advances, and an environment chip switches
/// the player into that environment. The results list and the behaviour's detail are stood in for; the brain's own
/// .onnx and sidecar are served from the run folder.
/// </summary>
public sealed class UniteWormE2eUiTests : IAsyncLifetime
{
    private const string Run = "worm_crawl_v3";
    private const string Behaviour = "worm_crawl";
    private static readonly string BaseUrl = LiveApp.BaseUrl;
    private IPlaywright _pw = null!;
    private IBrowser _browser = null!;
    private readonly List<PlaywrightErrorGuard> _guards = [];

    /// <summary>The run folder with the brain, or null when this machine has not trained it.</summary>
    internal static string? RunFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var folder = Path.Combine(dir.FullName, "docs", "unite", "behaviour_runs", Run);
            if (File.Exists(Path.Combine(folder, "policy.onnx")) && File.Exists(Path.Combine(folder, "policy.json")))
                return folder;
        }

        return null;
    }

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

    [WormRunFact]
    public async Task Worm_FinishedCrawl_PlaysInStep5()
    {
        var folder = RunFolder()!;
        var onnx = await File.ReadAllBytesAsync(Path.Combine(folder, "policy.onnx"));
        var sidecar = await File.ReadAllBytesAsync(Path.Combine(folder, "policy.json"));
        var sha = Convert.ToHexStringLower(SHA256.HashData(onnx));

        var page = await _browser.NewPageAsync(new() { ViewportSize = new() { Width = 1440, Height = 1000 } });
        await page.RouteAsync($"{BaseUrl}/**", route => route.ContinueAsync(new()
        {
            Headers = new Dictionary<string, string>(route.Request.Headers) { ["X-Fake-User"] = "browser-test" },
        }));
        var corners = new Dictionary<string, bool> { ["nominal"] = true, ["push"] = true, ["slope"] = true };
        var results = JsonSerializer.Serialize(new
        {
            generated = DateTimeOffset.UtcNow,
            results = new object[]
            {
                new
                {
                    behaviourId = Behaviour, behaviourTitle = "Crawl", creature = "worm", skill = "crawl", behaviourStatus = "in-progress",
                    inStore = false, requirements = "Crawl forward without limbs.", finishedAt = DateTimeOffset.UtcNow.AddHours(-1),
                    curve = Array.Empty<double>(),
                    result = new
                    {
                        policySha256 = sha, runId = Run, target = "laptop", tier = "release", portable = true, envSteps = 29_491_200,
                        meetsContract = true, corners, checks = Array.Empty<object>(), contractMajor = 3, currentContractMajor = 3,
                    },
                },
            },
        });
        var detail = JsonSerializer.Serialize(new
        {
            behaviour = new { id = Behaviour, title = "Crawl", creature = "worm", skill = "crawl", status = "in-progress" },
            candidates = new[] { new { policySha256 = sha, runId = Run, target = "laptop", tier = "release", portable = true, contractMajor = 3 } },
        });
        await page.RouteAsync("**/api/global/results", route => route.FulfillAsync(new() { Status = 200, ContentType = "application/json", Body = results }));
        await page.RouteAsync($"**/api/global/behaviours/{Behaviour}", route => route.FulfillAsync(new() { Status = 200, ContentType = "application/json", Body = detail }));
        await page.RouteAsync($"**/api/global/behaviours/{Behaviour}/candidates/{sha}/onnx", route =>
            route.FulfillAsync(new() { Status = 200, ContentType = "application/octet-stream", BodyBytes = onnx }));
        await page.RouteAsync($"**/api/global/behaviours/{Behaviour}/candidates/{sha}/sidecar", route =>
            route.FulfillAsync(new() { Status = 200, ContentType = "application/json", BodyBytes = sidecar }));
        _guards.Add(PlaywrightErrorGuard.Watch(page));

        await page.GotoAsync($"{BaseUrl}/global/results?model=worm&behaviour={Behaviour}&run={Run}", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToHaveTextAsync("Step 5 · View finished behaviour", new() { Timeout = 40_000 });
        // one page: no model or brain picker, only the brain picked on Step 4
        await Assertions.Expect(page.Locator(".rz-dropdown")).ToHaveCountAsync(0);
        await page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^Watch in 3D: ") }).ClickAsync();

        var canvas = page.Locator("canvas.ul-canvas");
        await Assertions.Expect(canvas).ToBeVisibleAsync(new() { Timeout = 45_000 });
        await Assertions.Expect(page.Locator(".ul-overlay")).ToHaveCountAsync(0, new() { Timeout = 45_000 });
        await Assertions.Expect(page.Locator(".ul-error")).ToHaveCountAsync(0);

        var playBtn = page.GetByRole(AriaRole.Button, new() { Name = "Play", Exact = true });
        if (await playBtn.CountAsync() > 0 && await playBtn.IsEnabledAsync())
            await playBtn.ClickAsync();
        await Assertions.Expect(page.Locator(".ul-clock"))
            .ToHaveTextAsync(new Regex(@"t = (?!0\.0 s)\d+\.\d s"), new() { Timeout = 15_000 });

        // an environment chip plays it there, on the same player
        var push = page.Locator(".corner-grid button", new() { HasTextRegex = new Regex("^push") });
        await push.ClickAsync();
        await Assertions.Expect(push).ToHaveAttributeAsync("aria-pressed", "true");
        await Assertions.Expect(canvas).ToHaveCountAsync(1);
    }
}

/// <summary>A live-app fact that also skips when this machine has no worm_crawl_v3 run folder (it is git-ignored).</summary>
public sealed class WormRunFactAttribute : FactAttribute
{
    public WormRunFactAttribute() =>
        Skip = LiveApp.SkipReason ?? (UniteWormE2eUiTests.RunFolder() is null
            ? "No docs/unite/behaviour_runs/worm_crawl_v3 on this machine: train it with scripts/global/unite_pipeline.py run worm_crawl --run worm_crawl_v3"
            : null);
}
