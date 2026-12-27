using System.Text.Json.Nodes;
using Azure;
using Azure.Core;
using Azure.Identity;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Mirrors <c>scripts/global/.local/unite_factory/status.json</c>, <c>controls.json</c>, and <c>priorities.json</c>
/// with Azure Blob Storage (<c>unite-runs/_factory/*</c>) so <c>/global/factory</c> shows live progress and accepts
/// owner switches, answers, compute options, and queue order from the hosted Azure site.
/// Off when <c>AzureBlobStorage:Endpoint</c> is blank or a local emulator (tests).
/// </summary>
public sealed class UniteFactoryCloudStore(IConfiguration config, TokenCredential credential, ILogger<UniteFactoryCloudStore> logger) : IDisposable
{
    public const string BlobName = "_factory/status.json";
    public const string ControlsBlobName = "_factory/controls.json";
    public const string PrioritiesBlobName = "_factory/priorities.json";
    public const string RequestsBlobName = "_factory/requests.json";
    public const string CheckRequestBlobName = "_factory/check_request.json";
    public const string BenchmarkRequestBlobName = "_factory/benchmark_request.json";
    public const string BenchmarkHistoryBlobName = "_factory/benchmark_history.json";

    private static readonly TimeSpan ReadCacheFor = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ControlCacheFor = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LocalSyncInterval = TimeSpan.FromSeconds(30);
    private static readonly System.Text.Json.JsonSerializerOptions BenchmarkJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private BlobContainerClient? _container;
    private bool _created;
    private (DateTime WrittenUtc, long Length) _lastPublished;
    private (DateTimeOffset At, FactoryStatusDto? Status) _cached;
    private (DateTimeOffset At, string? RawJson) _controlsCached;
    private (DateTimeOffset At, string? RawJson) _prioritiesCached;
    private (DateTimeOffset At, string? RawJson) _requestsCached;
    private (DateTimeOffset At, DateTimeOffset? RequestedAt) _checkCached;
    private (DateTimeOffset At, string? RawJson) _benchmarkRequestCached;
    private (DateTimeOffset At, string? RawJson) _benchmarkHistoryCached;
    private DateTimeOffset _lastLocalSyncUtc;
    private DateTimeOffset _lastHandledCheckUtc;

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

    /// <summary>Reads <c>_factory/controls.json</c> from Azure Blob Storage (15s cache), returning a fresh cloned object or null.</summary>
    public async Task<JsonObject?> ReadControlsAsync(CancellationToken ct)
    {
        if (Container() is not { } container)
            return null;
        if (_controlsCached.At != default && DateTimeOffset.UtcNow - _controlsCached.At < ControlCacheFor)
            return _controlsCached.RawJson is null ? null : FactoryControls.ParseNode(_controlsCached.RawJson);

        try
        {
            var content = (await container.GetBlobClient(ControlsBlobName).DownloadContentAsync(ct)).Value.Content.ToString();
            _controlsCached = (DateTimeOffset.UtcNow, content);
            return FactoryControls.ParseNode(content);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            _controlsCached = (DateTimeOffset.UtcNow, null);
            return null;
        }
        catch (Exception ex) when (ex is RequestFailedException or AuthenticationFailedException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Could not read factory controls from Azure Blob Storage");
            return _controlsCached.RawJson is null ? null : FactoryControls.ParseNode(_controlsCached.RawJson);
        }
    }

    /// <summary>Downloads <c>_factory/controls.json</c>, applies <paramref name="mutate"/>, and uploads it back. Aborts on transient read failures.</summary>
    public async Task<(bool Ok, JsonObject? Node, string? Error)> UpdateControlsAsync(Action<JsonObject> mutate, CancellationToken ct)
    {
        if (Container() is not { } container)
            return (false, null, "Azure Blob Storage is not configured.");

        await _syncLock.WaitAsync(ct);
        try
        {
            var (readOk, raw) = await DownloadTextAsync(container, ControlsBlobName, ct);
            if (!readOk)
                return (false, null, "Could not reach Azure Blob Storage to load current factory switches.");

            var node = raw is null ? new JsonObject() : FactoryControls.ParseNode(raw);
            mutate(node);
            var serialized = FactoryControls.Serialize(node);

            await EnsureContainerAsync(container, ct);
            await container.GetBlobClient(ControlsBlobName).UploadAsync(BinaryData.FromString(serialized), overwrite: true, ct);
            _controlsCached = (DateTimeOffset.UtcNow, serialized);
            return (true, node, null);
        }
        catch (Exception ex) when (ex is RequestFailedException or AuthenticationFailedException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Could not update factory controls in Azure Blob Storage");
            return (false, null, "Could not save factory switches to Azure Blob Storage.");
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>Reads <c>_factory/priorities.json</c> from Azure Blob Storage (15s cache).</summary>
    public async Task<(FactoryPrioritiesDto? Priorities, Dictionary<string, string> Labels)> ReadPrioritiesAsync(CancellationToken ct)
    {
        if (Container() is not { } container)
            return (null, new Dictionary<string, string>(StringComparer.Ordinal));
        if (_prioritiesCached.At != default && DateTimeOffset.UtcNow - _prioritiesCached.At < ControlCacheFor)
            return FactoryPriorities.ParseWithLabels(_prioritiesCached.RawJson);

        try
        {
            var content = (await container.GetBlobClient(PrioritiesBlobName).DownloadContentAsync(ct)).Value.Content.ToString();
            _prioritiesCached = (DateTimeOffset.UtcNow, content);
            return FactoryPriorities.ParseWithLabels(content);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            _prioritiesCached = (DateTimeOffset.UtcNow, null);
            return (null, new Dictionary<string, string>(StringComparer.Ordinal));
        }
        catch (Exception ex) when (ex is RequestFailedException or AuthenticationFailedException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Could not read factory priorities from Azure Blob Storage");
            return FactoryPriorities.ParseWithLabels(_prioritiesCached.RawJson);
        }
    }

    /// <summary>Uploads <c>_factory/priorities.json</c> to Azure Blob Storage (empty order is stored as a timestamped reset tombstone).</summary>
    public async Task<(bool Ok, FactoryPrioritiesDto? Saved, string? Error)> SavePrioritiesAsync(
        IReadOnlyList<string> order, DateTimeOffset now, IReadOnlyDictionary<string, string>? labels, CancellationToken ct)
    {
        if (Container() is not { } container)
            return (false, null, "Azure Blob Storage is not configured.");

        await _syncLock.WaitAsync(ct);
        try
        {
            var serialized = FactoryPriorities.Serialize(order, now, labels);
            await EnsureContainerAsync(container, ct);
            await container.GetBlobClient(PrioritiesBlobName).UploadAsync(BinaryData.FromString(serialized), overwrite: true, ct);
            _prioritiesCached = (DateTimeOffset.UtcNow, serialized);
            var saved = order.Count == 0 ? null : new FactoryPrioritiesDto { Order = [.. order], UpdatedAt = now };
            return (true, saved, null);
        }
        catch (Exception ex) when (ex is RequestFailedException or AuthenticationFailedException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Could not save factory priorities to Azure Blob Storage");
            return (false, null, "Could not save the order to Azure Blob Storage.");
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>Best-effort merge and publish of local <c>controls.json</c> after a local PC mutation.</summary>
    public async Task<bool> PublishControlsAsync(string repoRoot, CancellationToken ct)
    {
        if (Container() is not { } container)
            return false;

        await _syncLock.WaitAsync(ct);
        try
        {
            var (readOk, remoteRaw) = await DownloadTextAsync(container, ControlsBlobName, ct);
            if (!readOk)
                return false;

            var localNode = FactoryControls.ReadNode(repoRoot);
            var remoteNode = remoteRaw is null ? new JsonObject() : FactoryControls.ParseNode(remoteRaw);
            var merged = FactoryControls.Merge(localNode, remoteNode);

            if (!JsonNode.DeepEquals(merged, localNode))
                FactoryControls.SaveNode(repoRoot, merged);

            var serialized = FactoryControls.Serialize(merged);
            await EnsureContainerAsync(container, ct);
            await container.GetBlobClient(ControlsBlobName).UploadAsync(BinaryData.FromString(serialized), overwrite: true, ct);
            _controlsCached = (DateTimeOffset.UtcNow, serialized);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RequestFailedException or AuthenticationFailedException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Could not publish factory controls to Azure Blob Storage");
            return false;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>Best-effort upload of local <c>priorities.json</c> (or a reset tombstone when deleted locally) to Azure Blob Storage.</summary>
    public async Task<bool> PublishPrioritiesAsync(string repoRoot, DateTimeOffset now, CancellationToken ct)
    {
        if (Container() is not { } container)
            return false;

        await _syncLock.WaitAsync(ct);
        try
        {
            var path = Path.Combine(repoRoot, "scripts", "global", ".local", "unite_factory", FactoryPriorities.FileName);
            var serialized = File.Exists(path)
                ? await File.ReadAllTextAsync(path, ct)
                : FactoryPriorities.Serialize([], now);

            await EnsureContainerAsync(container, ct);
            await container.GetBlobClient(PrioritiesBlobName).UploadAsync(BinaryData.FromString(serialized), overwrite: true, ct);
            _prioritiesCached = (DateTimeOffset.UtcNow, serialized);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RequestFailedException or AuthenticationFailedException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Could not publish factory priorities to Azure Blob Storage");
            return false;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>Reads <c>_factory/requests.json</c> from Azure Blob Storage (15s cache).</summary>
    public async Task<JsonArray?> ReadRequestsAsync(CancellationToken ct)
    {
        if (Container() is not { } container)
            return null;
        if (_requestsCached.At != default && DateTimeOffset.UtcNow - _requestsCached.At < ControlCacheFor)
            return ParseRequestsArray(_requestsCached.RawJson);

        try
        {
            var content = (await container.GetBlobClient(RequestsBlobName).DownloadContentAsync(ct)).Value.Content.ToString();
            _requestsCached = (DateTimeOffset.UtcNow, content);
            return ParseRequestsArray(content);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            _requestsCached = (DateTimeOffset.UtcNow, null);
            return null;
        }
        catch (Exception ex) when (ex is RequestFailedException or AuthenticationFailedException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Could not read factory requests from Azure Blob Storage");
            return ParseRequestsArray(_requestsCached.RawJson);
        }
    }

    /// <summary>Appends a validated request to <c>_factory/requests.json</c> in Azure Blob Storage.</summary>
    public async Task<(bool Ok, string? Id, Dictionary<string, string[]> ValidationErrors, JsonArray? Requests, string? Error)> AddRequestAsync(
        FactoryAddRequestDto? input, IReadOnlyCollection<string> existingStatusIds, DateTimeOffset now, CancellationToken ct)
    {
        if (Container() is not { } container)
            return (false, null, [], null, "Azure Blob Storage is not configured.");

        await _syncLock.WaitAsync(ct);
        try
        {
            var (readOk, raw) = await DownloadTextAsync(container, RequestsBlobName, ct);
            if (!readOk)
                return (false, null, [], null, "Could not reach Azure Blob Storage to load existing requests.");

            var root = raw is null ? new JsonObject() : FactoryControls.ParseNode(raw);
            var list = root["requests"] as JsonArray ?? [];
            var existingIds = new HashSet<string>(existingStatusIds, StringComparer.Ordinal);
            foreach (var item in list.OfType<JsonObject>())
            {
                if (item["id"] is JsonValue v && v.TryGetValue<string>(out var existingId) && !string.IsNullOrEmpty(existingId))
                    existingIds.Add(existingId);
            }

            var (entry, id, errors) = FactoryCharter.BuildRequestEntry(input, existingIds, now);
            if (errors.Count > 0 || entry is null)
                return (false, null, errors, null, null);

            list.Add(entry);
            root["requests"] = list;
            var serialized = FactoryControls.Serialize(root);

            await EnsureContainerAsync(container, ct);
            await container.GetBlobClient(RequestsBlobName).UploadAsync(BinaryData.FromString(serialized), overwrite: true, ct);
            _requestsCached = (DateTimeOffset.UtcNow, serialized);
            return (true, id, [], list.DeepClone().AsArray(), null);
        }
        catch (Exception ex) when (ex is RequestFailedException or AuthenticationFailedException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Could not save factory request to Azure Blob Storage");
            return (false, null, [], null, "Could not save the request to Azure Blob Storage.");
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>Removes a request by <paramref name="id"/> from <c>_factory/requests.json</c> in Azure Blob Storage.</summary>
    public async Task<(bool Ok, bool Removed, JsonArray? Requests, string? Error)> RemoveRequestAsync(string id, CancellationToken ct)
    {
        if (Container() is not { } container)
            return (false, false, null, "Azure Blob Storage is not configured.");

        await _syncLock.WaitAsync(ct);
        try
        {
            var (readOk, raw) = await DownloadTextAsync(container, RequestsBlobName, ct);
            if (!readOk)
                return (false, false, null, "Could not reach Azure Blob Storage to load existing requests.");
            if (raw is null)
                return (true, false, null, null);

            var root = FactoryControls.ParseNode(raw);
            if (root["requests"] is not JsonArray list)
                return (true, false, null, null);

            var removed = false;
            for (var i = list.Count - 1; i >= 0; i--)
            {
                if (list[i] is JsonObject o && o["id"] is JsonValue v
                    && string.Equals(v.TryGetValue<string>(out var rid) ? rid : null, id, StringComparison.Ordinal))
                {
                    list.RemoveAt(i);
                    removed = true;
                }
            }

            if (!removed)
                return (true, false, list.DeepClone().AsArray(), null);

            var serialized = FactoryControls.Serialize(root);
            await EnsureContainerAsync(container, ct);
            await container.GetBlobClient(RequestsBlobName).UploadAsync(BinaryData.FromString(serialized), overwrite: true, ct);
            _requestsCached = (DateTimeOffset.UtcNow, serialized);
            return (true, true, list.DeepClone().AsArray(), null);
        }
        catch (Exception ex) when (ex is RequestFailedException or AuthenticationFailedException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Could not remove factory request from Azure Blob Storage");
            return (false, false, null, "Could not remove the request from Azure Blob Storage.");
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>Reads <c>_factory/check_request.json</c> from Azure Blob Storage (15s cache).</summary>
    public async Task<DateTimeOffset?> ReadCheckRequestAsync(CancellationToken ct)
    {
        if (Container() is not { } container)
            return null;
        if (_checkCached.At != default && DateTimeOffset.UtcNow - _checkCached.At < ControlCacheFor)
            return _checkCached.RequestedAt;

        try
        {
            var content = (await container.GetBlobClient(CheckRequestBlobName).DownloadContentAsync(ct)).Value.Content.ToString();
            var parsed = ParseCheckRequestedAt(content);
            _checkCached = (DateTimeOffset.UtcNow, parsed);
            return parsed;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            _checkCached = (DateTimeOffset.UtcNow, null);
            return null;
        }
        catch (Exception ex) when (ex is RequestFailedException or AuthenticationFailedException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Could not read factory check signal from Azure Blob Storage");
            return _checkCached.RequestedAt;
        }
    }

    /// <summary>Writes a timestamped check signal to <c>_factory/check_request.json</c> for the PC's factory to pick up.</summary>
    public async Task<(bool Ok, string? Error)> RequestCheckAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (Container() is not { } container)
            return (false, "Azure Blob Storage is not configured.");

        await _syncLock.WaitAsync(ct);
        try
        {
            var payload = new JsonObject
            {
                ["requested_at"] = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
                ["by"] = "owner",
            };
            var serialized = FactoryControls.Serialize(payload);
            await EnsureContainerAsync(container, ct);
            await container.GetBlobClient(CheckRequestBlobName).UploadAsync(BinaryData.FromString(serialized), overwrite: true, ct);
            _checkCached = (DateTimeOffset.UtcNow, now);
            return (true, null);
        }
        catch (Exception ex) when (ex is RequestFailedException or AuthenticationFailedException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Could not write factory check signal to Azure Blob Storage");
            return (false, "Could not request a factory check in Azure Blob Storage.");
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>Reads <c>_factory/benchmark_request.json</c> from Azure Blob Storage (15s cache unless <paramref name="force"/>).</summary>
    public async Task<string?> ReadBenchmarkRequestAsync(CancellationToken ct, bool force = false)
    {
        if (Container() is not { } container)
            return null;
        if (!force && _benchmarkRequestCached.At != default && DateTimeOffset.UtcNow - _benchmarkRequestCached.At < ControlCacheFor)
            return _benchmarkRequestCached.RawJson;

        try
        {
            var content = (await container.GetBlobClient(BenchmarkRequestBlobName).DownloadContentAsync(ct)).Value.Content.ToString();
            _benchmarkRequestCached = (DateTimeOffset.UtcNow, content);
            return content;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            _benchmarkRequestCached = (DateTimeOffset.UtcNow, null);
            return null;
        }
        catch (Exception ex) when (ex is RequestFailedException or AuthenticationFailedException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Could not read benchmark request from Azure Blob Storage");
            return _benchmarkRequestCached.RawJson;
        }
    }

    /// <summary>Uploads a queued benchmark request JSON payload to <c>_factory/benchmark_request.json</c>.</summary>
    public async Task<(bool Ok, string? Error)> SaveBenchmarkRequestAsync(string json, CancellationToken ct)
    {
        if (Container() is not { } container)
            return (false, "Azure Blob Storage is not configured.");

        await _syncLock.WaitAsync(ct);
        try
        {
            await EnsureContainerAsync(container, ct);
            await container.GetBlobClient(BenchmarkRequestBlobName).UploadAsync(BinaryData.FromString(json), overwrite: true, ct);
            _benchmarkRequestCached = (DateTimeOffset.UtcNow, json);
            return (true, null);
        }
        catch (Exception ex) when (ex is RequestFailedException or AuthenticationFailedException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Could not write benchmark request to Azure Blob Storage");
            return (false, "Could not queue the benchmark in Azure Blob Storage.");
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>Reads <c>_factory/benchmark_history.json</c> from Azure Blob Storage (15s cache unless <paramref name="force"/>).</summary>
    public async Task<List<BenchmarkResultDto>?> ReadBenchmarkHistoryAsync(CancellationToken ct, bool force = false)
    {
        if (Container() is not { } container)
            return null;
        string? raw;
        if (!force && _benchmarkHistoryCached.At != default && DateTimeOffset.UtcNow - _benchmarkHistoryCached.At < ControlCacheFor)
        {
            raw = _benchmarkHistoryCached.RawJson;
        }
        else
        {
            try
            {
                raw = (await container.GetBlobClient(BenchmarkHistoryBlobName).DownloadContentAsync(ct)).Value.Content.ToString();
                _benchmarkHistoryCached = (DateTimeOffset.UtcNow, raw);
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                _benchmarkHistoryCached = (DateTimeOffset.UtcNow, null);
                return null;
            }
            catch (Exception ex) when (ex is RequestFailedException or AuthenticationFailedException or HttpRequestException or TaskCanceledException)
            {
                logger.LogWarning(ex, "Could not read benchmark history from Azure Blob Storage");
                return null;
            }
        }

        if (string.IsNullOrWhiteSpace(raw))
            return [];
        try
        {
            var items = System.Text.Json.JsonSerializer.Deserialize<List<BenchmarkResultDto>>(raw, BenchmarkJson);
            return items?.OrderByDescending(r => r.RecordedAt).ToList() ?? [];
        }
        catch (System.Text.Json.JsonException ex)
        {
            logger.LogWarning(ex, "Could not parse benchmark history from Azure Blob Storage");
            return null;
        }
    }

    /// <summary>Uploads benchmark history to <c>_factory/benchmark_history.json</c> in Azure Blob Storage.</summary>
    public async Task<bool> SaveBenchmarkHistoryAsync(IReadOnlyList<BenchmarkResultDto> items, CancellationToken ct)
    {
        if (Container() is not { } container)
            return false;

        await _syncLock.WaitAsync(ct);
        try
        {
            var serialized = System.Text.Json.JsonSerializer.Serialize(items, BenchmarkJson);
            await EnsureContainerAsync(container, ct);
            await container.GetBlobClient(BenchmarkHistoryBlobName).UploadAsync(BinaryData.FromString(serialized), overwrite: true, ct);
            _benchmarkHistoryCached = (DateTimeOffset.UtcNow, serialized);
            return true;
        }
        catch (Exception ex) when (ex is RequestFailedException or AuthenticationFailedException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Could not write benchmark history to Azure Blob Storage");
            return false;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>Throttled (30s) bidirectional sync of <c>controls.json</c>, <c>priorities.json</c>, requests, and check signals when running on the owner's PC.</summary>
    public async Task SyncFromCloudIfDueAsync(string repoRoot, CancellationToken ct, Action? onCheckRequested = null)
    {
        if (Container() is not { } container)
            return;
        var now = DateTimeOffset.UtcNow;
        if (_lastLocalSyncUtc != default && now - _lastLocalSyncUtc < LocalSyncInterval)
            return;
        if (!await _syncLock.WaitAsync(0, ct))
            return;
        var triggerCheck = false;
        try
        {
            now = DateTimeOffset.UtcNow;
            if (_lastLocalSyncUtc != default && now - _lastLocalSyncUtc < LocalSyncInterval)
                return;
            _lastLocalSyncUtc = now;

            var (controlsOk, remoteControlsRaw) = await DownloadTextAsync(container, ControlsBlobName, ct);
            if (controlsOk)
            {
                var localPath = Path.Combine(repoRoot, "scripts", "global", ".local", "unite_factory", FactoryControls.FileName);
                var localExists = File.Exists(localPath);
                var localNode = FactoryControls.ReadNode(repoRoot);
                var remoteNode = remoteControlsRaw is null ? new JsonObject() : FactoryControls.ParseNode(remoteControlsRaw);
                var merged = FactoryControls.Merge(localNode, remoteNode);

                if (remoteControlsRaw is null)
                {
                    if (localExists)
                    {
                        var serialized = FactoryControls.Serialize(localNode);
                        await EnsureContainerAsync(container, ct);
                        await container.GetBlobClient(ControlsBlobName).UploadAsync(BinaryData.FromString(serialized), overwrite: true, ct);
                        _controlsCached = (now, serialized);
                    }
                }
                else
                {
                    if (!JsonNode.DeepEquals(merged, localNode))
                        FactoryControls.SaveNode(repoRoot, merged);
                    if (!JsonNode.DeepEquals(merged, remoteNode))
                    {
                        var serialized = FactoryControls.Serialize(merged);
                        await EnsureContainerAsync(container, ct);
                        await container.GetBlobClient(ControlsBlobName).UploadAsync(BinaryData.FromString(serialized), overwrite: true, ct);
                        _controlsCached = (now, serialized);
                    }
                    else
                    {
                        _controlsCached = (now, remoteControlsRaw);
                    }
                }
            }

            var (prioOk, remotePrioRaw) = await DownloadTextAsync(container, PrioritiesBlobName, ct);
            if (prioOk)
            {
                var prioPath = Path.Combine(repoRoot, "scripts", "global", ".local", "unite_factory", FactoryPriorities.FileName);
                var localExists = File.Exists(prioPath);
                var localRaw = localExists ? await File.ReadAllTextAsync(prioPath, ct) : null;
                var localTs = FactoryPriorities.ReadUpdatedAt(localRaw) ?? DateTimeOffset.MinValue;
                var remoteTs = FactoryPriorities.ReadUpdatedAt(remotePrioRaw) ?? DateTimeOffset.MinValue;

                if (remotePrioRaw is not null && remoteTs > localTs)
                {
                    var (dto, labels) = FactoryPriorities.ParseWithLabels(remotePrioRaw);
                    if (dto is null)
                        File.Delete(prioPath);
                    else
                        FactoryPriorities.Save(repoRoot, dto.Order, remoteTs, labels);
                    _prioritiesCached = (now, remotePrioRaw);
                }
                else if (localExists && localRaw is not null && (remotePrioRaw is null || localTs > remoteTs))
                {
                    await EnsureContainerAsync(container, ct);
                    await container.GetBlobClient(PrioritiesBlobName).UploadAsync(BinaryData.FromString(localRaw), overwrite: true, ct);
                    _prioritiesCached = (now, localRaw);
                }
            }

            var (reqOk, remoteReqRaw) = await DownloadTextAsync(container, RequestsBlobName, ct);
            if (reqOk)
            {
                _requestsCached = (now, remoteReqRaw);
                if (ParseRequestsArray(remoteReqRaw) is { Count: > 0 } cloudReqs)
                    FactoryCharter.ImportRequests(repoRoot, cloudReqs);
            }

            if (onCheckRequested is not null)
            {
                var (checkOk, checkRaw) = await DownloadTextAsync(container, CheckRequestBlobName, ct);
                if (checkOk && ParseCheckRequestedAt(checkRaw) is { } requestedAt)
                {
                    _checkCached = (now, requestedAt);
                    var lastCycleAt = FactoryStatusReader.ReadFile(repoRoot).Factory.LastCycleAt;
                    if (requestedAt > _lastHandledCheckUtc
                        && (lastCycleAt is null || requestedAt > lastCycleAt)
                        && now - requestedAt < TimeSpan.FromMinutes(30))
                    {
                        _lastHandledCheckUtc = requestedAt;
                        triggerCheck = true;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RequestFailedException or AuthenticationFailedException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Could not sync factory switches from Azure Blob Storage");
        }
        finally
        {
            _syncLock.Release();
        }

        if (triggerCheck)
            onCheckRequested?.Invoke();
    }

    private static JsonArray? ParseRequestsArray(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var root = FactoryControls.ParseNode(raw);
        return root["requests"] is JsonArray arr ? arr.DeepClone().AsArray() : null;
    }

    private static DateTimeOffset? ParseCheckRequestedAt(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var root = FactoryControls.ParseNode(raw);
        return root["requested_at"] is JsonValue v
            && v.TryGetValue<string>(out var s)
            && DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var parsed)
            ? parsed
            : null;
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
            await EnsureContainerAsync(container, ct);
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

    private async Task EnsureContainerAsync(BlobContainerClient container, CancellationToken ct)
    {
        if (!_created)
        {
            await container.CreateIfNotExistsAsync(cancellationToken: ct);
            _created = true;
        }
    }

    private async Task<(bool Ok, string? Content)> DownloadTextAsync(BlobContainerClient container, string blobName, CancellationToken ct)
    {
        try
        {
            var content = (await container.GetBlobClient(blobName).DownloadContentAsync(ct)).Value.Content.ToString();
            return (true, content);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return (true, null);
        }
        catch (Exception ex) when (ex is RequestFailedException or AuthenticationFailedException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Could not download {Blob} from Azure Blob Storage", blobName);
            return (false, null);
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
