using System.Text.Json;
using PoPunkouterSoftware.Infrastructure;

namespace PoPunkouterSoftware.Unit;

/// <summary>
/// The committed UNITE gallery (scripts/global/unite_gallery.py): every creature in docs/unite has an entry and a
/// runtime, every GIF and reference the index names is committed and nothing else is, the folder stays small for
/// the F1 data-out quota, and no brain file ever lands in this public repo (UNITE R44).
/// </summary>
public sealed class GlobalUniteGalleryTests
{
    /// <summary>Turntables + per-brain GIFs; today ~8 MB for 6 bodies and 8 brains.</summary>
    private const long GalleryBudgetBytes = 24L * 1024 * 1024;

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PoPunkouterSoftware.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repo root not found");
    }

    private static string GlobalDir() => Path.Combine(RepoRoot(), "src", "PoPunkouterSoftware.Api", "App_Data", "global");

    private static string GalleryDir() => Path.Combine(GlobalDir(), "unite_gallery");

    private static void EveryUniteCreature_HasAnEntryAndARuntime()
    {
        var gallery = new GlobalDataStore(GlobalDir()).LoadUniteGallery();
        var creatures = Directory.GetDirectories(Path.Combine(RepoRoot(), "docs", "unite", "creatures"))
            .Where(d => File.Exists(Path.Combine(d, "contract.json")))
            .Select(Path.GetFileName)
            .ToList();

        gallery.Creatures.Select(c => c.Id).Should().BeEquivalentTo(creatures);
        foreach (var c in gallery.Creatures)
        {
            c.Runtime.Should().NotBeNull();
            File.Exists(Path.Combine(GalleryDir(), c.Runtime!)).Should().BeTrue($"{c.Id} has its generated runtime");
            var dir = Path.Combine(RepoRoot(), "docs", "unite", "creatures", c.Id);
            c.Files.Where(f => !File.Exists(Path.Combine(dir, f))).Should().BeEmpty($"{c.Id} names only files it has");
        }
    }

    private static void EveryNamedFile_IsCommitted_AndNothingElse()
    {
        var gallery = new GlobalDataStore(GlobalDir()).LoadUniteGallery();
        var named = gallery.Creatures
            .SelectMany(c => new[] { c.Gif, c.MeshGif, c.Runtime }.Concat(c.Brains.SelectMany(b => new[] { b.Gif, b.Ref })))
            .OfType<string>()
            .Append("gallery.json")
            .ToHashSet(StringComparer.Ordinal);
        var files = Directory.GetFiles(GalleryDir(), "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(GalleryDir(), f).Replace('\\', '/'))
            .ToHashSet(StringComparer.Ordinal);

        files.Should().BeEquivalentTo(named, "every file the index names is committed, and only those");
    }

    private static void NoBrainFile_IsCommitted()
    {
        Directory.GetFiles(GalleryDir(), "*", SearchOption.AllDirectories)
            .Should().NotContain(f => f.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)
                                      || f.EndsWith(".pt", StringComparison.OrdinalIgnoreCase),
                "brains stay in the private store (UNITE R44); the live player streams them");
    }

    private static void Gallery_StaysInItsBudget()
    {
        var bytes = Directory.GetFiles(GalleryDir(), "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);

        bytes.Should().BeLessThan(GalleryBudgetBytes);
    }

    private static void EveryReference_BelongsToItsBrain()
    {
        var gallery = new GlobalDataStore(GlobalDir()).LoadUniteGallery();
        foreach (var creature in gallery.Creatures)
        {
            foreach (var brain in creature.Brains.Where(b => b.Ref is not null))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(GalleryDir(), brain.Ref!)));
                var root = doc.RootElement;
                root.GetProperty("policy_sha256").GetString().Should().Be(brain.PolicySha256);
                root.GetProperty("creature").GetString().Should().Be(creature.Id);
                root.GetProperty("interface_sha256").GetString().Should().StartWith(creature.Interface16);
                root.GetProperty("qpos").GetArrayLength().Should().Be(root.GetProperty("steps").GetInt32() + 1);
                UniteBrainStore.BlobName(brain.Blob, brain.OnnxFile).Should().NotBeNull($"{brain.Name} names a store folder");
            }
        }
    }

    private static void EveryCornerStrip_CoversTheTenEvalCorners()
    {
        var gallery = new GlobalDataStore(GlobalDir()).LoadUniteGallery();
        var corners = gallery.Corners.Keys.ToList();
        corners.Should().HaveCount(10);
        foreach (var brain in gallery.Creatures.SelectMany(c => c.Brains).Where(b => b.Corners is not null))
        {
            // Standing skills score all 10 corners; supine posture scores 7 (with floor friction); gantry scores 5 non-ground corners.
            brain.Corners!.Keys.Should().BeSubsetOf(corners, $"{brain.Name} only uses known UNITE eval corners");
            brain.Corners.Count.Should().BeOneOf([5, 7, 10], $"{brain.Name} is scored on its full posture or standing corner set");
            brain.CornersSource.Should().BeOneOf("card", "unite_eval");
        }
    }

    private static void ABrainForAnEarlierBody_IsNotFilmedOnThisOne()
    {
        var gallery = new GlobalDataStore(GlobalDir()).LoadUniteGallery();
        foreach (var brain in gallery.Creatures.SelectMany(c => c.Brains).Where(b => b.Problem is not null))
        {
            brain.Gif.Should().BeNull($"{brain.Name}: {brain.Problem}");
            brain.Ref.Should().BeNull($"{brain.Name}: {brain.Problem}");
        }
    }

    private static void BlobName_OnlyResolvesPlainFilesInABrainFolder(string? folder, string? file, string? expected)
    {
        UniteBrainStore.BlobName(folder, file).Should().Be(expected);
    }

    private static void HashMatches_ComparesSha256InAnyCase()
    {
        var bytes = "abc"u8.ToArray();
        const string sha = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";

        UniteBrainStore.HashMatches(bytes, sha).Should().BeTrue();
        UniteBrainStore.HashMatches(bytes, sha.ToUpperInvariant()).Should().BeTrue();
        UniteBrainStore.HashMatches(bytes, new string('0', 64)).Should().BeFalse();
    }

    [Fact]
    public void GlobalUniteGalleryTests_Group01()
    {
        Step.Run("EveryUniteCreature_HasAnEntryAndARuntime", () => EveryUniteCreature_HasAnEntryAndARuntime());
        Step.Run("EveryNamedFile_IsCommitted_AndNothingElse", () => EveryNamedFile_IsCommitted_AndNothingElse());
        Step.Run("NoBrainFile_IsCommitted", () => NoBrainFile_IsCommitted());
    }

    [Fact]
    public void GlobalUniteGalleryTests_Group02()
    {
        Step.Run("Gallery_StaysInItsBudget", () => Gallery_StaysInItsBudget());
        Step.Run("EveryReference_BelongsToItsBrain", () => EveryReference_BelongsToItsBrain());
        Step.Run("EveryCornerStrip_CoversTheTenEvalCorners", () => EveryCornerStrip_CoversTheTenEvalCorners());
        Step.Run("ABrainForAnEarlierBody_IsNotFilmedOnThisOne", () => ABrainForAnEarlierBody_IsNotFilmedOnThisOne());
    }

    [Fact]
    public void GlobalUniteGalleryTests_Group03()
    {
        Step.Run("BlobName_OnlyResolvesPlainFilesInABrainFolder", () => BlobName_OnlyResolvesPlainFilesInABrainFolder("stpobrains/brains/go2/abc/", "policy.onnx", "go2/abc/policy.onnx"));
        Step.Run("BlobName_OnlyResolvesPlainFilesInABrainFolder", () => BlobName_OnlyResolvesPlainFilesInABrainFolder("stpobrains/brains/go2/abc/", "policy.json", "go2/abc/policy.json"));
        Step.Run("BlobName_OnlyResolvesPlainFilesInABrainFolder", () => BlobName_OnlyResolvesPlainFilesInABrainFolder("stpobrains/brains/go2/abc", "policy.onnx", null));
        Step.Run("BlobName_OnlyResolvesPlainFilesInABrainFolder", () => BlobName_OnlyResolvesPlainFilesInABrainFolder("otheraccount/brains/go2/abc/", "policy.onnx", null));
        Step.Run("BlobName_OnlyResolvesPlainFilesInABrainFolder", () => BlobName_OnlyResolvesPlainFilesInABrainFolder("stpobrains/brains/go2/../abc/", "policy.onnx", null));
        Step.Run("BlobName_OnlyResolvesPlainFilesInABrainFolder", () => BlobName_OnlyResolvesPlainFilesInABrainFolder("stpobrains/brains/go2/abc/def/", "policy.onnx", null));
        Step.Run("BlobName_OnlyResolvesPlainFilesInABrainFolder", () => BlobName_OnlyResolvesPlainFilesInABrainFolder("stpobrains/brains/go2/abc/", "../x.onnx", null));
        Step.Run("BlobName_OnlyResolvesPlainFilesInABrainFolder", () => BlobName_OnlyResolvesPlainFilesInABrainFolder("stpobrains/brains/go2/abc/", "sub/x.onnx", null));
        Step.Run("BlobName_OnlyResolvesPlainFilesInABrainFolder", () => BlobName_OnlyResolvesPlainFilesInABrainFolder(null, "policy.onnx", null));
        Step.Run("BlobName_OnlyResolvesPlainFilesInABrainFolder", () => BlobName_OnlyResolvesPlainFilesInABrainFolder("stpobrains/brains/go2/abc/", null, null));
        Step.Run("HashMatches_ComparesSha256InAnyCase", () => HashMatches_ComparesSha256InAnyCase());
    }

}
