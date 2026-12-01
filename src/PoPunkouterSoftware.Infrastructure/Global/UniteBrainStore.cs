using System.Collections.Concurrent;
using System.Security.Cryptography;
using Azure.Core;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Configuration;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Reads brains out of the private UNITE brain store (UNITE R44: account <c>stpobrains</c>, container
/// <c>brains</c>, folder <c>&lt;creature&gt;/&lt;policy_sha256&gt;/</c>) for the owner-only live player.
/// </summary>
/// <remarks>
/// The store is private and stays private: this repo is public, so brains are never copied into it.
/// The site reads them with its managed identity (Storage Blob Data Reader on stpobrains, granted in
/// scripts/ensure-azure-access.ps1) and only behind owner sign-in. A stored brain never changes (its
/// folder is its hash), so a fetched file is kept in memory; the .onnx is re-hashed against the
/// policy hash before it is served, the same check <c>brains.py fetch</c> makes.
/// </remarks>
public sealed class UniteBrainStore(IConfiguration config, TokenCredential credential)
{
    public const string DefaultServiceUri = "https://stpobrains.blob.core.windows.net";
    public const string ContainerName = "brains";
    private const string BlobPrefix = "stpobrains/brains/";
    private const int MaxCached = 32;

    private readonly ConcurrentDictionary<string, byte[]> _cache = new(StringComparer.Ordinal);
    private BlobContainerClient? _container;

    /// <summary>
    /// The blob name for <paramref name="file"/> in a brains.json <c>blob</c> folder, or null when the folder
    /// is not a <c>stpobrains/brains/&lt;creature&gt;/&lt;sha&gt;/</c> path or the file name is not a plain name.
    /// </summary>
    public static string? BlobName(string? blobFolder, string? file)
    {
        if (string.IsNullOrEmpty(blobFolder) || string.IsNullOrEmpty(file))
            return null;
        if (!blobFolder.StartsWith(BlobPrefix, StringComparison.Ordinal) || !blobFolder.EndsWith('/'))
            return null;
        if (file.Contains('/') || file.Contains('\\') || file.Contains("..", StringComparison.Ordinal))
            return null;
        var rest = blobFolder[BlobPrefix.Length..];
        if (rest.Contains("..", StringComparison.Ordinal) || rest.Count(c => c == '/') != 2)
            return null;
        return rest + file;
    }

    /// <summary>True when <paramref name="bytes"/> hash to <paramref name="sha256"/> (hex, any case).</summary>
    public static bool HashMatches(byte[] bytes, string sha256) =>
        string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), sha256, StringComparison.OrdinalIgnoreCase);

    /// <summary>Download one file of a stored brain, or null when it is not there.</summary>
    public async Task<byte[]?> GetAsync(string blobName, CancellationToken ct)
    {
        if (_cache.TryGetValue(blobName, out var hit))
            return hit;

        var blob = Container().GetBlobClient(blobName);
        try
        {
            var result = await blob.DownloadContentAsync(ct);
            var bytes = result.Value.Content.ToArray();
            if (_cache.Count >= MaxCached)
                _cache.Clear();
            _cache[blobName] = bytes;
            return bytes;
        }
        catch (Azure.RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    private BlobContainerClient Container()
    {
        if (_container is not null)
            return _container;
        var uri = config["UniteBrains:BlobServiceUri"];
        var service = new BlobServiceClient(new Uri(string.IsNullOrWhiteSpace(uri) ? DefaultServiceUri : uri), credential);
        return _container = service.GetBlobContainerClient(ContainerName);
    }
}
