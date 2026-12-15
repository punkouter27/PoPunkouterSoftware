using Azure;
using Azure.Core;
using Azure.Identity;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Mirrors <c>scripts/global/.local/unite_factory/status.json</c> to Azure Blob Storage (<c>unite-runs/_factory/status.json</c>)
/// so <c>/global/factory</c> shows live training progress on the hosted Azure site when the owner is away from their PC.
/// Off when <c>AzureBlobStorage:Endpoint</c> is blank or a local emulator (tests).
/// </summary>
public sealed class UniteFactoryCloudStore(IConfiguration config, TokenCredential credential, ILogger<UniteFactoryCloudStore> logger) : IDisposable
{
    public const string BlobName = "_factory/status.json";

    private static readonly TimeSpan ReadCacheFor = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private BlobContainerClient? _container;
    private bool _created;
    private (DateTime WrittenUtc, long Length) _lastPublished;
    private (DateTimeOffset At, FactoryStatusDto? Status) _cached;

    public bool IsEnabled => Endpoint() is not null;

    /// <summary>Reads the latest factory snapshot published from the owner's PC, or null if absent/unavailable.</summary>
    public async Task<FactoryStatusDto?> ReadAsync(CancellationToken ct)
    {
        if (Container() is not { } container)
            return null;
        if (_cached.At != default && DateTimeOffset.UtcNow - _cached.At < ReadCacheFor)
            return _cached.Status;

        try
        {
            var blob = container.GetBlobClient(BlobName);
            var content = (await blob.DownloadContentAsync(ct)).Value.Content.ToString();
            var parsed = FactoryStatusReader.Parse(content);
            _cached = (DateTimeOffset.UtcNow, parsed.HasRun ? parsed : null);
            return _cached.Status;
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 403)
        {
            _cached = (DateTimeOffset.UtcNow, null);
            return null;
        }
        catch (Exception ex) when (ex is RequestFailedException or AuthenticationFailedException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Could not read factory status from Azure Blob Storage");
            return _cached.Status;
        }
    }

    /// <summary>Uploads the local <c>status.json</c> to Azure Blob Storage when it changed since the last upload.</summary>
    public async Task<bool> PublishIfChangedAsync(string repoRoot, CancellationToken ct)
    {
        if (Container() is not { } container)
            return false;
        var path = Path.Combine(repoRoot, FactoryStatusReader.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        var info = new FileInfo(path);
        if (!info.Exists || info.Length is 0 or > 4 * 1024 * 1024)
            return false;
        var stamp = (info.LastWriteTimeUtc, info.Length);
        if (stamp == _lastPublished)
            return false;

        if (!await _syncLock.WaitAsync(0, ct))
            return false;
        try
        {
            if (stamp == _lastPublished)
                return false;
            if (!_created)
            {
                await container.CreateIfNotExistsAsync(cancellationToken: ct);
                _created = true;
            }
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            await container.GetBlobClient(BlobName).UploadAsync(stream, overwrite: true, ct);
            _lastPublished = stamp;
            _cached = default;
            logger.LogInformation("Published factory status to {Container}/{Blob}", container.Name, BlobName);
            return true;
        }
        catch (Exception ex) when (ex is IOException or RequestFailedException or AuthenticationFailedException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Could not publish factory status to Azure Blob Storage");
            return false;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private Uri? Endpoint() =>
        config["AzureBlobStorage:Endpoint"] is { Length: > 0 } e && !TableClientProvider.IsLocalEmulator(e)
            && Uri.TryCreate(e, UriKind.Absolute, out var uri)
            ? uri
            : null;

    private BlobContainerClient? Container()
    {
        if (_container is not null)
            return _container;
        if (Endpoint() is not { } uri)
            return null;
        return _container = new BlobServiceClient(uri, credential).GetBlobContainerClient(UniteRunArchive.DefaultContainer);
    }

    public void Dispose() => _syncLock.Dispose();
}
