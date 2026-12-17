using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>What an uploaded mesh file says about itself: the mesh inside a .zip, and the height in its name.</summary>
public static partial class MeshUploads
{
    /// <summary>Used when a humanoid's own scale is implausible (AccuRig exports read 1.14 m) and no height was given.</summary>
    public const double DefaultHumanHeightM = 1.70;

    private const int MaxZipFiles = 500;
    private const long MaxZipBytes = 2L * 1024 * 1024 * 1024;

    [GeneratedRegex(@"(\d{3})\s*cm", RegexOptions.IgnoreCase)]
    private static partial Regex HeightPattern();

    /// <summary>"Boxer_180cm.fbx" → 1.8; null when the name has no height between 100 and 230 cm.</summary>
    public static double? HeightFromName(string? fileName) =>
        HeightPattern().Match(fileName ?? "") is { Success: true } m
        && int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) is >= 100 and <= 230 and var cm ? cm / 100.0 : null;

    /// <summary>Unpacks a .zip (a mesh and its textures) into <paramref name="dest"/> and returns its one .fbx or .glb, else why not.</summary>
    public static (string? Mesh, string? Problem) Unzip(string archive, string dest)
    {
        try
        {
            using var zip = ZipFile.OpenRead(archive);
            var files = zip.Entries.Where(e => e.Name.Length > 0 && !e.FullName.StartsWith("__MACOSX", StringComparison.Ordinal)).ToList();
            if (files.Count > MaxZipFiles)
                return (null, $"The zip holds {files.Count} files (at most {MaxZipFiles}).");
            if (files.Sum(e => e.Length) > MaxZipBytes)
                return (null, "The zip unpacks to more than 2 GB.");
            var root = Path.GetFullPath(dest) + Path.DirectorySeparatorChar;
            var meshes = new List<string>();
            foreach (var entry in files)
            {
                var target = Path.GetFullPath(Path.Combine(root, entry.FullName));
                if (!target.StartsWith(root, StringComparison.Ordinal))
                    return (null, $"The zip entry '{entry.FullName}' points outside the zip.");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: true);
                if (Path.GetExtension(target).ToLowerInvariant() is ".fbx" or ".glb" && !entry.Name.StartsWith("._", StringComparison.Ordinal))
                    meshes.Add(target);
            }
            return meshes.Count switch
            {
                1 => (meshes[0], null),
                0 => (null, "The zip has no .fbx or .glb mesh in it."),
                _ => (null, $"The zip holds {meshes.Count} meshes ({string.Join(", ", meshes.Select(Path.GetFileName).Take(5))}). Add one model at a time."),
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            return (null, $"The zip could not be unpacked: {ex.Message}");
        }
    }
}
