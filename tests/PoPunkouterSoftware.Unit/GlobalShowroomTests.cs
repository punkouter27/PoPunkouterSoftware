using System.Text.RegularExpressions;
using PoPunkouterSoftware.Infrastructure;

namespace PoPunkouterSoftware.Unit;

/// <summary>
/// The showroom pictures in the committed snapshot (scripts/global/showroom_thumbs.py): every
/// thumbnail the crawl names is in App_Data/global/showroom under a name the API serves, the folder
/// holds nothing unreferenced, and the wall stays small enough for the F1 plan's data-out quota.
/// </summary>
public sealed partial class GlobalShowroomTests
{
    private static string SnapshotDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PoPunkouterSoftware.slnx")))
            dir = dir.Parent;

        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("Repo root not found"),
            "src", "PoPunkouterSoftware.Api", "App_Data", "global");
    }

    // Same pattern as GlobalShowroomEndpoints.PictureName in the Api.
    [GeneratedRegex("^[0-9a-f]{16}-[ht]\\.webp$")]
    private static partial Regex PictureName();

    [Fact]
    public void EveryNamedPicture_IsCommitted_AndNothingElse()
    {
        var media = new GlobalDataStore(SnapshotDir()).LoadFleet().Repos.Values
            .SelectMany(r => r.Media.Showcase)
            .ToList();
        var named = media.SelectMany(m => new[] { m.Thumb, m.Hero }).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var folder = Path.Combine(SnapshotDir(), "showroom");
        var files = Directory.Exists(folder)
            ? Directory.GetFiles(folder, "*.webp").Select(Path.GetFileName).OfType<string>().ToHashSet(StringComparer.Ordinal)
            : [];

        named.Should().OnlyContain(n => PictureName().IsMatch(n));
        files.Should().BeEquivalentTo(named, "every picture the crawl names is committed, and only those");
        media.Where(m => m.Pushed == false).Should().OnlyContain(m => m.Thumb == null && m.Hero == null,
            "an unpushed capture is left off the wall, so it gets no thumbnail");
    }

    [Fact]
    public void TheWall_StaysSmall()
    {
        var folder = Path.Combine(SnapshotDir(), "showroom");
        if (!Directory.Exists(folder))
            return;

        var bytes = Directory.GetFiles(folder, "*.webp").Sum(f => new FileInfo(f).Length);
        bytes.Should().BeLessThan(1024 * 1024, "the whole wall's thumbnails are meant to cost kilobytes, not megabytes");
    }
}
