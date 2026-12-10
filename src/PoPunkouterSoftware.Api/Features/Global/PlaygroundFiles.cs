using Azure.Core;
using Azure.Storage.Blobs;
using PoPunkouterSoftware.Infrastructure;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Where THE PLAYGROUND keeps its own copy: a blob container on the site's storage account (Azure, owner 2026-12-09:
/// the copy must survive redeploys and be written from the Azure site), or a folder on disk (tests, a PC without
/// Azure). Paths are relative, '/'-separated, and already matched against an allow-list by the caller.
/// </summary>
public interface IPlaygroundFiles
{
    /// <summary>A short description for logs and messages ("blob playground", "disk …").</summary>
    string Where { get; }

    Task<byte[]?> ReadAsync(string path, CancellationToken ct);

    Task WriteAsync(string path, byte[] bytes, CancellationToken ct);

    Task<bool> ExistsAsync(string path, CancellationToken ct);

    /// <summary>Deletes every file under <paramref name="folder"/> (e.g. <c>brains/&lt;name&gt;</c>); a missing folder is not an error.</summary>
    Task DeleteFolderAsync(string folder, CancellationToken ct);
}

/// <summary>Picks the Playground's store from configuration.</summary>
public static class PlaygroundFiles
{
    public const string DefaultContainer = "playground";

    /// <summary>
    /// <c>Playground:Store</c> = <c>blob</c> or <c>disk</c>; unset means blob when <c>AzureBlobStorage:Endpoint</c> names a
    /// real account (the site's own, where it is Storage Blob Data Contributor), else disk under <paramref name="diskRoot"/>.
    /// </summary>
    public static IPlaygroundFiles Create(IConfiguration config, TokenCredential credential, string diskRoot)
    {
        var store = config["Playground:Store"];
        var endpoint = config["AzureBlobStorage:Endpoint"];
        var canUseBlob = !string.IsNullOrWhiteSpace(endpoint) && !TableClientProvider.IsLocalEmulator(endpoint);
        var useBlob = string.Equals(store, "blob", StringComparison.OrdinalIgnoreCase)
            || (!string.Equals(store, "disk", StringComparison.OrdinalIgnoreCase) && canUseBlob);
        if (!useBlob || !canUseBlob)
            return new DiskPlaygroundFiles(diskRoot);

        var name = config["Playground:Container"];
        var container = new BlobServiceClient(new Uri(endpoint!), credential)
            .GetBlobContainerClient(string.IsNullOrWhiteSpace(name) ? DefaultContainer : name);
        return new BlobPlaygroundFiles(container);
    }
}

internal sealed class DiskPlaygroundFiles(string root) : IPlaygroundFiles
{
    public string Where => $"disk {root}";

    public async Task<byte[]?> ReadAsync(string path, CancellationToken ct) =>
        Full(path) is { } full && File.Exists(full) ? await File.ReadAllBytesAsync(full, ct) : null;

    public async Task WriteAsync(string path, byte[] bytes, CancellationToken ct)
    {
        var full = Full(path) ?? throw new ArgumentException($"Path outside the Playground: {path}", nameof(path));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllBytesAsync(full, bytes, ct);
    }

    public Task<bool> ExistsAsync(string path, CancellationToken ct) =>
        Task.FromResult(Full(path) is { } full && File.Exists(full));

    public Task DeleteFolderAsync(string folder, CancellationToken ct)
    {
        if (Full(folder) is { } full && Directory.Exists(full))
            Directory.Delete(full, recursive: true);
        return Task.CompletedTask;
    }

    private string? Full(string path) => GlobalUniteGalleryEndpoints.Inside(root, path);
}

internal sealed class BlobPlaygroundFiles(BlobContainerClient container) : IPlaygroundFiles
{
    private volatile bool _created;

    public string Where => $"blob {container.Name}";

    public async Task<byte[]?> ReadAsync(string path, CancellationToken ct)
    {
        try
        {
            return (await container.GetBlobClient(path).DownloadContentAsync(ct)).Value.Content.ToArray();
        }
        catch (Azure.RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task WriteAsync(string path, byte[] bytes, CancellationToken ct)
    {
        if (!_created)
        {
            await container.CreateIfNotExistsAsync(cancellationToken: ct);
            _created = true;
        }
        await container.GetBlobClient(path).UploadAsync(BinaryData.FromBytes(bytes), overwrite: true, ct);
    }

    public async Task<bool> ExistsAsync(string path, CancellationToken ct)
    {
        try
        {
            return (await container.GetBlobClient(path).ExistsAsync(ct)).Value;
        }
        catch (Azure.RequestFailedException ex) when (ex.Status == 404)
        {
            return false;
        }
    }

    public async Task DeleteFolderAsync(string folder, CancellationToken ct)
    {
        var prefix = folder.TrimEnd('/') + "/";
        try
        {
            await foreach (var blob in container.GetBlobsAsync(Azure.Storage.Blobs.Models.BlobTraits.None,
                               Azure.Storage.Blobs.Models.BlobStates.None, prefix, ct))
                await container.DeleteBlobIfExistsAsync(blob.Name, cancellationToken: ct);
        }
        catch (Azure.RequestFailedException ex) when (ex.Status == 404)
        {
            // No container yet: nothing to delete.
        }
    }
}
