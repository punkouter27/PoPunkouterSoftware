using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// The one index of published brains (owner, 2026-12-10: training runs on the laptop some days and on the Azure site on
/// others): <c>stpobrains/brains/_index/brains.json</c>, written only by <c>brains.py publish/remove</c> (on the PC and in
/// the UNITE tools service) with an ETag check. <c>unite/brains.json</c> in git is its committed snapshot. Run
/// reports of brains marked Complete on the Azure site are in <c>_reports/&lt;slug&gt;.html</c> with <c>_reports/index.json</c>.
/// </summary>
/// <remarks>
/// Once <c>brains.py push-cloud</c> has run, the index says <c>"canonical": true</c> and decides which brains exist:
/// <see cref="GlobalDataStore"/> keeps the crawl's details only for the brains it lists, so a brain published or removed
/// on either machine shows on both sites without a deploy. Before that, or while it cannot be read, its entries are only
/// laid over the crawl's list. Off with <c>UniteCreatures:Enabled=false</c>, like the cloud model store.
/// </remarks>
public sealed class UniteCloudBrains(IConfiguration config, TokenCredential credential, ILogger<UniteCloudBrains> logger)
    : IDisposable
{
    public const string IndexBlob = "_index/brains.json";
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _refresh = new(1, 1);
    private BlobContainerClient? _container;
    private Snapshot _current = Snapshot.Empty;

    public bool IsEnabled => !string.Equals(config["UniteCreatures:Enabled"], "false", StringComparison.OrdinalIgnoreCase);

    /// <param name="Canonical">The index is the one list of published brains (<c>"canonical": true</c>), not an overlay.</param>
    public sealed record Snapshot(IReadOnlyList<GlobalStoreBrainDto> Brains, DateTimeOffset ReadAt, bool Canonical = false)
    {
        public static readonly Snapshot Empty = new([], DateTimeOffset.MinValue);
    }

    /// <summary>The cloud brains and reports last read; empty until the first read finishes or when the store is off.</summary>
    public Snapshot Current
    {
        get
        {
            if (IsEnabled && DateTimeOffset.UtcNow - _current.ReadAt > MaxAge)
                _ = RefreshAsync(CancellationToken.None);
            return _current;
        }
    }

    /// <summary>Replaces the list without reading the store (unit tests).</summary>
    internal void Use(Snapshot snapshot) => _current = snapshot;

    /// <summary>Re-reads both indexes now (after a publish). Never throws: a failed read keeps the last lists.</summary>
    public async Task<Snapshot> RefreshAsync(CancellationToken ct)
    {
        if (!IsEnabled || !await _refresh.WaitAsync(0, ct))
            return _current;
        try
        {
            var json = await ReadAsync(IndexBlob, ct);
            _current = new Snapshot(ParseIndex(json), DateTimeOffset.UtcNow, IsCanonical(json));
        }
        catch (Exception ex) when (ex is Azure.RequestFailedException or Azure.Identity.AuthenticationFailedException
                                       or Azure.Identity.CredentialUnavailableException or HttpRequestException or JsonException)
        {
            logger.LogWarning(ex, "Could not read the cloud brain index from the brain store");
            _current = _current with { ReadAt = DateTimeOffset.UtcNow };
        }
        finally
        {
            _refresh.Release();
        }
        return _current;
    }

    /// <summary>The entries of a <c>brains.json</c>-shaped index (snake_case, as brains.py writes it).</summary>
    public static List<GlobalStoreBrainDto> ParseIndex(byte[]? json)
    {
        if (json is null || JsonNode.Parse(json)?["brains"] is not JsonArray list)
            return [];
        var brains = new List<GlobalStoreBrainDto>();
        foreach (var b in list.OfType<JsonObject>())
        {
            var sha = Text(b, "policy_sha256");
            if (sha is not { Length: 64 } || Text(b, "name") is not { Length: > 0 } name)
                continue;
            brains.Add(new GlobalStoreBrainDto
            {
                Name = name,
                App = Text(b, "app") ?? "",
                Creature = Text(b, "creature") ?? "",
                Skill = Text(b, "skill"),
                Status = Text(b, "status") ?? "",
                Portable = b["portable"] is JsonValue p && p.TryGetValue<bool>(out var portable) && portable,
                RobotReady = b["robot_ready"] is JsonValue r && r.TryGetValue<bool>(out var robot) && robot,
                PolicySha256 = sha,
                EnvelopeVersion = b["envelope_version"] is JsonValue e && e.TryGetValue<int>(out var envelope) ? envelope : null,
                Published = Text(b, "published"),
                Note = Text(b, "note"),
                Files = b["files"] is JsonArray files ? [.. files.Select(f => f?.GetValue<string>()).OfType<string>()] : [],
                Cloud = true,
            });
        }
        return brains;
    }

    /// <summary>True when the index says it is the one list of published brains (<c>brains.py push-cloud</c>).</summary>
    public static bool IsCanonical(byte[]? json) =>
        json is not null && JsonNode.Parse(json) is JsonObject o && o["canonical"] is JsonValue v
        && v.TryGetValue<bool>(out var canonical) && canonical;

    /// <summary>
    /// Which of <paramref name="listed"/> to show: every one while the index is only an overlay; once it is canonical,
    /// only those it lists (a brain removed on either machine is gone on both sites) plus this PC's --local-only ones.
    /// </summary>
    public static IEnumerable<T> Existing<T>(Snapshot cloud, IEnumerable<T> listed, Func<T, string> sha, Func<T, bool>? localOnly = null)
    {
        if (!cloud.Canonical)
            return listed;
        var shas = cloud.Brains.Select(b => b.PolicySha256).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return listed.Where(x => shas.Contains(sha(x)) || (localOnly?.Invoke(x) ?? false));
    }

    /// <summary>
    /// Removes a single brain by <paramref name="policySha256"/> from the cloud <c>_index/brains.json</c> blob
    /// (ETag-checked, keeping blobs intact) and updates <see cref="Current"/> immediately.
    /// </summary>
    public async Task<(bool Removed, string? Problem)> RemoveBrainAsync(string policySha256, CancellationToken ct)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(policySha256))
            return (false, "Cloud brain store is not enabled on this host.");

        await _refresh.WaitAsync(ct);
        try
        {
            var blob = Container().GetBlobClient(IndexBlob);
            for (var attempt = 0; attempt < 4; attempt++)
            {
                Azure.Response<Azure.Storage.Blobs.Models.BlobDownloadResult> dl;
                try
                {
                    dl = await blob.DownloadContentAsync(ct);
                }
                catch (Azure.RequestFailedException ex) when (ex.Status == 404)
                {
                    return (false, "Cloud brain index does not exist.");
                }

                var raw = dl.Value.Content.ToArray();
                if (JsonNode.Parse(raw) is not JsonObject root || root["brains"] is not JsonArray list)
                    return (false, "Cloud brain index could not be parsed.");

                var removed = false;
                for (var i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i] is JsonObject entry
                        && string.Equals(Text(entry, "policy_sha256"), policySha256, StringComparison.OrdinalIgnoreCase))
                    {
                        list.RemoveAt(i);
                        removed = true;
                    }
                }

                if (!removed)
                {
                    _current = new Snapshot(ParseIndex(raw), DateTimeOffset.UtcNow, IsCanonical(raw));
                    return (false, null);
                }

                var updatedBytes = System.Text.Encoding.UTF8.GetBytes(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
                var opts = new Azure.Storage.Blobs.Models.BlobUploadOptions
                {
                    Conditions = new Azure.Storage.Blobs.Models.BlobRequestConditions { IfMatch = dl.Value.Details.ETag },
                    HttpHeaders = new Azure.Storage.Blobs.Models.BlobHttpHeaders { ContentType = "application/json" },
                };
                try
                {
                    await blob.UploadAsync(BinaryData.FromBytes(updatedBytes), opts, ct);
                    _current = new Snapshot(ParseIndex(updatedBytes), DateTimeOffset.UtcNow, IsCanonical(updatedBytes));
                    return (true, null);
                }
                catch (Azure.RequestFailedException ex) when (ex.Status == 412)
                {
                    continue; // ETag conflict; retry with fresh download.
                }
            }

            return (false, "Cloud brain index changed concurrently; please try again.");
        }
        catch (Exception ex) when (ex is Azure.RequestFailedException or Azure.Identity.AuthenticationFailedException
                                       or Azure.Identity.CredentialUnavailableException or HttpRequestException or JsonException)
        {
            logger.LogWarning(ex, "Could not prune brain {Sha} from cloud brain index", policySha256);
            return (false, $"Could not update cloud brain index: {ex.Message}");
        }
        finally
        {
            _refresh.Release();
        }
    }

    private static string? Text(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private async Task<byte[]?> ReadAsync(string name, CancellationToken ct)
    {
        try
        {
            return (await Container().GetBlobClient(name).DownloadContentAsync(ct)).Value.Content.ToArray();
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
        return _container = new BlobServiceClient(new Uri(uri), credential).GetBlobContainerClient(UniteBrainStore.ContainerName);
    }
}
