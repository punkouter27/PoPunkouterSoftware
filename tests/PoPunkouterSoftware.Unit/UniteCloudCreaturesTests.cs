using Azure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Unit;

/// <summary>
/// Models made on the Azure site (the blob store) are laid over the repo's catalogue and gallery: listed beside the
/// built-in ones, never replacing a repo model of the same id, and gone again once the store no longer has them.
/// </summary>
public sealed class UniteCloudCreaturesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("unite-cloud-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void CloudModels_AreLaidOverTheRepoCatalogue_WithoutPilingUpOrReplacingRepoModels()
    {
        File.WriteAllText(Path.Combine(_dir, "unite.json"), """{"creatures":[{"id":"worm3","kind":"worm"}]}""");
        Directory.CreateDirectory(Path.Combine(_dir, "unite_gallery"));
        File.WriteAllText(Path.Combine(_dir, "unite_gallery", "gallery.json"), """{"creatures":[{"id":"worm3"}]}""");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["UniteCreatures:Enabled"] = "false" })
            .Build();
        using var cloud = new UniteCloudCreatures(config, new DefaultAzureCredential(), NullLogger<UniteCloudCreatures>.Instance);
        var store = new GlobalDataStore(_dir) { CloudCreatures = cloud };

        cloud.Use(new UniteCloudCreatures.Snapshot(
            [new GlobalCreatureDto { Id = "spider6", Kind = "free", Cloud = true }, new GlobalCreatureDto { Id = "worm3", Kind = "free", Cloud = true }],
            [new GlobalUniteGalleryCreatureDto { Id = "spider6", Cloud = true }],
            DateTimeOffset.UtcNow,
            null));

        store.LoadUnite();
        var unite = store.LoadUnite().Creatures;
        unite.Select(c => (c.Id, c.Cloud)).Should().Equal(("worm3", false), ("spider6", true));
        unite.Single(c => c.Id == "worm3").Kind.Should().Be("worm", "the repo model keeps its id");
        store.LoadUniteGallery().Creatures.Select(c => c.Id).Should().Equal("worm3", "spider6");

        cloud.Use(UniteCloudCreatures.Snapshot.Empty);
        store.LoadUnite().Creatures.Select(c => c.Id).Should().Equal("worm3");
        store.LoadUniteGallery().Creatures.Select(c => c.Id).Should().Equal("worm3");
    }
}
