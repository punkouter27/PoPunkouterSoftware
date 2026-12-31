using System.Collections.Concurrent;
using Azure;
using Azure.Core;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Sas;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// The files of laptop training runs, in the cloud (owner, 2026-12-10: training runs on the laptop some days and on the
/// Azure site on others). The run's row is in Table <c>UniteBehaviours</c>; its files go beside it on the same account,
/// container <c>unite-runs</c>, one folder per run: <c>&lt;runId&gt;/policy.onnx | policy.json | ...</c>.
/// </summary>
/// <remarks>
/// The PC uploads a run when it stops running (and re-uploads a file the trainer rewrote, e.g. a card stamped again), so
/// the Azure site can show its log, verdict and brain in 3D when the laptop is off, and a wiped disk loses nothing.
/// The PC's run folder stays the working copy while it trains. Google Cloud runs keep their files in their bucket.
/// Off when <c>AzureBlobStorage:Endpoint</c> is blank or an emulator (tests).
/// </remarks>
public sealed class UniteRunArchive(IConfiguration config, TokenCredential credential, ILogger<UniteRunArchive> logger) : IDisposable
{
    public const string DefaultContainer = "unite-runs";

    /// <summary>What a run leaves that a page reads. Not latest.pt: continuing a laptop run happens on the laptop.</summary>
    public static readonly IReadOnlyList<string> Files =
        ["policy.onnx", "policy.json", "policy.training.json", "train_log.csv", "eval.json", "launch.txt"];

    /// <summary>Files that may be read back from Azure Blob Storage, including cloud runner status and summary metadata.</summary>
    public static readonly IReadOnlyList<string> ReadableFiles =
        [.. Files, "colab_status.json", "SUMMARY.txt", "stopped.json", "latest.pt"];

    private const long MaxBytes = 64L * 1024 * 1024;
    private static readonly TimeSpan ReadCacheFor = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _uploads = new(1, 1);
    private readonly ConcurrentDictionary<string, (DateTime WrittenUtc, long Length)> _uploaded = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, byte[]? Bytes)> _reads = new(StringComparer.Ordinal);
    private BlobServiceClient? _service;
    private BlobContainerClient? _container;
    private bool _created;

    public bool IsEnabled => Endpoint() is not null;

    /// <summary>
    /// Uploads the run's files from <paramref name="folder"/> that changed since they were last uploaded (or differ from
    /// the stored copy, after a restart). How many were uploaded; 0 when off, nothing changed or the store refused.
    /// </summary>
    public async Task<int> UploadAsync(string runId, string folder, CancellationToken ct)
    {
        if (!IsRunFolderName(runId) || !Directory.Exists(folder) || Container() is not { } container)
            return 0;

        await _uploads.WaitAsync(ct);
        try
        {
            if (!_created)
            {
                await container.CreateIfNotExistsAsync(cancellationToken: ct);
                _created = true;
            }

            var uploaded = 0;
            foreach (var file in Files)
            {
                var path = Path.Combine(folder, file);
                var info = new FileInfo(path);
                if (!info.Exists || info.Length > MaxBytes)
                    continue;
                var key = $"{runId}/{file}";
                var stamp = (info.LastWriteTimeUtc, info.Length);
                if (_uploaded.TryGetValue(key, out var done) && done == stamp)
                    continue;

                var blob = container.GetBlobClient(key);
                if (!_uploaded.ContainsKey(key) && await StoredMatchesAsync(blob, info, ct))
                {
                    _uploaded[key] = stamp;
                    continue;
                }

                // The trainer may still hold a file open for a moment: share it, and try again at the next read if it is busy.
                try
                {
                    await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    await blob.UploadAsync(stream, overwrite: true, ct);
                }
                catch (IOException)
                {
                    continue;
                }

                _uploaded[key] = stamp;
                _reads.TryRemove(key, out _);
                uploaded++;
            }

            if (uploaded > 0)
                logger.LogInformation("Archived {Count} file(s) of laptop run {RunId} to {Container}", uploaded, runId, container.Name);
            return uploaded;
        }
        catch (Exception ex) when (IsStoreProblem(ex))
        {
            logger.LogWarning(ex, "Could not archive laptop run {RunId}; it stays on this PC and is tried again at the next read", runId);
            return 0;
        }
        finally
        {
            _uploads.Release();
        }
    }

    /// <summary>Writes a small UTF-8 text/JSON file (e.g. <c>colab_status.json</c>) into the run archive and updates the read cache.</summary>
    public async Task<bool> WriteTextAsync(string runId, string file, string content, CancellationToken ct)
    {
        if (!IsRunFolderName(runId) || !ReadableFiles.Contains(file) || Container() is not { } container)
            return false;

        var key = $"{runId}/{file}";
        try
        {
            if (!_created)
            {
                await container.CreateIfNotExistsAsync(cancellationToken: ct);
                _created = true;
            }
            var bytes = System.Text.Encoding.UTF8.GetBytes(content);
            await container.GetBlobClient(key).UploadAsync(BinaryData.FromBytes(bytes), overwrite: true, ct);
            _reads[key] = (DateTimeOffset.UtcNow, bytes);
            return true;
        }
        catch (Exception ex) when (IsStoreProblem(ex))
        {
            logger.LogWarning(ex, "Could not write {File} of run {RunId} to the run archive", file, runId);
            return false;
        }
    }

    /// <summary>A file of an archived run, or null when it is not there (or the store cannot be read now).</summary>
    public async Task<byte[]?> ReadAsync(string runId, string file, CancellationToken ct, TimeSpan? maxAge = null)
    {
        if (!IsRunFolderName(runId) || !ReadableFiles.Contains(file) || Container() is not { } container)
            return null;

        var key = $"{runId}/{file}";
        var ttl = maxAge ?? ReadCacheFor;
        if (_reads.TryGetValue(key, out var hit) && DateTimeOffset.UtcNow - hit.At < ttl)
            return hit.Bytes;
        try
        {
            var bytes = (await container.GetBlobClient(key).DownloadContentAsync(ct)).Value.Content.ToArray();
            _reads[key] = (DateTimeOffset.UtcNow, bytes);
            return bytes;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            _reads[key] = (DateTimeOffset.UtcNow, null);
            return null;
        }
        catch (Exception ex) when (IsStoreProblem(ex))
        {
            logger.LogWarning(ex, "Could not read {File} of laptop run {RunId} from the run archive", file, runId);
            return null;
        }
    }

    /// <summary>When <paramref name="file"/> of an archived run was last written, or null when absent/unavailable.</summary>
    public async Task<DateTimeOffset?> GetLastModifiedAsync(string runId, string file, CancellationToken ct)
    {
        if (!IsRunFolderName(runId) || !ReadableFiles.Contains(file) || Container() is not { } container)
            return null;
        try
        {
            var props = (await container.GetBlobClient($"{runId}/{file}").GetPropertiesAsync(cancellationToken: ct)).Value;
            return props.LastModified;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
        catch (Exception ex) when (IsStoreProblem(ex))
        {
            logger.LogWarning(ex, "Could not stat {File} of archived run {RunId}", file, runId);
            return null;
        }
    }

    /// <summary>
    /// Generates a short-lived HTTPS container SAS (Create + Write) backed by a user delegation key so a cloud
    /// training VM (GCP Spot or Google Colab) can upload finished artifacts straight to <c>unite-runs/&lt;runId&gt;/</c>
    /// without the owner's laptop online. Never logs the SAS token.
    /// </summary>
    public async Task<(string ContainerUrl, string SasQuery)?> GenerateUploadSasAsync(TimeSpan validFor, CancellationToken ct)
    {
        if (Container() is not { } container || _service is null)
            return null;
        try
        {
            if (!_created)
            {
                await container.CreateIfNotExistsAsync(cancellationToken: ct);
                _created = true;
            }
            var now = DateTimeOffset.UtcNow;
            var key = (await _service.GetUserDelegationKeyAsync(now.AddMinutes(-5), now.Add(validFor), ct)).Value;
            var sas = new BlobSasBuilder
            {
                BlobContainerName = container.Name,
                Resource = "c",
                StartsOn = now.AddMinutes(-5),
                ExpiresOn = now.Add(validFor),
                Protocol = SasProtocol.Https,
            };
            sas.SetPermissions(BlobContainerSasPermissions.Create | BlobContainerSasPermissions.Write);
            return (container.Uri.ToString().TrimEnd('/'), sas.ToSasQueryParameters(key, container.AccountName).ToString());
        }
        catch (Exception ex) when (IsStoreProblem(ex))
        {
            logger.LogWarning(ex, "Could not generate an Azure Blob upload SAS for {Container}", container.Name);
            return null;
        }
    }

    /// <summary>
    /// Returns per-blob HTTPS read-only user delegation SAS links for the requested <paramref name="files"/> of
    /// <paramref name="runId"/> that exist in Azure Blob Storage, or null when empty/disabled/unavailable.
    /// </summary>
    public async Task<Dictionary<string, string>?> GetReadLinksAsync(
        string runId, IEnumerable<string> files, TimeSpan validFor, CancellationToken ct)
    {
        if (!IsRunFolderName(runId) || Container() is not { } container || _service is null)
            return null;
        try
        {
            var wanted = files.Where(f => ReadableFiles.Contains(f)).ToHashSet(StringComparer.Ordinal);
            if (wanted.Count == 0)
                return null;

            var prefix = $"{runId}/";
            var found = new List<(string File, string BlobName)>();
            await foreach (var item in container.GetBlobsAsync(BlobTraits.None, BlobStates.None, prefix, ct))
            {
                var rel = item.Name[prefix.Length..];
                if (wanted.Contains(rel))
                    found.Add((rel, item.Name));
            }
            if (found.Count == 0)
                return null;

            var now = DateTimeOffset.UtcNow;
            var key = (await _service.GetUserDelegationKeyAsync(now.AddMinutes(-5), now.Add(validFor), ct)).Value;
            var links = new Dictionary<string, string>(found.Count, StringComparer.Ordinal);
            foreach (var (file, blobName) in found)
            {
                var uri = container.GetBlobClient(blobName).Uri;
                var sas = new BlobSasBuilder
                {
                    BlobContainerName = container.Name,
                    BlobName = blobName,
                    Resource = "b",
                    StartsOn = now.AddMinutes(-5),
                    ExpiresOn = now.Add(validFor),
                    Protocol = SasProtocol.Https,
                };
                sas.SetPermissions(BlobSasPermissions.Read);
                links[file] = new BlobUriBuilder(uri) { Sas = sas.ToSasQueryParameters(key, container.AccountName) }.ToUri().ToString();
            }
            return links;
        }
        catch (Exception ex) when (IsStoreProblem(ex))
        {
            logger.LogWarning(ex, "Could not sign read links for archived run {RunId}", runId);
            return null;
        }
    }

    /// <summary>Deletes an archived run (Delete behaviour / Delete all); false when the store refused.</summary>
    public async Task<bool> DeleteAsync(string runId, CancellationToken ct)
    {
        if (!IsRunFolderName(runId) || Container() is not { } container)
            return true;
        try
        {
            await foreach (var item in container.GetBlobsAsync(BlobTraits.None, BlobStates.None, $"{runId}/", ct))
                await container.DeleteBlobIfExistsAsync(item.Name, DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: ct);
            Forget($"{runId}/");
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return true;
        }
        catch (Exception ex) when (IsStoreProblem(ex))
        {
            logger.LogWarning(ex, "Could not delete laptop run {RunId} from the run archive", runId);
            return false;
        }
    }

    /// <summary>Deletes every archived run (Delete all); false when the store refused.</summary>
    public async Task<bool> DeleteAllAsync(CancellationToken ct)
    {
        if (Container() is not { } container)
            return true;
        try
        {
            await foreach (var item in container.GetBlobsAsync(BlobTraits.None, BlobStates.None, null, ct))
                await container.DeleteBlobIfExistsAsync(item.Name, DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: ct);
            Forget("");
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return true;
        }
        catch (Exception ex) when (IsStoreProblem(ex))
        {
            logger.LogWarning(ex, "Could not empty the run archive");
            return false;
        }
    }

    /// <summary>A run id is one folder name: no separators, no dots-only parts.</summary>
    public static bool IsRunFolderName(string? runId) =>
        !string.IsNullOrWhiteSpace(runId) && runId.Length <= 128 && runId.Trim('.').Length > 0
        && runId.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    public void Dispose() => _uploads.Dispose();

    private static async Task<bool> StoredMatchesAsync(BlobClient blob, FileInfo info, CancellationToken ct)
    {
        try
        {
            var props = (await blob.GetPropertiesAsync(cancellationToken: ct)).Value;
            return props.ContentLength == info.Length && props.LastModified.UtcDateTime >= info.LastWriteTimeUtc;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return false;
        }
    }

    private void Forget(string prefix)
    {
        foreach (var key in _uploaded.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)))
            _uploaded.TryRemove(key, out _);
        foreach (var key in _reads.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)))
            _reads.TryRemove(key, out _);
    }

    private static bool IsStoreProblem(Exception ex) =>
        ex is RequestFailedException or Azure.Identity.AuthenticationFailedException or Azure.Identity.CredentialUnavailableException
            or HttpRequestException or AggregateException;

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
        var name = config["UniteRuns:Container"] is { Length: > 0 } c ? c : DefaultContainer;
        _service = new BlobServiceClient(uri, credential);
        return _container = _service.GetBlobContainerClient(name);
    }
}
