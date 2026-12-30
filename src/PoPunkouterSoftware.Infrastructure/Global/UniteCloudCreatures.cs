using System.Collections.Concurrent;
using System.Text.Json;
using Azure.Core;
using Azure.Storage.Blobs;
using Azure.Storage.Sas;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// The models made on the Azure site (owner, 2026-12-09): the UNITE tools service builds them and keeps them in the
/// blob store, never in git. Container <c>creatures</c> on <c>stpobrains</c>, one folder per model:
/// <c>&lt;id&gt;/files/…</c> (the package), <c>&lt;id&gt;/gallery/…</c> (turntable, browser runtime),
/// <c>&lt;id&gt;/unite.json</c> and <c>&lt;id&gt;/gallery.json</c> (its catalogue and gallery entries, written last).
/// </summary>
/// <remarks>
/// <see cref="GlobalDataStore"/> lays <see cref="Current"/> over the repo's catalogue, so Step 1, behaviours and the live
/// player list a cloud model like a built-in one. The site only reads here (Storage Blob Data Reader); the tools
/// service writes and deletes. The list is read at start-up, every few minutes, and right after a build or delete.
/// </remarks>
public sealed class UniteCloudCreatures(IConfiguration config, TokenCredential credential, ILogger<UniteCloudCreatures> logger)
    : IDisposable
{
    public const string DefaultContainer = "creatures";
    private const int MaxCachedFiles = 64;
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _refresh = new(1, 1);
    private readonly ConcurrentDictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private BlobServiceClient? _service;
    private BlobContainerClient? _container;
    private Snapshot _current = Snapshot.Empty;

    /// <summary>The cloud models last read; empty until the first read finishes or when the store is off.</summary>
    public Snapshot Current
    {
        get
        {
            if (IsEnabled && DateTimeOffset.UtcNow - _current.ReadAt > MaxAge)
                _ = RefreshAsync(CancellationToken.None);
            return _current;
        }
    }

    /// <summary>False when <c>UniteCreatures:Enabled</c> is false (tests, a PC without Azure access).</summary>
    public bool IsEnabled => !string.Equals(config["UniteCreatures:Enabled"], "false", StringComparison.OrdinalIgnoreCase);

    public sealed record Snapshot(
        IReadOnlyList<GlobalCreatureDto> Unite,
        IReadOnlyList<GlobalUniteGalleryCreatureDto> Gallery,
        DateTimeOffset ReadAt,
        string? Problem)
    {
        public static readonly Snapshot Empty = new([], [], DateTimeOffset.MinValue, null);

        public bool Has(string id) => Unite.Any(c => c.Id == id);
    }

    /// <summary>Replaces the list without reading the store (unit tests).</summary>
    internal void Use(Snapshot snapshot) => _current = snapshot;

    /// <summary>Re-reads the list now (after a build or delete). Never throws: a failed read keeps the last list.</summary>
    public async Task<Snapshot> RefreshAsync(CancellationToken ct)
    {
        if (!IsEnabled)
            return _current;
        if (!await _refresh.WaitAsync(0, ct))
            return _current;
        try
        {
            var unite = new List<GlobalCreatureDto>();
            var gallery = new List<GlobalUniteGalleryCreatureDto>();
            await foreach (var blob in Container().GetBlobsAsync(cancellationToken: ct))
            {
                var parts = blob.Name.Split('/');
                if (parts.Length != 2 || !BehaviourIds.IsValid(parts[0]))
                    continue;
                if (parts[1] == "unite.json" && await ReadAsync(blob.Name, GlobalJsonContext.Default.GlobalCreatureDto, ct) is { } c)
                {
                    c.Id = parts[0];
                    c.Cloud = true;
                    c.Files ??= [];
                    c.HeldOutside ??= [];
                    c.Skinned ??= [];
                    unite.Add(c);
                }
                else if (parts[1] == "gallery.json" && await ReadAsync(blob.Name, GlobalJsonContext.Default.GlobalUniteGalleryCreatureDto, ct) is { } g)
                {
                    g.Id = parts[0];
                    g.Cloud = true;
                    g.Files ??= [];
                    g.Brains ??= [];
                    g.Termination ??= new GlobalUniteTerminationDto();
                    gallery.Add(g);
                }
            }

            // A gallery entry counts only with its catalogue entry (written last by the tools service).
            var ids = unite.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            _current = new Snapshot(
                [.. unite.OrderBy(c => c.Id, StringComparer.Ordinal)],
                [.. gallery.Where(g => ids.Contains(g.Id)).OrderBy(g => g.Id, StringComparer.Ordinal)],
                DateTimeOffset.UtcNow,
                null);
            _files.Clear();
        }
        catch (Exception ex) when (ex is Azure.RequestFailedException or Azure.Identity.AuthenticationFailedException
                                       or Azure.Identity.CredentialUnavailableException or HttpRequestException)
        {
            logger.LogWarning(ex, "Could not read the cloud models from the blob store");
            _current = _current with { ReadAt = DateTimeOffset.UtcNow, Problem = "The cloud model store could not be read." };
        }
        finally
        {
            _refresh.Release();
        }
        return _current;
    }

    /// <summary>
    /// One file of a cloud model: <paramref name="area"/> is <c>files</c> (the package) or <c>gallery</c>; null when
    /// the model or file is not there. Paths are checked by the caller's route patterns and again here.
    /// </summary>
    public async Task<byte[]?> GetFileAsync(string id, string area, string path, CancellationToken ct)
    {
        if (!_current.Has(id))
            return null;
        return await GetOverlayFileAsync(id, area, path, ct);
    }

    /// <summary>
    /// Reads a file under <c>&lt;id&gt;/&lt;area&gt;/&lt;path&gt;</c> from <c>stpobrains/creatures</c> for either a cloud
    /// model or a built-in repo model with a cloud visual mesh overlay (<c>skin.glb</c>, <c>source.blend</c>, turntables).
    /// </summary>
    public async Task<byte[]?> GetOverlayFileAsync(string id, string area, string path, CancellationToken ct)
    {
        if (!IsEnabled || !BehaviourIds.IsValid(id) || area is not ("files" or "gallery")
            || path.Contains("..", StringComparison.Ordinal) || path.Contains('\\') || path.StartsWith('/'))
            return null;

        var name = $"{id}/{area}/{path}";
        if (_files.TryGetValue(name, out var hit))
            return hit;
        try
        {
            var bytes = (await Container().GetBlobClient(name).DownloadContentAsync(ct)).Value.Content.ToArray();
            if (_files.Count >= MaxCachedFiles)
                _files.Clear();
            _files[name] = bytes;
            return bytes;
        }
        catch (Azure.RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
        catch (Exception ex) when (ex is Azure.RequestFailedException or Azure.Identity.AuthenticationFailedException
                                       or Azure.Identity.CredentialUnavailableException or HttpRequestException)
        {
            logger.LogWarning(ex, "Could not read overlay file {Blob}", name);
            return null;
        }
    }

    private static readonly string[] VisualOverlayFiles = ["skin.glb", "source.blend", "skin_meta.json", "mesh_spec.json"];

    /// <summary>
    /// Uploads locally refined visual mesh files (<c>skin.glb</c>, <c>source.blend</c>, metadata, and gallery turntables)
    /// to <c>stpobrains/creatures/&lt;id&gt;/</c> so Azure and localhost share the same refined mesh.
    /// </summary>
    public async Task<bool> UploadMeshOverlayAsync(string id, string creatureDir, string? galleryDir, CancellationToken ct)
    {
        if (!IsEnabled || !BehaviourIds.IsValid(id) || !Directory.Exists(creatureDir))
            return false;
        try
        {
            var container = Container();
            var uploaded = 0;
            foreach (var rel in VisualOverlayFiles)
            {
                var full = Path.Combine(creatureDir, rel);
                if (!File.Exists(full))
                    continue;
                await using var stream = File.OpenRead(full);
                await container.GetBlobClient($"{id}/files/{rel}").UploadAsync(stream, overwrite: true, ct);
                uploaded++;
            }

            if (!string.IsNullOrWhiteSpace(galleryDir) && Directory.Exists(galleryDir))
            {
                string[] turntables = [$"{id}.gif", $"{id}.mesh.gif", $"{id}.webp", $"{id}.mesh.webp"];
                foreach (var rel in turntables)
                {
                    var full = Path.Combine(galleryDir, rel);
                    if (!File.Exists(full))
                        continue;
                    await using var stream = File.OpenRead(full);
                    await container.GetBlobClient($"{id}/gallery/{rel}").UploadAsync(stream, overwrite: true, ct);
                    uploaded++;
                }
            }

            InvalidateModelCache(id);
            return uploaded > 0;
        }
        catch (Exception ex) when (ex is Azure.RequestFailedException or Azure.Identity.AuthenticationFailedException
                                       or Azure.Identity.CredentialUnavailableException or HttpRequestException or IOException)
        {
            logger.LogWarning(ex, "Could not upload mesh overlay for {Id} to the cloud model store", id);
            return false;
        }
    }

    /// <summary>
    /// Downloads cloud-refined visual mesh files (<c>skin.glb</c>, <c>source.blend</c>, metadata) into a local creature
    /// folder so localhost edits or git commits build on top of the latest Azure refinement.
    /// </summary>
    public async Task<int> DownloadMeshOverlayAsync(string id, string creatureDir, CancellationToken ct)
    {
        if (!IsEnabled || !BehaviourIds.IsValid(id) || !Directory.Exists(creatureDir))
            return 0;
        var synced = 0;
        try
        {
            var container = Container();
            foreach (var rel in VisualOverlayFiles)
            {
                try
                {
                    var bytes = (await container.GetBlobClient($"{id}/files/{rel}").DownloadContentAsync(ct)).Value.Content.ToArray();
                    await File.WriteAllBytesAsync(Path.Combine(creatureDir, rel), bytes, ct);
                    synced++;
                }
                catch (Azure.RequestFailedException ex) when (ex.Status == 404)
                {
                    // Optional overlay file absent in blob store.
                }
            }
            InvalidateModelCache(id);
        }
        catch (Exception ex) when (ex is Azure.RequestFailedException or Azure.Identity.AuthenticationFailedException
                                       or Azure.Identity.CredentialUnavailableException or HttpRequestException or IOException)
        {
            logger.LogWarning(ex, "Could not download mesh overlay for {Id} from the cloud model store", id);
        }
        return synced;
    }

    public void InvalidateModelCache(string id)
    {
        var prefix = $"{id}/";
        foreach (var key in _files.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
                _files.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// True when at least one package file exists under <c>&lt;id&gt;/files/</c> in the cloud model store
    /// (including packages mirrored from a local PC build for immediate GCP Cloud training).
    /// </summary>
    public async Task<bool> HasPackageFilesAsync(string id, CancellationToken ct)
    {
        if (!IsEnabled || !BehaviourIds.IsValid(id))
            return false;
        try
        {
            var container = Container();
            var prefix = $"{id}/files/";
            await foreach (var _ in container.GetBlobsAsync(Azure.Storage.Blobs.Models.BlobTraits.None, Azure.Storage.Blobs.Models.BlobStates.None, prefix, ct))
                return true;
            return false;
        }
        catch (Exception ex) when (ex is Azure.RequestFailedException or Azure.Identity.AuthenticationFailedException
                                       or Azure.Identity.CredentialUnavailableException or HttpRequestException)
        {
            logger.LogWarning(ex, "Could not check mirrored files for model {Id}", id);
            return false;
        }
    }

    /// <summary>
    /// Best-effort mirror of a locally built model folder (<c>unite/creatures/&lt;id&gt;/</c>) to
    /// <c>stpobrains/creatures/&lt;id&gt;/files/</c> so GCP Cloud training VMs can download it immediately
    /// without waiting for a manual git commit and push.
    /// </summary>
    public async Task<bool> UploadLocalPackageAsync(string id, string creatureDir, CancellationToken ct)
    {
        if (!IsEnabled || !BehaviourIds.IsValid(id) || !Directory.Exists(creatureDir))
            return false;
        try
        {
            var container = Container();
            var uploaded = 0;
            foreach (var file in Directory.EnumerateFiles(creatureDir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(creatureDir, file).Replace('\\', '/');
                if (string.IsNullOrWhiteSpace(rel)
                    || rel.Split('/').Any(seg => seg.StartsWith('.'))
                    || rel.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Path.GetFileName(rel), "hardware.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                await using var stream = File.OpenRead(file);
                await container.GetBlobClient($"{id}/files/{rel}").UploadAsync(stream, overwrite: true, ct);
                uploaded++;
            }
            return uploaded > 0;
        }
        catch (Exception ex) when (ex is Azure.RequestFailedException or Azure.Identity.AuthenticationFailedException
                                       or Azure.Identity.CredentialUnavailableException or HttpRequestException or IOException)
        {
            logger.LogWarning(ex, "Could not mirror local model {Id} to the cloud model store", id);
            return false;
        }
    }

    /// <summary>
    /// Best-effort cleanup of mirrored local model blobs under <c>&lt;id&gt;/files/</c> in the cloud model store.
    /// </summary>
    public async Task<int> DeleteLocalPackageAsync(string id, CancellationToken ct)
    {
        if (!IsEnabled || !BehaviourIds.IsValid(id))
            return 0;
        try
        {
            var container = Container();
            var prefix = $"{id}/files/";
            var names = new List<string>();
            await foreach (var blob in container.GetBlobsAsync(Azure.Storage.Blobs.Models.BlobTraits.None, Azure.Storage.Blobs.Models.BlobStates.None, prefix, ct))
                names.Add(blob.Name);
            if (names.Count == 0)
                return 0;

            await Task.WhenAll(names.Select(name => container.GetBlobClient(name).DeleteIfExistsAsync(cancellationToken: ct)));
            return names.Count;
        }
        catch (Exception ex) when (ex is Azure.RequestFailedException or Azure.Identity.AuthenticationFailedException
                                       or Azure.Identity.CredentialUnavailableException or HttpRequestException)
        {
            logger.LogWarning(ex, "Could not clean up mirrored blobs for local model {Id}", id);
            return 0;
        }
    }

    /// <summary>
    /// The package of cloud model <paramref name="id"/> for a training VM to download beside its clone: each file as its
    /// path under the repo (<c>unite/creatures/&lt;id&gt;/…</c>) and a link. With <paramref name="sign"/> a link carries
    /// a read-only user delegation SAS for that one blob, valid for <paramref name="validFor"/>; without (dry runs) it is
    /// the plain blob URL. Null when the model has no files or the store cannot be read.
    /// </summary>
    public async Task<IReadOnlyList<TrainingPayloadBuilder.VmFile>?> FileLinksAsync(string id, bool sign, TimeSpan validFor, CancellationToken ct)
    {
        if (!IsEnabled || !BehaviourIds.IsValid(id))
            return null;
        try
        {
            var container = Container();
            var prefix = $"{id}/files/";
            var names = new List<string>();
            await foreach (var blob in container.GetBlobsAsync(Azure.Storage.Blobs.Models.BlobTraits.None, Azure.Storage.Blobs.Models.BlobStates.None, prefix, ct))
            {
                var rel = blob.Name[prefix.Length..];
                if (rel.Length > 0 && !rel.StartsWith('.') && !rel.Contains('\\') && !rel.Split('/').Any(p => p is "" or "." or ".."))
                    names.Add(blob.Name);
            }
            if (names.Count == 0)
                return null;

            var now = DateTimeOffset.UtcNow;
            var key = sign ? (await _service!.GetUserDelegationKeyAsync(now.AddMinutes(-5), now.Add(validFor), ct)).Value : null;
            var links = new List<TrainingPayloadBuilder.VmFile>(names.Count);
            foreach (var name in names)
            {
                var uri = container.GetBlobClient(name).Uri;
                if (key is not null)
                {
                    var sas = new BlobSasBuilder
                    {
                        BlobContainerName = container.Name,
                        BlobName = name,
                        Resource = "b",
                        StartsOn = now.AddMinutes(-5),
                        ExpiresOn = now.Add(validFor),
                        Protocol = SasProtocol.Https,
                    };
                    sas.SetPermissions(BlobSasPermissions.Read);
                    uri = new BlobUriBuilder(uri) { Sas = sas.ToSasQueryParameters(key, container.AccountName) }.ToUri();
                }
                links.Add(new TrainingPayloadBuilder.VmFile($"unite/creatures/{id}/{name[prefix.Length..]}", uri.ToString()));
            }
            return links;
        }
        catch (Exception ex) when (ex is Azure.RequestFailedException or Azure.Identity.AuthenticationFailedException
                                       or Azure.Identity.CredentialUnavailableException or HttpRequestException)
        {
            logger.LogWarning(ex, "Could not sign the files of cloud model {Id} for a training VM", id);
            return null;
        }
    }

    private async Task<T?> ReadAsync<T>(string name, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, CancellationToken ct)
        where T : class
    {
        try
        {
            var content = (await Container().GetBlobClient(name).DownloadContentAsync(ct)).Value.Content;
            return JsonSerializer.Deserialize(content.ToStream(), type);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Skipped the unreadable cloud model entry {Blob}", name);
            return null;
        }
        catch (Azure.RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public void Dispose() => _refresh.Dispose();

    private BlobContainerClient Container()
    {
        if (_container is not null)
            return _container;
        var uri = config["UniteCreatures:BlobServiceUri"] is { Length: > 0 } u ? u : UniteBrainStore.DefaultServiceUri;
        var name = config["UniteCreatures:Container"] is { Length: > 0 } n ? n : DefaultContainer;
        _service = new BlobServiceClient(new Uri(uri), credential);
        return _container = _service.GetBlobContainerClient(name);
    }
}
