#:package Microsoft.Playwright@1.64.1
#:package Deque.AxeCore.Playwright@4.14.0
#:property PublishAot=false
#:property CopyLocalLockFileAssemblies=true
#:property JsonSerializerIsReflectionEnabledByDefault=true
#:property ManagePackageVersionsCentrally=false
#:property TreatWarningsAsErrors=false
#:property AnalysisLevel=none
// The UI audit behind scripts/audit-ui.ps1 (run that, not this). For every route in tests/routes.json, at 1280 and
// 390 px in a Chromium with GPU flags: HTTP status, console / page / iframe errors, failed requests, #blazor-error-ui,
// WebGPU adapter + WebGL2, sideways scroll, the .po-version stamp (present, below the content on phones), axe
// WCAG 2.1 A/AA serious+critical (desktop), and a screenshot. Writes audit.json and prints one line per load.
//   dotnet run audit.cs -- <baseUrl> <outDir> <routes.json> [headed] [live]
// live: only the first three routes (/, /diag and one deep page), desktop only — the F1 budget.
using System.Text.Json;
using Deque.AxeCore.Playwright;
using Microsoft.Playwright;

var baseUrl = args[0].TrimEnd('/');
var outDir = args[1];
var headed = args.Contains("headed");
var live = args.Contains("live");
Directory.CreateDirectory(outDir);

using var table = JsonDocument.Parse(File.ReadAllText(args[2]));
var routes = table.RootElement.GetProperty("routes").EnumerateArray().Select(r => r.GetProperty("path").GetString()!).ToList();
routes.Add("/no-such-page-audit");  // the 404 page renders in the shell with a real 404
if (live)
    routes = ["/", "/diag", "/global/unite/gallery"];

using var pw = await Playwright.CreateAsync();
var channel = Environment.GetEnvironmentVariable("BROWSER_CHANNEL");
if (string.IsNullOrWhiteSpace(channel) && OperatingSystem.IsWindows())
    channel = "msedge";
await using var browser = await pw.Chromium.LaunchAsync(new()
{
    Channel = string.IsNullOrWhiteSpace(channel) ? null : channel,
    Headless = !headed,
    Args = ["--enable-unsafe-webgpu", "--enable-features=Vulkan,WebGPU", "--ignore-gpu-blocklist", "--enable-gpu-rasterization", "--use-angle=d3d11"],
});

var results = new List<object>();
var problems = 0;
foreach (var width in live ? new[] { 1280 } : new[] { 1280, 390 })
{
    var ctx = await browser.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = width == 390 ? 844 : 800 } });
    foreach (var route in routes)
    {
        var page = await ctx.NewPageAsync();
        var errors = new List<string>();
        page.Console += (_, m) => { if (m.Type == "error") errors.Add("console: " + m.Text); };
        page.PageError += (_, e) => errors.Add("page: " + e);
        page.RequestFailed += (_, r) => errors.Add($"request: {r.Method} {r.Url} {r.Failure}");
        var status = 0;
        try
        {
            status = (await page.GotoAsync(baseUrl + route, new() { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 60000 }))?.Status ?? 0;
            await page.WaitForTimeoutAsync(live ? 1500 : 2500);
        }
        catch (PlaywrightException ex) { errors.Add("navigation: " + ex.Message); }

        var probe = await page.EvaluateAsync<JsonElement>(@"async () => {
            const q = s => document.querySelector(s);
            const shown = el => !!el && getComputedStyle(el).display !== 'none' && el.getBoundingClientRect().width > 0;
            let gpu = 'absent'; try { if (navigator.gpu) gpu = (await navigator.gpu.requestAdapter()) ? 'adapter' : 'no-adapter'; } catch (e) { gpu = 'error'; }
            let webgl2 = false; try { webgl2 = !!document.createElement('canvas').getContext('webgl2'); } catch {}
            const v = q('.po-version'), main = q('main');
            return { errorUi: shown(q('#blazor-error-ui')), version: v ? v.innerText.trim() : null,
                     stampBelowContent: !v || !main || v.getBoundingClientRect().top + scrollY >= main.getBoundingClientRect().bottom + scrollY - 1,
                     sideways: document.documentElement.scrollWidth > document.documentElement.clientWidth, gpu, webgl2 };
        }");
        var name = route == "/" ? "home" : route.Trim('/').Replace('/', '_').Replace('?', '_').Replace('=', '-');
        await page.ScreenshotAsync(new() { Path = Path.Combine(outDir, $"{width}_{name}.png"), FullPage = width == 390 });

        string[] axe = [];
        if (width == 1280)
        {
            var res = await page.RunAxe(new Deque.AxeCore.Commons.AxeRunOptions
            {
                RunOnly = new Deque.AxeCore.Commons.RunOnlyOptions { Type = "tag", Values = ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"] },
            });
            axe = [.. res.Violations.Where(v => v.Impact is "serious" or "critical")
                .SelectMany(v => v.Nodes.Select(n => $"{v.Id}: {string.Join(" ", n.Target)}"))];
        }

        var expected404 = route.StartsWith("/no-such-page", StringComparison.Ordinal);
        // Chrome logs the deliberate 404 itself; the refused 127.0.0.1:5050 ping is the owner's local helper being off.
        // Chrome's console line for that refused ping carries no URL, so it is paired with the request failure.
        var helperOff = errors.Any(e => e.StartsWith("request:", StringComparison.Ordinal) && e.Contains("127.0.0.1:5050", StringComparison.Ordinal));
        var real = errors.Where(e => !(expected404 && e.Contains("404", StringComparison.Ordinal))
                                     && !e.Contains("127.0.0.1:5050", StringComparison.Ordinal)
                                     && !(helperOff && e == "console: Failed to load resource: net::ERR_CONNECTION_REFUSED")).ToList();
        var bad = real.Count > 0 || axe.Length > 0 || probe.GetProperty("errorUi").GetBoolean() || probe.GetProperty("sideways").GetBoolean()
                  || probe.GetProperty("version").ValueKind == JsonValueKind.Null || !probe.GetProperty("stampBelowContent").GetBoolean() && width == 390
                  || probe.GetProperty("gpu").GetString() != "adapter" || !probe.GetProperty("webgl2").GetBoolean()
                  || (status is < 200 or >= 400) && !expected404;
        if (bad) problems++;
        results.Add(new { width, route, status, errors, axe, probe });
        Console.WriteLine($"{(bad ? "FAIL" : "ok  ")} {width} {route} {status} errors={real.Count} axe={axe.Length} gpu={probe.GetProperty("gpu")} webgl2={probe.GetProperty("webgl2")}"
                          + (bad ? " " + string.Join(" | ", real.Concat(axe).Take(3)) : ""));
        await page.CloseAsync();
    }
    await ctx.CloseAsync();
}

await File.WriteAllTextAsync(Path.Combine(outDir, "audit.json"), JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine(problems == 0 ? $"audit: {results.Count} loads clean" : $"audit: {problems} of {results.Count} loads have problems");
return problems == 0 ? 0 : 1;
