using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// The brains marked Complete on the Azure site (owner, 2026-12-10, option A): the UNITE tools service publishes them to
/// the shared brain store like <c>brains.py publish</c> on the PC, but a cloud service cannot commit
/// <c>docs/unite/brains.json</c>, so it keeps their entries in the store itself: <c>stpobrains/brains/_index/brains.json</c>
/// (the same shape), and their run reports in <c>_reports/&lt;slug&gt;.html</c> with <c>_reports/index.json</c>.
/// </summary>
/// <remarks>
/// <see cref="GlobalDataStore"/> lays these over the crawl's brain list and run reports (the repo's entry wins for the same
/// hash), so Step 2, Results and the brain pages see a brain the moment it is published. The PC's sync copies them into
/// git (<c>brains.py</c> index). Off with <c>UniteCreatures:Enabled=false</c>, like the cloud model store.
/// </remarks>
public sealed class UniteCloudBrains(IConfiguration config, TokenCredential credential, ILogger<UniteCloudBrains> logger)
    : IDisposable
{
    public const string IndexBlob = "_index/brains.json";
    public const string ReportsPrefix = "_reports/";
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _refresh = new(1, 1);
    private BlobContainerClient? _container;
    private Snapshot _current = Snapshot.Empty;

    public bool IsEnabled => !string.Equals(config["UniteCreatures:Enabled"], "false", StringComparison.OrdinalIgnoreCase);

    public sealed record Snapshot(IReadOnlyList<GlobalStoreBrainDto> Brains, IReadOnlyList<GlobalRunReportDto> Reports, DateTimeOffset ReadAt)
    {
        public static readonly Snapshot Empty = new([], [], DateTimeOffset.MinValue);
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
            var brains = ParseIndex(await ReadAsync(IndexBlob, ct));
            var reports = ParseReports(await ReadAsync(ReportsPrefix + "index.json", ct));
            _current = new Snapshot(brains, reports, DateTimeOffset.UtcNow);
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

    /// <summary>A cloud run report's page, or null when the slug is not in the cloud report index.</summary>
    public async Task<byte[]?> GetReportAsync(string slug, CancellationToken ct)
    {
        if (!IsEnabled || !_current.Reports.Any(r => r.Slug == slug))
            return null;
        return await ReadAsync($"{ReportsPrefix}{slug}.html", ct);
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

    private static List<GlobalRunReportDto> ParseReports(byte[]? json) =>
        json is null
            ? []
            : (JsonSerializer.Deserialize(json, GlobalJsonContext.Default.GlobalRunReportsDto)?.Reports ?? [])
                .Where(r => r.Slug is { Length: > 0 }).ToList();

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
