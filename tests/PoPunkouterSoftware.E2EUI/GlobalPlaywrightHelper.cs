using System.Text.Json;
using Microsoft.Playwright;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>
/// Shared Playwright setup for the signed-in <c>/global</c> UI tests: injects the fake-auth header
/// on same-origin requests and stubs the loopback PC helper (<c>127.0.0.1:5050</c>).
/// </summary>
internal static class GlobalPlaywrightHelper
{
    internal const string DefaultWorkspace = @"C:\work\_CODEMATT";
    private static readonly Dictionary<string, string> CorsHeaders = new() { ["Access-Control-Allow-Origin"] = "*" };

    internal static async Task RouteFakeUserAsync(IPage page, string baseUrl, string user = "browser-test")
    {
        await page.RouteAsync($"{baseUrl}/**", route => route.ContinueAsync(new()
        {
            Headers = new Dictionary<string, string>(route.Request.Headers) { ["X-Fake-User"] = user },
        }));
    }

    internal static async Task RouteFakeUserAsync(IBrowserContext context, string baseUrl, string user = "browser-test")
    {
        await context.RouteAsync($"{baseUrl}/**", route => route.ContinueAsync(new()
        {
            Headers = new Dictionary<string, string>(route.Request.Headers) { ["X-Fake-User"] = user },
        }));
    }

    /// <summary>
    /// Answers <c>/api/global/host</c> as a developer PC does. Export to repos needs the UNITE trainer next to the app,
    /// which a temp publish never has, so without this the stepper locks Step 6 as localhost-only. The rest of the
    /// answer is the app's own.
    /// </summary>
    internal static async Task StubExportAvailableAsync(IPage page, string baseUrl, string user = "browser-test")
    {
        await page.RouteAsync($"{baseUrl}/api/global/host", async route =>
        {
            var response = await route.FetchAsync(new()
            {
                Headers = new Dictionary<string, string>(route.Request.Headers) { ["X-Fake-User"] = user },
            });
            var host = System.Text.Json.Nodes.JsonNode.Parse(await response.TextAsync())!.AsObject();
            host["canExportToRepos"] = true;
            await route.FulfillAsync(new() { Response = response, Body = host.ToJsonString() });
        });
    }

    internal static async Task StubLocalHelperAsync(
        IPage page,
        string helperToken,
        bool connected,
        List<JsonElement> recordedActions,
        List<string?>? recordedTokens = null,
        bool offlineWhenDisconnected = false,
        bool preserveExistingToken = false,
        string workspace = DefaultWorkspace)
    {
        if (connected)
        {
            var script = preserveExistingToken
                ? $"if (!localStorage.getItem('po.localHelper.token')) localStorage.setItem('po.localHelper.token', '{helperToken}')"
                : $"localStorage.setItem('po.localHelper.token', '{helperToken}')";
            // Top frame only: init scripts also run in the sandboxed report iframes (no allow-same-origin),
            // where touching localStorage throws a SecurityError the error guard would report.
            await page.AddInitScriptAsync($"if (window === window.top) {{ {script} }}");
        }

        await page.RouteAsync("http://127.0.0.1:5050/**", route =>
            HandleHelperRouteAsync(route, helperToken, connected, offlineWhenDisconnected, workspace, recordedActions, recordedTokens));
    }

    internal static async Task StubLocalHelperAsync(
        IBrowserContext context,
        string helperToken,
        bool connected,
        List<JsonElement> recordedActions,
        List<string?>? recordedTokens = null,
        bool offlineWhenDisconnected = false,
        string workspace = DefaultWorkspace)
    {
        if (connected)
            await context.AddInitScriptAsync($"if (window === window.top) {{ localStorage.setItem('po.localHelper.token', '{helperToken}') }}");

        await context.RouteAsync("http://127.0.0.1:5050/**", route =>
            HandleHelperRouteAsync(route, helperToken, connected, offlineWhenDisconnected, workspace, recordedActions, recordedTokens));
    }

    private static async Task HandleHelperRouteAsync(
        IRoute route,
        string helperToken,
        bool connected,
        bool offlineWhenDisconnected,
        string workspace,
        List<JsonElement> recordedActions,
        List<string?>? recordedTokens)
    {
        if (offlineWhenDisconnected && !connected)
        {
            await route.FulfillAsync(new()
            {
                Status = 200,
                Headers = CorsHeaders,
                ContentType = "application/json",
                Body = """{"ok": false}""",
            });
            return;
        }

        var token = await route.Request.HeaderValueAsync("x-po-helper-token");
        var authorized = offlineWhenDisconnected ? connected : token == helperToken;

        if (route.Request.Method == "GET")
        {
            var body = authorized
                ? JsonSerializer.Serialize(new { ok = true, authorized = true, output = workspace })
                : """{"ok": true, "authorized": false}""";
            await route.FulfillAsync(new()
            {
                Status = 200,
                Headers = CorsHeaders,
                ContentType = "application/json",
                Body = body,
            });
            return;
        }

        recordedTokens?.Add(token);
        recordedActions.Add(JsonDocument.Parse(route.Request.PostData ?? "{}").RootElement.Clone());
        await route.FulfillAsync(new()
        {
            Status = authorized ? 200 : 401,
            Headers = CorsHeaders,
            ContentType = "application/json",
            Body = """{"ok": true, "authorized": true, "output": "helper reply: done"}""",
        });
    }
}
