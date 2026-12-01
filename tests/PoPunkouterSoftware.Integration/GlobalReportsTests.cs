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

    private async Task Reports_RejectAnonymousRequests(string name)
    {
        using var client = app.CreateClient(new() { AllowAutoRedirect = false });

        var response = await client.GetAsync($"/api/global/reports/{name}");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private async Task Reports_AreServedSandboxedAndFramableOnlyByThisSite(string name, string heading)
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

    private async Task OnlyTheNamedReportsAreServed(string name)
    {
        using var client = SignedIn();

        var response = await client.GetAsync($"/api/global/reports/{name}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private async Task RunReports_ListTheCommittedReportsWithTheirUniteVerdict()
    {
        using var client = SignedIn();

        var index = await client.GetFromJsonAsync("/api/global/run-reports", GlobalJsonContext.Default.GlobalRunReportsDto);

        index.Should().NotBeNull();
        index!.Reports.Should().NotBeEmpty();
        index.Reports.Should().OnlyContain(r => r.Slug != null && r.Verdict != null && r.Conditions == 10);
    }

    private async Task RunReports_AreServedSandboxedLikeTheRlReports()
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

    private async Task OnlyRunReportsListedInTheIndexAreServed(string slug)
    {
        using var client = SignedIn();

        var response = await client.GetAsync($"/api/global/run-reports/{slug}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private async Task RunReports_RejectAnonymousRequests()
    {
        using var client = app.CreateClient(new() { AllowAutoRedirect = false });

        var response = await client.GetAsync("/api/global/run-reports/poboxunreal-stand-r1-gpu10b-dev");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private async Task OtherResponsesKeepTheSiteWideFramingBan()
    {
        using var client = SignedIn();

        var response = await client.GetAsync("/api/global/summary");

        response.Headers.GetValues("X-Frame-Options").Should().ContainSingle().Which.Should().Be("DENY");
        string.Join(" ", response.Headers.GetValues("Content-Security-Policy")).Should().Contain("frame-ancestors 'none'");
    }

    [Fact]
    public async Task GlobalReportsTests_Group01()
    {
        await Step.RunAsync("Reports_RejectAnonymousRequests", () => Reports_RejectAnonymousRequests("rl-overview"));
        await Step.RunAsync("Reports_RejectAnonymousRequests", () => Reports_RejectAnonymousRequests("rl-progress"));
        await Step.RunAsync("Reports_AreServedSandboxedAndFramableOnlyByThisSite", () => Reports_AreServedSandboxedAndFramableOnlyByThisSite("rl-overview", "What Should I Train Next?"));
        await Step.RunAsync("Reports_AreServedSandboxedAndFramableOnlyByThisSite", () => Reports_AreServedSandboxedAndFramableOnlyByThisSite("rl-progress", "RL Agent Progress Over Time"));
        await Step.RunAsync("OnlyTheNamedReportsAreServed", () => OnlyTheNamedReportsAreServed("fleet"));
        await Step.RunAsync("OnlyTheNamedReportsAreServed", () => OnlyTheNamedReportsAreServed("..%2Ffleet"));
        await Step.RunAsync("OnlyTheNamedReportsAreServed", () => OnlyTheNamedReportsAreServed("rl-overview.html"));
        await Step.RunAsync("OnlyTheNamedReportsAreServed", () => OnlyTheNamedReportsAreServed("RL-OVERVIEW"));
    }

    [Fact]
    public async Task GlobalReportsTests_Group02()
    {
        await Step.RunAsync("RunReports_ListTheCommittedReportsWithTheirUniteVerdict", () => RunReports_ListTheCommittedReportsWithTheirUniteVerdict());
        await Step.RunAsync("RunReports_AreServedSandboxedLikeTheRlReports", () => RunReports_AreServedSandboxedLikeTheRlReports());
        await Step.RunAsync("OnlyRunReportsListedInTheIndexAreServed", () => OnlyRunReportsListedInTheIndexAreServed("not-in-the-index"));
        await Step.RunAsync("OnlyRunReportsListedInTheIndexAreServed", () => OnlyRunReportsListedInTheIndexAreServed("..%2Findex"));
        await Step.RunAsync("OnlyRunReportsListedInTheIndexAreServed", () => OnlyRunReportsListedInTheIndexAreServed("index.json"));
        await Step.RunAsync("OnlyRunReportsListedInTheIndexAreServed", () => OnlyRunReportsListedInTheIndexAreServed("POBOXUNREAL-STAND-R1-GPU10B-DEV"));
    }

    [Fact]
    public async Task GlobalReportsTests_Group03()
    {
        await Step.RunAsync("RunReports_RejectAnonymousRequests", () => RunReports_RejectAnonymousRequests());
        await Step.RunAsync("OtherResponsesKeepTheSiteWideFramingBan", () => OtherResponsesKeepTheSiteWideFramingBan());
    }

}
