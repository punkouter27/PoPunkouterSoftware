using System.Net;

namespace PoPunkouterSoftware.Integration;

/// <summary>
/// <c>/api/global/showroom/{name}</c>: the showroom's small WebP pictures, signed-in only, by
/// content-hashed name, cached as immutable.
/// </summary>
public class GlobalShowroomEndpointsTests(TestWebApp app) : IClassFixture<TestWebApp>
{
    private HttpClient SignedIn()
    {
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Fake-User", "showroom-tests");
        return client;
    }

    /// <summary>One committed picture name, read from the source snapshot.</summary>
    private static string? AnyPicture()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PoPunkouterSoftware.slnx")))
            dir = dir.Parent;
        var folder = Path.Combine(dir?.FullName ?? "", "src", "PoPunkouterSoftware.Api", "App_Data", "global", "showroom");
        return Directory.Exists(folder) ? Directory.GetFiles(folder, "*.webp").Select(Path.GetFileName).FirstOrDefault() : null;
    }

    private async Task Picture_RejectsAnonymousRequests()
    {
        using var client = app.CreateClient(new() { AllowAutoRedirect = false });

        var response = await client.GetAsync($"/api/global/showroom/{AnyPicture() ?? "0123456789abcdef-t.webp"}");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private async Task Picture_IsServedAsImmutableWebp()
    {
        var name = AnyPicture();
        if (name is null)
            return;
        using var client = SignedIn();

        var response = await client.GetAsync($"/api/global/showroom/{name}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("image/webp");
        response.Headers.CacheControl!.ToString().Should().Contain("immutable").And.Contain("max-age=31536000");
    }

    private async Task Picture_UnknownOrMalformedNames_AreNotFound(string name)
    {
        using var client = SignedIn();

        var response = await client.GetAsync($"/api/global/showroom/{name}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GlobalShowroomEndpointsTests_Group01()
    {
        await Step.RunAsync("Picture_RejectsAnonymousRequests", () => Picture_RejectsAnonymousRequests());
        await Step.RunAsync("Picture_IsServedAsImmutableWebp", () => Picture_IsServedAsImmutableWebp());
    }

    [Fact]
    public async Task GlobalShowroomEndpointsTests_Group02()
    {
        await Step.RunAsync("Picture_UnknownOrMalformedNames_AreNotFound", () => Picture_UnknownOrMalformedNames_AreNotFound("..%2Ffleet.json"));
        await Step.RunAsync("Picture_UnknownOrMalformedNames_AreNotFound", () => Picture_UnknownOrMalformedNames_AreNotFound("fleet.json"));
        await Step.RunAsync("Picture_UnknownOrMalformedNames_AreNotFound", () => Picture_UnknownOrMalformedNames_AreNotFound("0123456789abcdef-x.webp"));
        await Step.RunAsync("Picture_UnknownOrMalformedNames_AreNotFound", () => Picture_UnknownOrMalformedNames_AreNotFound("ffffffffffffffff-t.webp"));
    }

}
