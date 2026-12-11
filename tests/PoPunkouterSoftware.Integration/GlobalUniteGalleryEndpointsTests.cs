using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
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

        var img = await client.GetAsync("/api/global/unite/gallery/unitree_r1_a5.webp");
        var runtime = await client.GetAsync("/api/global/unite/gallery/runtime/unitree_r1_a5.gen.js");

        img.StatusCode.Should().Be(HttpStatusCode.OK);
        img.Content.Headers.ContentType!.MediaType.Should().Be("image/webp");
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

    private async Task Playground_ServesOnlyWhatItsOwnStoreHolds()
    {
        var store = app.Services.GetRequiredService<PoPunkouterSoftware.Api.PlaygroundStore>();
        store.Files.Where.Should().StartWith("disk", "tests never write the live blob Playground");
        await store.Files.WriteAsync("models/zz_playground_test/scene.xml", "<mujoco/>"u8.ToArray(), CancellationToken.None);
        try
        {
            using var client = SignedIn();

            var scene = await client.GetAsync("/api/global/playground/models/zz_playground_test/scene.xml");
            var unlisted = await client.GetAsync("/api/global/playground/models/zz_playground_test/role_map.json");
            var missingBrain = await client.GetAsync("/api/global/playground/brains/no_such_brain_v1/onnx");

            scene.StatusCode.Should().Be(HttpStatusCode.OK);
            scene.Content.Headers.ContentType!.MediaType.Should().Be("application/xml");
            (await scene.Content.ReadAsStringAsync()).Should().Be("<mujoco/>");
            unlisted.StatusCode.Should().Be(HttpStatusCode.NotFound);
            missingBrain.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            Directory.Delete(Path.Combine(store.RootDir, "models", "zz_playground_test"), recursive: true);
        }
    }

    private async Task RemoveFromPlayground_DropsTheBrainAndItsLastModel()
    {
        var store = app.Services.GetRequiredService<PoPunkouterSoftware.Api.PlaygroundStore>();
        store.Files.Where.Should().StartWith("disk", "tests never write the live blob Playground");
        var before = await store.Files.ReadAsync("manifest.json", CancellationToken.None);
        var manifest = new PlaygroundManifestDto
        {
            Models = [new() { Id = "zz_pg_remove", Name = "zz" }],
            Brains = [new() { Name = "zz_pg_remove_v1", CreatureId = "zz_pg_remove" }],
        };
        await store.Files.WriteAsync("manifest.json",
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(manifest, GlobalJsonContext.Default.PlaygroundManifestDto), CancellationToken.None);
        await store.Files.WriteAsync("models/zz_pg_remove/scene.xml", "<mujoco/>"u8.ToArray(), CancellationToken.None);
        await store.Files.WriteAsync("brains/zz_pg_remove_v1/policy.json", "{}"u8.ToArray(), CancellationToken.None);
        try
        {
            using var client = SignedIn();
            client.DefaultRequestHeaders.Add("X-Management-Request", "1");

            var removed = await client.DeleteAsync("/api/global/playground/brains/zz_pg_remove_v1");
            var again = await client.DeleteAsync("/api/global/playground/brains/zz_pg_remove_v1");

            removed.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await removed.Content.ReadFromJsonAsync(GlobalJsonContext.Default.PlaygroundSyncResponseDto);
            body!.Manifest.Brains.Should().BeEmpty();
            body.Manifest.Models.Should().BeEmpty("no copied brain uses the model any more");
            (await store.Files.ExistsAsync("models/zz_pg_remove/scene.xml", CancellationToken.None)).Should().BeFalse();
            (await store.Files.ExistsAsync("brains/zz_pg_remove_v1/policy.json", CancellationToken.None)).Should().BeFalse();
            again.StatusCode.Should().Be(HttpStatusCode.Conflict);
        }
        finally
        {
            if (before is not null)
                await store.Files.WriteAsync("manifest.json", before, CancellationToken.None);
            else
                File.Delete(Path.Combine(store.RootDir, "manifest.json"));
            await store.Files.DeleteFolderAsync("models/zz_pg_remove", CancellationToken.None);
            await store.Files.DeleteFolderAsync("brains/zz_pg_remove_v1", CancellationToken.None);
        }
    }

    private async Task ExportToPlayground_RefusesABrainNotInTheStore()
    {
        using var client = SignedIn();
        client.DefaultRequestHeaders.Add("X-Management-Request", "1");

        var response = await client.PostAsync("/api/global/playground/export/no_such_brain_v1", null);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("not in the shared brain store");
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
        await Step.RunAsync("EveryRoute_RejectsAnonymousRequests", () => EveryRoute_RejectsAnonymousRequests("/api/global/unite/gallery/unitree_r1_a5.webp"));
        await Step.RunAsync("EveryRoute_RejectsAnonymousRequests", () => EveryRoute_RejectsAnonymousRequests("/api/global/unite/creatures/unitree_r1_a5/scene.xml"));
        await Step.RunAsync("EveryRoute_RejectsAnonymousRequests", () => EveryRoute_RejectsAnonymousRequests("/api/global/unite/brains/0000000000000000000000000000000000000000000000000000000000000000/onnx"));
        await Step.RunAsync("Gallery_ListsTheCreatures", () => Gallery_ListsTheCreatures());
    }

    [Fact]
    public async Task GlobalUniteGalleryEndpointsTests_Group02()
    {
        await Step.RunAsync("GalleryFiles_AreServedWithTheirType", () => GalleryFiles_AreServedWithTheirType());
        await Step.RunAsync("Playground_ServesOnlyWhatItsOwnStoreHolds", () => Playground_ServesOnlyWhatItsOwnStoreHolds());
        await Step.RunAsync("ExportToPlayground_RefusesABrainNotInTheStore", () => ExportToPlayground_RefusesABrainNotInTheStore());
        await Step.RunAsync("RemoveFromPlayground_DropsTheBrainAndItsLastModel", () => RemoveFromPlayground_DropsTheBrainAndItsLastModel());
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
