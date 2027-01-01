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
/// Stores Software Factory operational state (<c>controls</c>, <c>priorities</c>, <c>requests</c>,
/// <c>check_request</c>, <c>attempt_resets</c>) in Azure Table Storage (<c>UniteBehaviours</c>,
/// <c>PartitionKey="_factory"</c>) as the shared source of truth for both localhost and the live Azure site,
/// mirrored to Azure Blob Storage (<c>unite-runs/_factory/*</c>) alongside the larger <c>status.json</c> snapshot.
/// Off when <c>AzureBlobStorage:Endpoint</c> is blank or a local emulator (tests).
/// </summary>
public sealed class UniteFactoryCloudStore(
    IConfiguration config,
    TokenCredential credential,
    UniteBehaviourStore behaviourStore,
    ILogger<UniteFactoryCloudStore> logger) : IDisposable
{
    public const string BlobName = "_factory/status.json";
    public const string ControlsBlobName = "_factory/controls.json";
    public const string PrioritiesBlobName = "_factory/priorities.json";
    public const string RequestsBlobName = "_factory/requests.json";
    public const string CheckRequestBlobName = "_factory/check_request.json";
    public const string AttemptResetsBlobName = "_factory/attempt_resets.json";

    public const string ControlsRowKey = "controls";
    public const string PrioritiesRowKey = "priorities";
    public const string RequestsRowKey = "requests";
    public const string CheckRequestRowKey = "check_request";
    public const string AttemptResetsRowKey = "attempt_resets";

    private static readonly TimeSpan ReadCacheFor = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ControlCacheFor = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LocalSyncInterval = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private BlobContainerClient? _container;
    private bool _created;
    private (DateTime WrittenUtc, long Length) _lastPublished;
    private (DateTimeOffset At, FactoryStatusDto? Status) _cached;
    private (DateTimeOffset At, string? RawJson) _controlsCached;
    private (DateTimeOffset At, string? RawJson) _prioritiesCached;
    private (DateTimeOffset At, string? RawJson) _requestsCached;
    private (DateTimeOffset At, DateTimeOffset? RequestedAt) _checkCached;
    private (DateTimeOffset At, string? RawJson) _attemptResetsCached;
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

    /// <summary>Reads factory controls from Azure Table Storage (<c>_factory/controls</c>, Blob fallback; 15s cache).</summary>
    public async Task<JsonObject?> ReadControlsAsync(CancellationToken ct)
    {
        if (!IsEnabled)
            return null;
        if (_controlsCached.At != default && DateTimeOffset.UtcNow - _controlsCached.At < ControlCacheFor)
            return _controlsCached.RawJson is null ? null : FactoryControls.ParseNode(_controlsCached.RawJson);

        var (ok, content) = await ReadDocAsync(ControlsRowKey, ControlsBlobName, ct);
        if (!ok)
            return _controlsCached.RawJson is null ? null : FactoryControls.ParseNode(_controlsCached.RawJson);
        _controlsCached = (DateTimeOffset.UtcNow, content);
        return content is null ? null : FactoryControls.ParseNode(content);
    }

    /// <summary>Loads factory controls, applies <paramref name="mutate"/>, and saves to Azure Table Storage (mirrored to Blob).</summary>
    public async Task<(bool Ok, JsonObject? Node, string? Error)> UpdateControlsAsync(Action<JsonObject> mutate, CancellationToken ct)
    {
        if (!IsEnabled)
            return (false, null, "Azure storage is not configured.");

        await _syncLock.WaitAsync(ct);
        try
        {
            var (readOk, raw) = await ReadDocAsync(ControlsRowKey, ControlsBlobName, ct);
            if (!readOk)
                return (false, null, "Could not reach Azure storage to load current factory switches.");

            var node = raw is null ? new JsonObject() : FactoryControls.ParseNode(raw);
            mutate(node);
            var serialized = FactoryControls.Serialize(node);

            if (!await WriteDocAsync(ControlsRowKey, ControlsBlobName, serialized, DateTimeOffset.UtcNow, ct))
                return (false, null, "Could not save factory switches to Azure storage.");
            _controlsCached = (DateTimeOffset.UtcNow, serialized);
            return (true, node, null);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>Reads factory priorities from Azure Table Storage (<c>_factory/priorities</c>, Blob fallback; 15s cache).</summary>
    public async Task<(FactoryPrioritiesDto? Priorities, Dictionary<string, string> Labels)> ReadPrioritiesAsync(CancellationToken ct)
    {
        if (!IsEnabled)
            return (null, new Dictionary<string, string>(StringComparer.Ordinal));
        if (_prioritiesCached.At != default && DateTimeOffset.UtcNow - _prioritiesCached.At < ControlCacheFor)
            return FactoryPriorities.ParseWithLabels(_prioritiesCached.RawJson);

        var (ok, content) = await ReadDocAsync(PrioritiesRowKey, PrioritiesBlobName, ct);
        if (!ok)
            return FactoryPriorities.ParseWithLabels(_prioritiesCached.RawJson);
        _prioritiesCached = (DateTimeOffset.UtcNow, content);
        return FactoryPriorities.ParseWithLabels(content);
    }

    /// <summary>Saves factory priorities to Azure Table Storage (mirrored to Blob; empty order stored as a timestamped tombstone).</summary>
    public async Task<(bool Ok, FactoryPrioritiesDto? Saved, string? Error)> SavePrioritiesAsync(
        IReadOnlyList<string> order, DateTimeOffset now, IReadOnlyDictionary<string, string>? labels, CancellationToken ct)
    {
        if (!IsEnabled)
            return (false, null, "Azure storage is not configured.");

        await _syncLock.WaitAsync(ct);
        try
        {
            var serialized = FactoryPriorities.Serialize(order, now, labels);
            if (!await WriteDocAsync(PrioritiesRowKey, PrioritiesBlobName, serialized, now, ct))
                return (false, null, "Could not save the order to Azure storage.");
            _prioritiesCached = (DateTimeOffset.UtcNow, serialized);
            var saved = order.Count == 0 ? null : new FactoryPrioritiesDto { Order = [.. order], UpdatedAt = now };
            return (true, saved, null);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>Places <paramref name="canonicalId"/> at the front of the shared Azure Table priorities list.</summary>
    public async Task<bool> EnqueuePriorityFrontAsync(string canonicalId, string label, DateTimeOffset now, CancellationToken ct)
    {
        if (!IsEnabled || !FactoryPriorities.IsValidId(canonicalId))
            return false;

        await _syncLock.WaitAsync(ct);
        try
        {
            var (_, raw) = await ReadDocAsync(PrioritiesRowKey, PrioritiesBlobName, ct);
            var (existingPriorities, existingLabels) = FactoryPriorities.ParseWithLabels(raw);
            var nextOrder = new List<string> { canonicalId };
            if (existingPriorities?.Order is { Count: > 0 } prev)
                nextOrder.AddRange(prev.Where(x => !string.Equals(x, canonicalId, StringComparison.OrdinalIgnoreCase)));
            var nextLabels = new Dictionary<string, string>(existingLabels, StringComparer.Ordinal)
            {
                [canonicalId] = label,
            };
            var serialized = FactoryPriorities.Serialize(nextOrder, now, nextLabels);
            var ok = await WriteDocAsync(PrioritiesRowKey, PrioritiesBlobName, serialized, now, ct);
            if (ok)
                _prioritiesCached = (DateTimeOffset.UtcNow, serialized);
            return ok;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>Removes a completed/cancelled behaviour and its queue aliases from the shared Azure Table priorities list.</summary>
    public async Task<bool> RemovePriorityBehaviourAsync(string behaviourId, string? creature, string? skill, DateTimeOffset now, CancellationToken ct)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(behaviourId))
            return false;

        await _syncLock.WaitAsync(ct);
        try
        {
            var (readOk, raw) = await ReadDocAsync(PrioritiesRowKey, PrioritiesBlobName, ct);
            if (!readOk || raw is null)
                return false;
            var (existingPriorities, existingLabels) = FactoryPriorities.ParseWithLabels(raw);
            if (existingPriorities is not { Order.Count: > 0 })
                return false;

            var drop = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { $"behaviour:{behaviourId}" };
            if (!string.IsNullOrWhiteSpace(creature) && !string.IsNullOrWhiteSpace(skill))
            {
                drop.Add($"character:{creature}-{skill}");
                drop.Add($"behaviour:{creature}_{skill}");
            }
            var kept = existingPriorities.Order.Where(id => !drop.Contains(id)).ToList();
            if (kept.Count == existingPriorities.Order.Count)
                return false;

            var serialized = FactoryPriorities.Serialize(kept, now, existingLabels);
            var ok = await WriteDocAsync(PrioritiesRowKey, PrioritiesBlobName, serialized, now, ct);
            if (ok)
                _prioritiesCached = (DateTimeOffset.UtcNow, serialized);
            return ok;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>Reads per-(creature, skill) attempt reset timestamps from Azure Table Storage (<c>_factory/attempt_resets</c>, 15s cache).</summary>
    public async Task<Dictionary<string, DateTimeOffset>> ReadAttemptResetsAsync(CancellationToken ct)
    {
        if (!IsEnabled)
            return new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        if (_attemptResetsCached.At != default && DateTimeOffset.UtcNow - _attemptResetsCached.At < ControlCacheFor)
            return ParseAttemptResets(_attemptResetsCached.RawJson);

        var (ok, content) = await ReadDocAsync(AttemptResetsRowKey, AttemptResetsBlobName, ct);
        if (!ok)
            return ParseAttemptResets(_attemptResetsCached.RawJson);
        _attemptResetsCached = (DateTimeOffset.UtcNow, content);
        return ParseAttemptResets(content);
    }

    /// <summary>Records an attempt-counter reset timestamp in Azure Table Storage so <c>gave_up</c> behaviors immediately re-enter the queue on both localhost and Azure.</summary>
    public async Task<bool> RecordAttemptResetAsync(string? creature, string? skill, DateTimeOffset now, CancellationToken ct)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(creature) || string.IsNullOrWhiteSpace(skill))
            return false;

        await _syncLock.WaitAsync(ct);
        try
        {
            var (_, raw) = await ReadDocAsync(AttemptResetsRowKey, AttemptResetsBlobName, ct);
            var node = raw is null ? new JsonObject() : FactoryControls.ParseNode(raw);
            var resets = node["resets"] as JsonObject ?? [];
            var stamp = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
            resets[$"{creature}__{skill}"] = stamp;
            node["resets"] = resets;
            node["updated_at"] = stamp;
            var serialized = FactoryControls.Serialize(node);
            var ok = await WriteDocAsync(AttemptResetsRowKey, AttemptResetsBlobName, serialized, now, ct);
            if (ok)
                _attemptResetsCached = (DateTimeOffset.UtcNow, serialized);
            return ok;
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

    /// <summary>Reads factory requests from Azure Table Storage (<c>_factory/requests</c>, Blob fallback; 15s cache).</summary>
    public async Task<JsonArray?> ReadRequestsAsync(CancellationToken ct)
    {
        if (!IsEnabled)
            return null;
        if (_requestsCached.At != default && DateTimeOffset.UtcNow - _requestsCached.At < ControlCacheFor)
            return ParseRequestsArray(_requestsCached.RawJson);

        var (ok, content) = await ReadDocAsync(RequestsRowKey, RequestsBlobName, ct);
        if (!ok)
            return ParseRequestsArray(_requestsCached.RawJson);
        _requestsCached = (DateTimeOffset.UtcNow, content);
        return ParseRequestsArray(content);
    }

    /// <summary>Appends a validated request to Azure Table Storage (<c>_factory/requests</c>, mirrored to Blob).</summary>
    public async Task<(bool Ok, string? Id, Dictionary<string, string[]> ValidationErrors, JsonArray? Requests, string? Error)> AddRequestAsync(
        FactoryAddRequestDto? input, IReadOnlyCollection<string> existingStatusIds, DateTimeOffset now, CancellationToken ct)
    {
        if (!IsEnabled)
            return (false, null, [], null, "Azure storage is not configured.");

        await _syncLock.WaitAsync(ct);
        try
        {
            var (readOk, raw) = await ReadDocAsync(RequestsRowKey, RequestsBlobName, ct);
            if (!readOk)
                return (false, null, [], null, "Could not reach Azure storage to load existing requests.");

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

            if (!await WriteDocAsync(RequestsRowKey, RequestsBlobName, serialized, now, ct))
                return (false, null, [], null, "Could not save the request to Azure storage.");
            _requestsCached = (DateTimeOffset.UtcNow, serialized);
            return (true, id, [], list.DeepClone().AsArray(), null);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>Reads deleted request IDs from Azure Table Storage (<c>_factory/requests</c>).</summary>
    public async Task<HashSet<string>> ReadDeletedRequestIdsAsync(CancellationToken ct)
    {
        if (!IsEnabled)
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_requestsCached.At == default || DateTimeOffset.UtcNow - _requestsCached.At >= ControlCacheFor)
            _ = await ReadRequestsAsync(ct);
        return ParseDeletedRequestIds(_requestsCached.RawJson);
    }

    /// <summary>Removes a request by <paramref name="id"/> from Azure Table Storage (<c>_factory/requests</c>, mirrored to Blob) and records a delete tombstone so stale status snapshots do not resurrect it.</summary>
    public async Task<(bool Ok, bool Removed, JsonArray? Requests, string? Error)> RemoveRequestAsync(string id, CancellationToken ct)
    {
        if (!IsEnabled)
            return (false, false, null, "Azure storage is not configured.");

        await _syncLock.WaitAsync(ct);
        try
        {
            var (readOk, raw) = await ReadDocAsync(RequestsRowKey, RequestsBlobName, ct);
            if (!readOk)
                return (false, false, null, "Could not reach Azure storage to load existing requests.");

            var root = raw is null ? new JsonObject() : FactoryControls.ParseNode(raw);
            var list = root["requests"] as JsonArray ?? [];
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
            root["requests"] = list;

            var deleted = root["deleted"] as JsonArray ?? [];
            var alreadyDeleted = deleted.Any(n => n is JsonValue dv && dv.TryGetValue<string>(out var d)
                && string.Equals(d, id, StringComparison.OrdinalIgnoreCase));
            if (!alreadyDeleted)
            {
                deleted.Add(id);
                removed = true;
            }
            root["deleted"] = deleted;

            if (!removed)
                return (true, false, list.DeepClone().AsArray(), null);

            var serialized = FactoryControls.Serialize(root);
            if (!await WriteDocAsync(RequestsRowKey, RequestsBlobName, serialized, DateTimeOffset.UtcNow, ct))
                return (false, false, null, "Could not remove the request from Azure storage.");
            _requestsCached = (DateTimeOffset.UtcNow, serialized);
            return (true, true, list.DeepClone().AsArray(), null);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>Reads the factory check signal from Azure Table Storage (<c>_factory/check_request</c>, Blob fallback; 15s cache).</summary>
    public async Task<DateTimeOffset?> ReadCheckRequestAsync(CancellationToken ct)
    {
        if (!IsEnabled)
            return null;
        if (_checkCached.At != default && DateTimeOffset.UtcNow - _checkCached.At < ControlCacheFor)
            return _checkCached.RequestedAt;

        var (ok, content) = await ReadDocAsync(CheckRequestRowKey, CheckRequestBlobName, ct);
        if (!ok)
            return _checkCached.RequestedAt;
        var parsed = ParseCheckRequestedAt(content);
        _checkCached = (DateTimeOffset.UtcNow, parsed);
        return parsed;
    }

    /// <summary>Writes a timestamped check signal to Azure Table Storage (<c>_factory/check_request</c>, mirrored to Blob).</summary>
    public async Task<(bool Ok, string? Error)> RequestCheckAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (!IsEnabled)
            return (false, "Azure storage is not configured.");

        await _syncLock.WaitAsync(ct);
        try
        {
            var payload = new JsonObject
            {
                ["requested_at"] = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
                ["by"] = "owner",
            };
            var serialized = FactoryControls.Serialize(payload);
            if (!await WriteDocAsync(CheckRequestRowKey, CheckRequestBlobName, serialized, now, ct))
                return (false, "Could not request a factory check in Azure storage.");
            _checkCached = (DateTimeOffset.UtcNow, now);
            return (true, null);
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

    private static HashSet<string> ParseDeletedRequestIds(string? raw)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw))
            return set;
        var root = FactoryControls.ParseNode(raw);
        if (root["deleted"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                    set.Add(s);
            }
        }
        return set;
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

    /// <summary>
    /// Pauses the shared cloud factory (<c>paused = true</c>, <c>auto_create = false</c>), clears shared priorities,
    /// and strips active training/queue entries from the published <c>status.json</c> blob so deleted runs do not linger
    /// or immediately restart.
    /// </summary>
    public async Task StopAndClearBehavioursAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (!IsEnabled)
            return;

        await UpdateControlsAsync(node =>
        {
            FactoryControls.ApplyPaused(node, true, now);
            FactoryControls.ApplyAutoCreate(node, false, now);
        }, ct);

        await SavePrioritiesAsync([], now, null, ct);

        if (Container() is not { } container)
            return;

        await _syncLock.WaitAsync(ct);
        try
        {
            var (ok, raw) = await DownloadTextAsync(container, BlobName, ct);
            if (!ok || string.IsNullOrWhiteSpace(raw))
                return;

            var root = FactoryControls.ParseNode(raw);
            root["queue"] = new JsonArray();
            root["training"] = new JsonArray();
            root.Remove("now");
            if (root["factory"] is JsonObject factoryObj)
            {
                factoryObj["paused"] = true;
                factoryObj["auto_create"] = false;
            }
            var serialized = FactoryControls.Serialize(root);
            await EnsureContainerAsync(container, ct);
            await container.GetBlobClient(BlobName).UploadAsync(BinaryData.FromString(serialized), overwrite: true, ct);
            _cached = default;
            _lastPublished = default;
        }
        catch (Exception ex) when (ex is RequestFailedException or AuthenticationFailedException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Could not clear factory status in Azure Blob Storage");
        }
        finally
        {
            _syncLock.Release();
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

    private static Dictionary<string, DateTimeOffset> ParseAttemptResets(string? raw)
    {
        var map = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw))
            return map;
        var root = FactoryControls.ParseNode(raw);
        var resets = root["resets"] as JsonObject ?? root;
        foreach (var (key, val) in resets)
        {
            if (string.Equals(key, "updated_at", StringComparison.OrdinalIgnoreCase))
                continue;
            if (val is JsonValue v && v.TryGetValue<string>(out var s)
                && DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var parsed))
            {
                map[key] = parsed;
            }
        }
        return map;
    }

    private async Task<(bool Ok, string? Content)> ReadDocAsync(string rowKey, string blobName, CancellationToken ct)
    {
        var (tableOk, tableJson) = await behaviourStore.GetFactoryDocAsync(rowKey, ct);
        if (tableOk && tableJson is not null)
            return (true, tableJson);

        if (Container() is { } container)
        {
            var (blobOk, blobJson) = await DownloadTextAsync(container, blobName, ct);
            if (blobOk)
            {
                if (tableOk && blobJson is not null)
                    _ = behaviourStore.SaveFactoryDocAsync(rowKey, blobJson, DateTimeOffset.UtcNow, CancellationToken.None);
                return (true, blobJson);
            }
        }

        return (tableOk, null);
    }

    private async Task<bool> WriteDocAsync(string rowKey, string blobName, string serialized, DateTimeOffset now, CancellationToken ct)
    {
        var tableWrite = await behaviourStore.SaveFactoryDocAsync(rowKey, serialized, now, ct);
        var tableOk = tableWrite == UniteBehaviourWrite.Ok;
        var blobOk = false;
        if (Container() is { } container)
        {
            try
            {
                await EnsureContainerAsync(container, ct);
                await container.GetBlobClient(blobName).UploadAsync(BinaryData.FromString(serialized), overwrite: true, ct);
                blobOk = true;
            }
            catch (Exception ex) when (ex is RequestFailedException or AuthenticationFailedException or HttpRequestException or TaskCanceledException)
            {
                logger.LogWarning(ex, "Could not mirror {Blob} to Azure Blob Storage", blobName);
            }
        }
        return tableOk || blobOk;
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
