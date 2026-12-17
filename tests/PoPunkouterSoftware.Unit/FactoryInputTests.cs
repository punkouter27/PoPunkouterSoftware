using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Unit;

/// <summary>Meshes added on UNITE Home and handed to the factory, and the owner's order on Training. Two grouped facts.</summary>
public sealed class FactoryInputTests
{
    [Fact]
    public void Meshes_HeightAndZip_AndTheHandoverFromHome()
    {
        MeshUploads.HeightFromName("Grandma_163cm.fbx").Should().Be(1.63);
        foreach (var none in new[] { "Grandma.fbx", "Grandma_900cm.fbx", "cm.glb", null })
            MeshUploads.HeightFromName(none).Should().BeNull(none);
        ModelImportNames.SuggestId("RIGGED_ACCURIG_UNREAL_Grandma_163cm.fbx").Should().Be("grandma");
        ModelImportNames.SuggestId("2nd Boxer.glb").Should().Be("nd_boxer");

        var root = Path.Combine(Path.GetTempPath(), "mesh-upload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string Zip(string name, params string[] entries)
            {
                var path = Path.Combine(root, name);
                using var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
                foreach (var e in entries)
                {
                    using var w = new StreamWriter(zip.CreateEntry(e).Open());
                    w.Write("x");
                }
                return path;
            }
            (string? Mesh, string? Problem) Unzip(string zip) => MeshUploads.Unzip(zip, Path.Combine(root, "out-" + Guid.NewGuid().ToString("N")));

            var good = Unzip(Zip("good.zip", "sub/Hero.FBX", "sub/skin.png", "__MACOSX/sub/._Hero.FBX"));
            Path.GetFileName(good.Mesh).Should().Be("Hero.FBX");
            File.Exists(Path.Combine(Path.GetDirectoryName(good.Mesh)!, "skin.png")).Should().BeTrue("the textures stay beside the mesh");
            Unzip(Zip("two.zip", "a.fbx", "b.glb")).Problem.Should().Contain("one model at a time");
            Unzip(Zip("none.zip", "readme.txt")).Problem.Should().Contain("no .fbx or .glb");
            Unzip(Zip("evil.zip", "../evil.fbx")).Problem.Should().Contain("points outside");
            File.Exists(Path.Combine(root, "evil.fbx")).Should().BeFalse();
            File.WriteAllText(Path.Combine(root, "bad.zip"), "not a zip");
            Unzip(Path.Combine(root, "bad.zip")).Problem.Should().Contain("could not be unpacked");

            // A model built on Home answers its request on Training at once; a standing request stays open.
            foreach (var bad in new[] { "", "..", "../x", "Mesh", "-x", "a b", new string('a', 65), null })
                FactoryCharacters.IsValidRequestId(bad).Should().BeFalse(bad);
            var status = Path.Combine(root, FactoryStatusReader.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(status)!);
            File.WriteAllText(status, """
                {"version": 1, "requests": [{"id": "mesh-kim", "kind": "asset", "character": "kim", "status": "open"},
                 {"id": "mesh-any", "kind": "asset", "keep_open": true, "status": "open"}]}
                """);
            var now = new DateTimeOffset(2026, 12, 15, 21, 0, 0, TimeSpan.Zero);
            FactoryCharacters.Add(root, "kim", "Kim.fbx", "mesh-kim", train: true, now);
            FactoryCharacters.Add(root, "ninja", "Ninja.glb", "mesh-any", train: false, now);
            FactoryCharacters.Read(root)["kim"].Should().Be(new FactoryCharacters.Entry("Kim.fbx", "mesh-kim", true));
            FactoryStatusReader.ReadFile(root).Requests.Should().OnlyContain(r => r.IsOpen, "a model that is not there (deleted) answers nothing");
            Directory.CreateDirectory(UnitePaths.CreatureDir(root, "kim"));
            Directory.CreateDirectory(UnitePaths.CreatureDir(root, "ninja"));
            FactoryStatusReader.ReadFile(root).Requests.Select(r => (r.Id, r.IsOpen, r.Characters.Single()))
                .Should().Equal(("mesh-kim", false, "kim"), ("mesh-any", true, "ninja"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Priorities_Validate_AndSaveAtomically()
    {
        string[] known = ["behaviour:a", "proposal:b", "audience:c-d"];
        FactoryPriorities.Validate([], known).Should().BeEmpty("an empty order means reset");
        FactoryPriorities.Validate(["proposal:b", "behaviour:a"], known).Should().BeEmpty();
        FactoryPriorities.Validate(["behaviour:a", "behaviour:a"], known).Should().ContainSingle().Which.Should().Contain("more than once");
        FactoryPriorities.Validate(["Behaviour:a", "nocolon", "x:"], known).Should().HaveCount(3);
        FactoryPriorities.Validate(["behaviour:zzz"], known).Should().ContainSingle().Which.Should().Contain("not in the factory");
        FactoryPriorities.Validate([.. Enumerable.Range(0, 201).Select(i => $"behaviour:i{i}")], known).Should().Contain(p => p.Contains("At most"));
        FactoryPriorities.Validate(null, known).Should().NotBeEmpty();

        var root = Path.Combine(Path.GetTempPath(), "factory-prio-" + Guid.NewGuid().ToString("N"));
        try
        {
            var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
            FactoryPriorities.Save(root, ["proposal:b", "behaviour:a"], now)!.Order.Should().Equal("proposal:b", "behaviour:a");
            var back = FactoryPriorities.Read(root)!;
            back.Order.Should().Equal("proposal:b", "behaviour:a");
            back.UpdatedAt.Should().Be(now);
            Directory.GetFiles(Path.GetDirectoryName(Path.Combine(root, "scripts", "global", ".local", "unite_factory", "x"))!, "*.tmp").Should().BeEmpty();
            FactoryPriorities.Save(root, [], now).Should().BeNull();
            FactoryPriorities.Read(root).Should().BeNull();
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
