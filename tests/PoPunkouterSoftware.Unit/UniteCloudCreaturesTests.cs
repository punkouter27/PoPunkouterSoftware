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

    [Fact]
    public void CloudBrains_AreLaidOverTheBrainList_UntilTheIndexIsCanonical_ThenItDecidesWhichExist()
    {
        var repoSha = new string('a', 64);
        var cloudSha = new string('b', 64);
        File.WriteAllText(Path.Combine(_dir, "brains.json"), $$"""{"brains":[{"name":"r1_stand_v1","policy_sha256":"{{repoSha}}","status":"dev"}]}""");
        Directory.CreateDirectory(Path.Combine(_dir, "reports", "runs"));
        File.WriteAllText(Path.Combine(_dir, "reports", "runs", "index.json"), """{"reports":[{"slug":"r1-stand-v1","date":"2026-12-01"}]}""");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["UniteCreatures:Enabled"] = "false" })
            .Build();
        using var cloud = new UniteCloudBrains(config, new DefaultAzureCredential(), NullLogger<UniteCloudBrains>.Instance);
        var store = new GlobalDataStore(_dir) { CloudBrains = cloud };

        // brains.py's own shape (snake_case), as the tools service writes the cloud index
        var index = UniteCloudBrains.ParseIndex(System.Text.Encoding.UTF8.GetBytes($$"""
            {"brains":[{"name":"spider_walk_v1","app":"UNITE","creature":"spider6","skill":"walk","status":"smoke","portable":true,
                        "policy_sha256":"{{cloudSha}}","files":["policy.onnx","policy.json"],"published":"2026-12-10"},
                       {"name":"dup","policy_sha256":"{{repoSha}}"},
                       {"name":"broken","policy_sha256":"short"}]}
            """));
        index.Select(b => (b.Name, b.Cloud)).Should().Equal(("spider_walk_v1", true), ("dup", true));
        index[0].Portable.Should().BeTrue();
        index[0].Files.Should().Equal("policy.onnx", "policy.json");

        cloud.Use(new UniteCloudBrains.Snapshot(index, DateTimeOffset.UtcNow));
        store.LoadBrains();
        store.LoadBrains().Brains.Select(b => b.Name).Should().Equal(["r1_stand_v1", "spider_walk_v1"], "the repo's entry wins for the same hash, without piling up");

        // After brains.py push-cloud the index is the one list: a brain removed on the other machine is gone here too,
        // without a deploy, and the cached crawl keeps it for when the index cannot be read.
        UniteCloudBrains.IsCanonical("""{"canonical":true,"brains":[]}"""u8.ToArray()).Should().BeTrue();
        UniteCloudBrains.IsCanonical("""{"brains":[]}"""u8.ToArray()).Should().BeFalse();
        cloud.Use(new UniteCloudBrains.Snapshot([index[0]], DateTimeOffset.UtcNow, Canonical: true));
        store.LoadBrains().Brains.Select(b => b.Name).Should().Equal(["spider_walk_v1"], "r1_stand_v1 is not in the canonical index");

        cloud.Use(UniteCloudBrains.Snapshot.Empty);
        store.LoadBrains().Brains.Select(b => b.Name).Should().Equal("r1_stand_v1");
    }

    [Fact]
    public void ModelImportJob_RoundTripsThroughTableEntity_WithRemoteJobId()
    {
        var started = new DateTimeOffset(2026, 12, 10, 18, 0, 0, TimeSpan.Zero);
        var job = new ModelImportJobDto
        {
            Id = "abc123def456",
            ModelId = "spider_test",
            FileName = "8-legged spider (made from code)",
            Primitive = true,
            RemoteJobId = "9876543210ab",
            State = ModelImportStates.Running,
            StartedAt = started,
            Steps = [new ModelImportStepDto { Name = ModelImportSteps.Physics, State = ModelImportStates.Running }],
            Log = ["Building spider_test..."],
        };

        var entity = UniteBehaviourStore.ModelJobToEntity(job);
        entity.PartitionKey.Should().Be(UniteBehaviourStore.ModelJobsPartition);
        entity.RowKey.Should().Be(UniteBehaviourStore.ModelJobPrefix + job.Id);

        var loaded = UniteBehaviourStore.ModelJobFromEntity(entity);
        loaded.Should().NotBeNull();
        loaded!.Id.Should().Be(job.Id);
        loaded.ModelId.Should().Be(job.ModelId);
        loaded.RemoteJobId.Should().Be("9876543210ab");
        loaded.State.Should().Be(ModelImportStates.Running);
        loaded.Steps.Should().ContainSingle(s => s.Name == ModelImportSteps.Physics && s.State == ModelImportStates.Running);
        loaded.Log.Should().ContainSingle("Building spider_test...");
    }

    [Fact]
    public void ModelIdRule_MatchesLivePlayerAndCloudStore_RejectsHyphensAndOver32Chars()
    {
        ModelPrimitives.IsValidModelId("my_robot_1").Should().BeTrue();
        ModelPrimitives.IsValidModelId("ab").Should().BeTrue();
        ModelPrimitives.IsValidModelId(new string('a', 32)).Should().BeTrue();
        ModelPrimitives.IsValidModelId("my-robot").Should().BeFalse("3D live player and cloud store forbid hyphens");
        ModelPrimitives.IsValidModelId(new string('a', 33)).Should().BeFalse("cloud store caps ids at 32 chars");
        ModelPrimitives.IsValidModelId("a").Should().BeFalse("must be at least 2 chars");
    }
}
