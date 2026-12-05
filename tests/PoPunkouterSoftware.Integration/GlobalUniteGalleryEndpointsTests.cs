using System.Net;
using System.Net.Http.Json;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Integration;

/// <summary>
/// <c>/api/global/unite/*</c>: the UNITE gallery and live player. Owner sign-in only, allow-listed paths only,
/// and the physics worker is the one script with a looser CSP.
/// </summary>
public class GlobalUniteGalleryEndpointsTests(TestWebApp app) : IClassFixture<TestWebApp>
{
    private HttpClient SignedIn()
    {
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Fake-User", "unite-gallery-tests");
        return client;
    }

    private async Task EveryRoute_RejectsAnonymousRequests(string url)
    {
        using var client = app.CreateClient(new() { AllowAutoRedirect = false });

        var response = await client.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private async Task Gallery_ListsTheCreatures()
    {
        using var client = SignedIn();

        var gallery = await client.GetFromJsonAsync("/api/global/unite/gallery", GlobalJsonContext.Default.GlobalUniteGalleryDto);

        gallery.Should().NotBeNull();
        gallery!.Creatures.Should().Contain(c => c.Id == "unitree_r1_a5");
        gallery.Creatures.Should().OnlyContain(c => c.Runtime != null && c.Files.Contains("scene.xml"));
    }

    private async Task GalleryFiles_AreServedWithTheirType()
    {
        using var client = SignedIn();

        var gif = await client.GetAsync("/api/global/unite/gallery/unitree_r1_a5.gif");
        var runtime = await client.GetAsync("/api/global/unite/gallery/runtime/unitree_r1_a5.gen.js");

        gif.StatusCode.Should().Be(HttpStatusCode.OK);
        gif.Content.Headers.ContentType!.MediaType.Should().Be("image/gif");
        runtime.StatusCode.Should().Be(HttpStatusCode.OK);
        runtime.Content.Headers.ContentType!.MediaType.Should().Be("text/javascript");
        (await runtime.Content.ReadAsStringAsync()).Should().Contain("export function buildObs");
    }

    private async Task CreatureFiles_AreServedFromTheUniteFolder()
    {
        using var client = SignedIn();

        var scene = await client.GetAsync("/api/global/unite/creatures/unitree_r1_a5/scene.xml");
        var contract = await client.GetAsync("/api/global/unite/creatures/unitree_r1_a5/contract.json");

        scene.StatusCode.Should().Be(HttpStatusCode.OK);
        (await scene.Content.ReadAsStringAsync()).Should().Contain("<include file=\"creature.xml\"/>");
        contract.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task CreatureSkin_IsServedAsGltfBinary()
    {
        using var client = SignedIn();

        var skin = await client.GetAsync("/api/global/unite/creatures/unitree_r1_a5/skin.glb");

        skin.StatusCode.Should().Be(HttpStatusCode.OK);
        skin.Content.Headers.ContentType!.MediaType.Should().Be("model/gltf-binary");
        (await skin.Content.ReadAsByteArrayAsync())[..4].Should().Equal("glTF"u8.ToArray());
    }

    private async Task UnlistedOrMalformedPaths_AreNotFound(string url)
    {
        using var client = SignedIn();

        var response = await client.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private async Task OnlyThePhysicsWorker_GetsTheLooserScriptPolicy()
    {
        using var client = app.CreateClient(new() { AllowAutoRedirect = false });

        var worker = await client.GetAsync("/js/unite/unite-worker.js");
        var page = await client.GetAsync("/js/unite/unite-live.js");

        worker.Headers.GetValues("Content-Security-Policy").Single()
            .Should().Contain("'unsafe-eval'").And.StartWith("default-src 'none'");
        page.Headers.GetValues("Content-Security-Policy").Single()
            .Should().NotContain("'unsafe-eval'").And.Contain("script-src 'self' 'wasm-unsafe-eval'");
    }

    [Fact]
    public async Task GlobalUniteGalleryEndpointsTests_Group01()
    {
        await Step.RunAsync("EveryRoute_RejectsAnonymousRequests", () => EveryRoute_RejectsAnonymousRequests("/api/global/unite/gallery"));
        await Step.RunAsync("EveryRoute_RejectsAnonymousRequests", () => EveryRoute_RejectsAnonymousRequests("/api/global/unite/gallery/unitree_r1_a5.gif"));
        await Step.RunAsync("EveryRoute_RejectsAnonymousRequests", () => EveryRoute_RejectsAnonymousRequests("/api/global/unite/creatures/unitree_r1_a5/scene.xml"));
        await Step.RunAsync("EveryRoute_RejectsAnonymousRequests", () => EveryRoute_RejectsAnonymousRequests("/api/global/unite/brains/0000000000000000000000000000000000000000000000000000000000000000/onnx"));
        await Step.RunAsync("Gallery_ListsTheCreatures", () => Gallery_ListsTheCreatures());
    }

    [Fact]
    public async Task GlobalUniteGalleryEndpointsTests_Group02()
    {
        await Step.RunAsync("GalleryFiles_AreServedWithTheirType", () => GalleryFiles_AreServedWithTheirType());
    }

    [Fact]
    public async Task GlobalUniteGalleryEndpointsTests_Group03()
    {
        await Step.RunAsync("CreatureFiles_AreServedFromTheUniteFolder", () => CreatureFiles_AreServedFromTheUniteFolder());
        await Step.RunAsync("CreatureSkin_IsServedAsGltfBinary", () => CreatureSkin_IsServedAsGltfBinary());
        await Step.RunAsync("UnlistedOrMalformedPaths_AreNotFound", () => UnlistedOrMalformedPaths_AreNotFound("/api/global/unite/creatures/unitree_r1_a5/other.glb"));
        await Step.RunAsync("UnlistedOrMalformedPaths_AreNotFound", () => UnlistedOrMalformedPaths_AreNotFound("/api/global/unite/creatures/unitree_r1_a5/import/source.xml"));
        await Step.RunAsync("UnlistedOrMalformedPaths_AreNotFound", () => UnlistedOrMalformedPaths_AreNotFound("/api/global/unite/gallery/..%2Funite.json"));
        await Step.RunAsync("UnlistedOrMalformedPaths_AreNotFound", () => UnlistedOrMalformedPaths_AreNotFound("/api/global/unite/gallery/gallery.json"));
        await Step.RunAsync("UnlistedOrMalformedPaths_AreNotFound", () => UnlistedOrMalformedPaths_AreNotFound("/api/global/unite/gallery/unitree_r1_a5/notahash.gif"));
        await Step.RunAsync("UnlistedOrMalformedPaths_AreNotFound", () => UnlistedOrMalformedPaths_AreNotFound("/api/global/unite/creatures/unitree_r1_a5/role_map.json"));
        await Step.RunAsync("UnlistedOrMalformedPaths_AreNotFound", () => UnlistedOrMalformedPaths_AreNotFound("/api/global/unite/creatures/unitree_r1_a5/golden_role_obs.npz"));
        await Step.RunAsync("UnlistedOrMalformedPaths_AreNotFound", () => UnlistedOrMalformedPaths_AreNotFound("/api/global/unite/creatures/..%2Funitree_r1_a5/scene.xml"));
        await Step.RunAsync("UnlistedOrMalformedPaths_AreNotFound", () => UnlistedOrMalformedPaths_AreNotFound("/api/global/unite/creatures/Unitree_R1_A5/scene.xml"));
        await Step.RunAsync("UnlistedOrMalformedPaths_AreNotFound", () => UnlistedOrMalformedPaths_AreNotFound("/api/global/unite/creatures/no_such_creature/scene.xml"));
        await Step.RunAsync("UnlistedOrMalformedPaths_AreNotFound", () => UnlistedOrMalformedPaths_AreNotFound("/api/global/unite/brains/not-a-sha/onnx"));
        await Step.RunAsync("UnlistedOrMalformedPaths_AreNotFound", () => UnlistedOrMalformedPaths_AreNotFound("/api/global/unite/brains/0000000000000000000000000000000000000000000000000000000000000000/onnx"));
        await Step.RunAsync("UnlistedOrMalformedPaths_AreNotFound", () => UnlistedOrMalformedPaths_AreNotFound("/api/global/unite/brains/0000000000000000000000000000000000000000000000000000000000000000/latest.pt"));
    }

    [Fact]
    public async Task GlobalUniteGalleryEndpointsTests_Group04()
    {
        await Step.RunAsync("OnlyThePhysicsWorker_GetsTheLooserScriptPolicy", () => OnlyThePhysicsWorker_GetsTheLooserScriptPolicy());
    }

}
