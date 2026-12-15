using System.Text.RegularExpressions;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>The rules for files the owner submits to a factory request (<c>docs/unite/intake/meshes/{id}</c>); kept apart from the endpoint so they can be tested.</summary>
public static partial class FactoryIntake
{
    public const long MaxFileBytes = FactoryUploads.MaxFileBytes;

    public const string MeshesDir = "docs/unite/intake/meshes";

    public static readonly string[] DefaultAccept = FactoryUploads.DefaultAccept;

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("[^A-Za-z0-9._-]")]
    private static partial Regex UnsafeChars();

    public static bool IsValidId(string? id) => id is not null && IdPattern().IsMatch(id);

    /// <summary>Keeps only the file name, swaps anything outside <c>[A-Za-z0-9._-]</c> for <c>_</c> and never returns ".." or an empty name.</summary>
    public static string SanitizeFileName(string? name)
    {
        // Browsers send either separator; Path.GetFileName only splits on the host's.
        var leaf = (name ?? "").Replace('\\', '/');
        leaf = Path.GetFileName(leaf);
        var clean = UnsafeChars().Replace(leaf, "_").Replace("..", "_").Trim('.');
        return clean.Length == 0 ? "file" : clean;
    }

    /// <summary>True when the extension is in <paramref name="accept"/> (or the default list when that is empty); case-insensitive.</summary>
    public static bool IsAllowedExtension(string fileName, IReadOnlyCollection<string>? accept)
    {
        var list = accept is { Count: > 0 } ? accept : DefaultAccept;
        var ext = Path.GetExtension(fileName);
        return ext.Length > 0 && list.Any(a => string.Equals(a.StartsWith('.') ? a : "." + a, ext, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The folder for a request under the repo root.</summary>
    public static string RequestDir(string repoRoot, string id) =>
        Path.Combine(repoRoot, MeshesDir.Replace('/', Path.DirectorySeparatorChar), id);

    /// <summary>Creates a new file named <paramref name="fileName"/> in <paramref name="dir"/>, adding "-1", "-2"... before the extension instead of overwriting.</summary>
    public static FileStream CreateUnique(string dir, string fileName)
    {
        Directory.CreateDirectory(dir);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var n = 0; ; n++)
        {
            var candidate = Path.Combine(dir, n == 0 ? fileName : $"{stem}-{n}{ext}");
            try
            {
                return new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            }
            catch (IOException) when (File.Exists(candidate))
            {
                // Taken: try the next suffix.
            }
        }
    }

    public static List<FactoryFileDto> List(string dir) =>
        !Directory.Exists(dir) ? [] :
        [.. new DirectoryInfo(dir).EnumerateFiles().OrderBy(f => f.CreationTimeUtc)
            .Select(f => new FactoryFileDto { File = f.Name, Size = f.Length, At = new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero) })];
}
