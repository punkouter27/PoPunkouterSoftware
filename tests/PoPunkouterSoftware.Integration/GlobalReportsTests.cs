using System.Net;
using System.Net.Http.Json;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Integration;

/// <summary>
/// <c>/api/global/reports/{name}</c>: GLOBAL's RL reports, served signed-in only, by allow-listed
/// name, with their own locked-down CSP (they carry inline script and are framed by /global/rl).
/// </summary>
public class GlobalReportsTests(TestWebApp app) : IClassFixture<TestWebApp>
{
    private HttpClient SignedIn()
    {
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Fake-User", "report-tests");
        return client;
    }

    [Theory]
    [InlineData("rl-overview")]
    [InlineData("rl-progress")]
    public async Task Reports_RejectAnonymousRequests(string name)
    {
        using var client = app.CreateClient(new() { AllowAutoRedirect = false });

        var response = await client.GetAsync($"/api/global/reports/{name}");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("rl-overview", "What Should I Train Next?")]
    [InlineData("rl-progress", "RL Agent Progress Over Time")]
    public async Task Reports_AreServedSandboxedAndFramableOnlyByThisSite(string name, string heading)
    {
        using var client = SignedIn();

        var response = await client.GetAsync($"/api/global/reports/{name}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        var csp = string.Join(" ", response.Headers.GetValues("Content-Security-Policy"));
        csp.Should().StartWith("default-src 'none'");
        csp.Should().Contain("sandbox allow-scripts").And.Contain("frame-ancestors 'self'")
            .And.NotContain("allow-same-origin").And.NotContain("connect-src");
        response.Headers.GetValues("X-Frame-Options").Should().ContainSingle().Which.Should().Be("SAMEORIGIN");
        response.Headers.CacheControl!.Private.Should().BeTrue();
        response.Headers.CacheControl.MaxAge.Should().Be(TimeSpan.FromMinutes(5), "the reports change only with the snapshot");

        var html = await response.Content.ReadAsStringAsync();
        html.Should().Contain(heading);
        html.Should().Contain("@media (prefers-color-scheme: dark)", "the report follows the site: light by default, dark on request");
        html.Should().NotContain("<nav class=\"top-nav\"", "the site's tabs already lead between the reports");
        html.Should().NotContain("GLOBAL/", "the old folder names are gone");
        html.Should().NotContain("src=\"../", "local file paths are rewritten to GitHub");
        html.Should().NotContain("href=\"../", "local file paths are rewritten to GitHub or the site");
    }

    [Theory]
    [InlineData("fleet")]
    [InlineData("..%2Ffleet")]
    [InlineData("rl-overview.html")]
    [InlineData("RL-OVERVIEW")]
    public async Task OnlyTheNamedReportsAreServed(string name)
    {
        using var client = SignedIn();

        var response = await client.GetAsync($"/api/global/reports/{name}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task RunReports_ListTheCommittedReportsWithTheirUniteVerdict()
    {
        using var client = SignedIn();

        var index = await client.GetFromJsonAsync("/api/global/run-reports", GlobalJsonContext.Default.GlobalRunReportsDto);

        index.Should().NotBeNull();
        index!.Reports.Should().NotBeEmpty();
        index.Reports.Should().OnlyContain(r => r.Slug != null && r.Verdict != null && r.Conditions == 10);
    }

    [Fact]
    public async Task RunReports_AreServedSandboxedLikeTheRlReports()
    {
        using var client = SignedIn();
        var index = await client.GetFromJsonAsync("/api/global/run-reports", GlobalJsonContext.Default.GlobalRunReportsDto);
        var slug = index!.Reports[0].Slug;

        var response = await client.GetAsync($"/api/global/run-reports/{slug}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        var csp = string.Join(" ", response.Headers.GetValues("Content-Security-Policy"));
        csp.Should().StartWith("default-src 'none'").And.Contain("frame-ancestors 'self'").And.NotContain("allow-same-origin");
        response.Headers.GetValues("X-Frame-Options").Should().ContainSingle().Which.Should().Be("SAMEORIGIN");
        response.Headers.CacheControl!.MaxAge.Should().Be(TimeSpan.FromMinutes(5));
        (await response.Content.ReadAsStringAsync()).Should().Contain("What UNITE means").And.Contain("The six UNITE checks");
    }

    [Theory]
    [InlineData("not-in-the-index")]
    [InlineData("..%2Findex")]
    [InlineData("index.json")]
    [InlineData("POBOXUNREAL-STAND-R1-GPU10B-DEV")]
    public async Task OnlyRunReportsListedInTheIndexAreServed(string slug)
    {
        using var client = SignedIn();

        var response = await client.GetAsync($"/api/global/run-reports/{slug}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task RunReports_RejectAnonymousRequests()
    {
        using var client = app.CreateClient(new() { AllowAutoRedirect = false });

        var response = await client.GetAsync("/api/global/run-reports/poboxunreal-stand-r1-gpu10b-dev");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task OtherResponsesKeepTheSiteWideFramingBan()
    {
        using var client = SignedIn();

        var response = await client.GetAsync("/api/global/summary");

        response.Headers.GetValues("X-Frame-Options").Should().ContainSingle().Which.Should().Be("DENY");
        string.Join(" ", response.Headers.GetValues("Content-Security-Policy")).Should().Contain("frame-ancestors 'none'");
    }
}
