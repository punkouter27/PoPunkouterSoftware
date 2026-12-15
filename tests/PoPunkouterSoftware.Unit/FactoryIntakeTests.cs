using PoPunkouterSoftware.Infrastructure;

namespace PoPunkouterSoftware.Unit;

/// <summary>/global/factory mesh submissions (owner 2026-12-14): request id, file name and extension rules, and never overwriting. Two grouped facts.</summary>
public sealed class FactoryIntakeTests
{
    [Fact]
    public void Rules_IdsNamesAndExtensions()
    {
        FactoryIntake.IsValidId("mesh-humanoid-grandma").Should().BeTrue();
        foreach (var bad in new[] { "", "..", "../x", "Mesh", "-x", "a b", new string('a', 65), "a/b" })
            FactoryIntake.IsValidId(bad).Should().BeFalse(bad);
        FactoryIntake.IsValidId(null).Should().BeFalse();

        FactoryIntake.SanitizeFileName("..\\..\\evil/Grandma v2 (final).FBX").Should().Be("Grandma_v2__final_.FBX");
        FactoryIntake.SanitizeFileName("a..b.glb").Should().NotContain("..");
        FactoryIntake.SanitizeFileName("..").Should().NotContain("..");
        FactoryIntake.SanitizeFileName(null).Should().Be("file");

        FactoryIntake.IsAllowedExtension("x.FBX", null).Should().BeTrue();
        FactoryIntake.IsAllowedExtension("x.zip", null).Should().BeTrue();
        FactoryIntake.IsAllowedExtension("x.gltf", null).Should().BeFalse();
        FactoryIntake.IsAllowedExtension("x.exe", null).Should().BeFalse();
        FactoryIntake.IsAllowedExtension("x", null).Should().BeFalse();
        FactoryIntake.IsAllowedExtension("x.glb", [".fbx"]).Should().BeFalse();
        FactoryIntake.IsAllowedExtension("x.fbx", ["fbx"]).Should().BeTrue();

        var dir = Path.Combine(Path.GetTempPath(), "factory-intake-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var _ in Enumerable.Range(0, 3))
            {
                using var s = FactoryIntake.CreateUnique(dir, "Grandma.fbx");
                s.WriteByte(1);
            }
            FactoryIntake.List(dir).Select(f => f.File).Should().BeEquivalentTo("Grandma.fbx", "Grandma-1.fbx", "Grandma-2.fbx");
        }
        finally
        {
            Directory.Delete(dir, true);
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
