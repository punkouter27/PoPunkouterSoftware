using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PoPunkouterSoftware.Integration;

[Collection("WebApp")]
public class HealthEndpointTests
{
    private readonly HttpClient _client;

    public HealthEndpointTests(TestWebApp factory) => _client = factory.CreateClient();

    /// <summary>
    /// The whole /health contract in one request. This replaced eight Facts that each
    /// fetched the same document and looked at a different field of it — same coverage,
    /// eight fewer round trips through WebApplicationFactory, and a failure now names the
    /// contract rather than one property of it.
    /// </summary>
    private async Task GetHealth_Returns200_WithTheFullDeepProbeContract()
    {
        var response = await _client.GetAsync("/health");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        root.TryGetProperty("status", out _).Should().BeTrue();
        root.TryGetProperty("timestamp", out _).Should().BeTrue();
        root.TryGetProperty("checks", out _).Should().BeTrue();
        root.TryGetProperty("environment", out _).Should().BeTrue();
        root.GetProperty("application").GetString().Should().Be("PoPunkouterSoftware");
        root.GetProperty("config").GetProperty("ASPNETCORE_ENVIRONMENT")
            .GetString().Should().NotBeNullOrWhiteSpace();
    }

    /// <summary>Static liveness — deliberately separate from the deep probe above.</summary>
    private async Task GetLiveness_Returns200()
    {
        var response = await _client.GetAsync("/health/live");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task HealthEndpointTests_Group01()
    {
        await Step.RunAsync("GetHealth_Returns200_WithTheFullDeepProbeContract", () => GetHealth_Returns200_WithTheFullDeepProbeContract());
        await Step.RunAsync("GetLiveness_Returns200", () => GetLiveness_Returns200());
    }

}

[Collection("WebApp")]
public class ConfigEndpointTests
{
    private readonly HttpClient _client;

    public ConfigEndpointTests(TestWebApp factory) => _client = factory.CreateClient();

    /// <summary>
    /// The contract is exactly the three fields the WASM client's ConfigResponse binds.
    /// Anything else is payload nobody reads — this pins the response closed so it cannot
    /// silently regrow the discarded fields (isProduction, AI flags, model catalogue).
    /// Folded in from GetConfig_Returns200_WithAnAbsoluteApiBase to pay for the rate-limit
    /// test: same document, one more assertion.
    /// </summary>
    [Fact]
    public async Task GetConfig_ReturnsExactlyTheThreeFieldsTheClientBinds()
    {
        var response = await _client.GetAsync("/api/config");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        doc.RootElement.GetProperty("apiBase").GetString()
            .Should().StartWith("http").And.EndWith("/api");

        doc.RootElement.EnumerateObject().Select(p => p.Name)
            .Should().BeEquivalentTo("apiBase", "isMockMode", "managementActionsEnabled");

        // Folded in from the deleted GetConfig_TestEnvironment_ReportsMockMode: the exact
        // key set above already proves the auth-era fields (guestLoginEnabled,
        // microsoftOAuthEnabled) cannot regrow, so only the value claim was left to keep.
        doc.RootElement.GetProperty("isMockMode").GetBoolean().Should().BeTrue(
            because: "the hermetic fixture runs under the Testing environment");
    }
}

[Collection("WebApp")]
public class DiagReportEndpointTests
{
    private readonly HttpClient _client;

    public DiagReportEndpointTests(TestWebApp factory) => _client = factory.CreateSignedInClient();

    /// <summary>
    /// The report endpoint is anonymous — the Advanced diagnostics panel is a WASM client
    /// with no credential — and it returns the whole inventory, resource ids included. Those
    /// ids carry the subscription GUID a few hundred times over. docs/architecture.md records that exact
    /// payload leaking once already from a served static file; moving it behind a route did
    /// not change who can read it, so the GUID is masked on the way out.
    /// </summary>
    [Fact]
    public async Task GetDiagReport_Returns200Or404_AndNeverCarriesTheSubscriptionId()
    {
        var response = await _client.GetAsync("/api/diag/report");
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NotFound);
        if (response.StatusCode != HttpStatusCode.OK)
            return;

        var body = await response.Content.ReadAsStringAsync();

        body.Should().NotContain(TestWebApp.SeedSubscriptionId,
            because: "the subscription id must not reach an anonymous caller");
        // Asserted on the shape rather than on the seed's own GUID so this holds against any
        // report the endpoint might serve: not one /subscriptions/ segment anywhere in the
        // payload may be followed by a GUID.
        Regex.Matches(body, @"/subscriptions/(?<id>[^/""]+)", RegexOptions.IgnoreCase)
            .Select(m => m.Groups["id"].Value)
            .Should().OnlyContain(id => id == "****",
                because: "every resource id must have its subscription segment masked");
        // The rest of the id survives: the panel renders resource group and name, and those
        // are already public in the hostnames the portfolio links to.
        body.Should().Contain("/subscriptions/****/resourceGroups/");
    }
}

[Collection("WebApp")]
public class OpsSummaryEndpointTests
{
    private readonly HttpClient _client;

    public OpsSummaryEndpointTests(TestWebApp factory) => _client = factory.CreateSignedInClient();

    [Fact]
    public async Task GetSummary_ReturnsCompactStatusContract()
    {
        var response = await _client.GetAsync("/api/diag/summary");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.TryGetProperty("healthPercent", out _).Should().BeTrue();
        doc.RootElement.TryGetProperty("attentionItems", out _).Should().BeTrue();
        doc.RootElement.TryGetProperty("responseTimes", out _).Should().BeTrue();
        doc.RootElement.TryGetProperty("webServices", out _).Should().BeFalse(
            because: "the first-paint summary must not return the full report graph");
    }
}

[Collection("WebApp")]
public class PortfolioEndpointTests
{
    private readonly HttpClient _client;

    public PortfolioEndpointTests(TestWebApp factory) => _client = factory.CreateClient();

    private async Task GetPortfolio_ReturnsStableDecoratedCatalog()
    {
        var response = await _client.GetAsync("/api/portfolio");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var apps = doc.RootElement.GetProperty("apps");
        apps.ValueKind.Should().Be(JsonValueKind.Array);
        apps.GetArrayLength().Should().BeGreaterThan(0);
        foreach (var app in apps.EnumerateArray())
        {
            app.TryGetProperty("id", out _).Should().BeTrue();
            app.TryGetProperty("description", out var description).Should().BeTrue();
            description.GetString().Should().NotBeNullOrWhiteSpace();
            app.TryGetProperty("status", out _).Should().BeTrue();
            // The home page matrix's row: always an object, so the client never null-checks it.
            app.GetProperty("stack").ValueKind.Should().Be(JsonValueKind.Object);
        }
        // The catalog's stack block reaches the wire as short labels plus the long wording in
        // details — the real-time column included.
        apps.EnumerateArray().Select(a => a.GetProperty("stack").ToString())
            .Should().Contain(s => s.Contains("\"frontend\":\"Blazor WASM\"") && s.Contains("\"realtime\":\"SignalR")
                && s.Contains("\"details\":{\"frontend\":\""));
        // Catalog repos become source links (no scan has said any is private in the seed).
        apps.EnumerateArray()
            .Select(a => a.TryGetProperty("sourceUrl", out var u) ? u.GetString() : null)
            .Should().Contain(u => u != null && u.StartsWith("https://github.com/"));
        // The AI column's list: each service names its cloud and what it is for.
        apps.EnumerateArray().Select(a => a.GetProperty("stack").ToString())
            .Should().Contain(s => s.Contains("\"aiServices\":[{\"cloud\":\"Azure\",\"name\":") && s.Contains("\"use\":"));

        // Every card has a README badge at /badge/<id>.svg, built from the same list — so the
        // badge can never describe an app the catalogue does not show. Unknown ids are 404s.
        var first = apps[0];
        var badge = await _client.GetAsync($"/api/portfolio/badge/{first.GetProperty("id").GetString()}.svg");
        badge.StatusCode.Should().Be(HttpStatusCode.OK);
        badge.Content.Headers.ContentType?.MediaType.Should().Be("image/svg+xml");
        badge.Headers.CacheControl?.MaxAge.Should().Be(TimeSpan.FromMinutes(5));
        var svg = await badge.Content.ReadAsStringAsync();
        svg.Should().StartWith("<svg").And.Contain(first.GetProperty("name").GetString()!);
        (await _client.GetAsync("/api/portfolio/badge/no-such-app.svg")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// The site must not showcase itself. Removing its apps.json entry is not sufficient —
    /// the response merges the catalog with EVERY service the Azure scan discovered, and this
    /// site is a real App Service in the same subscription, so it returns via the inventory
    /// path. Asserted on both the Azure resource name and the friendly name.
    /// </summary>
    private async Task GetPortfolio_NeverIncludesThisSiteItself()
    {
        var response = await _client.GetAsync("/api/portfolio");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var names = doc.RootElement.GetProperty("apps").EnumerateArray()
            .Select(a => a.GetProperty("name").GetString() ?? "")
            .ToList();

        names.Should().NotContain(n => n.Replace("-", "").Equals("PoPunkouterSoftware", StringComparison.OrdinalIgnoreCase));
        names.Should().NotContain(n => n.Contains("app-popunkoutersoftware2", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Two scanned sites with one friendly name (the seed has two "SeedHealthy" sites) must give
    /// ONE card, not a 400: on 2026-11-21 a second PoMiniGames App Service made the whole home
    /// page render only "The app list could not be loaded". The running site wins.
    /// </summary>
    private async Task GetPortfolio_TwoSitesWithOneFriendlyName_GiveOneCard()
    {
        var response = await _client.GetAsync("/api/portfolio");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var seedHealthy = doc.RootElement.GetProperty("apps").EnumerateArray()
            .Where(a => a.GetProperty("name").GetString() == "SeedHealthy")
            .ToList();
        seedHealthy.Should().ContainSingle();
        seedHealthy[0].GetProperty("url").GetString().Should().Be("https://app-seed-healthy.example.net");
    }

    private async Task GetPortfolio_EnvelopeCarriesFreshness_SoTheUiCanBeHonestAboutLive()
    {
        var response = await _client.GetAsync("/api/portfolio");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.TryGetProperty("stale", out var stale).Should().BeTrue();
        stale.ValueKind.Should().BeOneOf(JsonValueKind.True, JsonValueKind.False);
        doc.RootElement.TryGetProperty("refreshInProgress", out var refreshing).Should().BeTrue();
        refreshing.ValueKind.Should().BeOneOf(JsonValueKind.True, JsonValueKind.False);
    }

    private async Task GetPortfolio_CardUrlsComeFromTheCuratedCatalog_NeverBlank()
    {
        // The catalog URL wins over scanned inventory so a card can never point a
        // visitor at a decommissioned host from a weeks-old report.
        var response = await _client.GetAsync("/api/portfolio");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        foreach (var app in doc.RootElement.GetProperty("apps").EnumerateArray())
        {
            var url = app.GetProperty("url").GetString();
            url.Should().NotBeNullOrWhiteSpace();
            Uri.TryCreate(url, UriKind.Absolute, out _).Should().BeTrue(
                because: $"'{app.GetProperty("name").GetString()}' must have an absolute URL");
        }
    }

    [Fact]
    public async Task PortfolioEndpointTests_Group01()
    {
        await Step.RunAsync("GetPortfolio_ReturnsStableDecoratedCatalog", () => GetPortfolio_ReturnsStableDecoratedCatalog());
        await Step.RunAsync("GetPortfolio_NeverIncludesThisSiteItself", () => GetPortfolio_NeverIncludesThisSiteItself());
        await Step.RunAsync("GetPortfolio_TwoSitesWithOneFriendlyName_GiveOneCard", () => GetPortfolio_TwoSitesWithOneFriendlyName_GiveOneCard());
        await Step.RunAsync("GetPortfolio_EnvelopeCarriesFreshness_SoTheUiCanBeHonestAboutLive", () => GetPortfolio_EnvelopeCarriesFreshness_SoTheUiCanBeHonestAboutLive());
        await Step.RunAsync("GetPortfolio_CardUrlsComeFromTheCuratedCatalog_NeverBlank", () => GetPortfolio_CardUrlsComeFromTheCuratedCatalog_NeverBlank());
    }

}



[Collection("WebApp")]
public class VisitEndpointTests
{
    private readonly HttpClient _client;

    public VisitEndpointTests(TestWebApp factory) => _client = factory.CreateClient();

    /// <summary>
    /// POST /api/visit records only a well-formed browser id (js/visit.js shape) with optional
    /// three-letter initials; anything else is rejected with 400 and never logged.
    /// </summary>
    private async Task PostVisit_AcceptsOnlyWellFormedInput(string? visitorId, string? initials, HttpStatusCode expected)
    {
        var response = await _client.PostAsJsonAsync("/api/visit", new { visitorId, initials });

        response.StatusCode.Should().Be(expected);
    }

    private async Task PostVisit_AcceptsForwardedIpAndBotUserAgentWithoutError()
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/visit")
        {
            Content = JsonContent.Create(new { visitorId = "0123456789abcdef", initials = (string?)null }),
        };
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (compatible; Googlebot/2.1)");
        req.Headers.TryAddWithoutValidation("X-Forwarded-For", "73.12.34.56:54321");

        var response = await _client.SendAsync(req);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task VisitEndpointTests_Group01()
    {
        await Step.RunAsync("PostVisit_AcceptsOnlyWellFormedInput", () => PostVisit_AcceptsOnlyWellFormedInput("0123456789abcdef", null, HttpStatusCode.NoContent));
        await Step.RunAsync("PostVisit_AcceptsOnlyWellFormedInput", () => PostVisit_AcceptsOnlyWellFormedInput("0123456789abcdef0123456789abcdef", " mjp ", HttpStatusCode.NoContent));
        await Step.RunAsync("PostVisit_AcceptsOnlyWellFormedInput", () => PostVisit_AcceptsOnlyWellFormedInput("0123456789ABCDEF", null, HttpStatusCode.BadRequest));
        await Step.RunAsync("PostVisit_AcceptsOnlyWellFormedInput", () => PostVisit_AcceptsOnlyWellFormedInput("short", null, HttpStatusCode.BadRequest));
        await Step.RunAsync("PostVisit_AcceptsOnlyWellFormedInput", () => PostVisit_AcceptsOnlyWellFormedInput(null, null, HttpStatusCode.BadRequest));
        await Step.RunAsync("PostVisit_AcceptsOnlyWellFormedInput", () => PostVisit_AcceptsOnlyWellFormedInput("0123456789abcdef", "M1", HttpStatusCode.BadRequest));
        await Step.RunAsync("PostVisit_AcceptsForwardedIpAndBotUserAgentWithoutError", () => PostVisit_AcceptsForwardedIpAndBotUserAgentWithoutError());
    }

}
