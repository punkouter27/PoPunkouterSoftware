using System.Net;
using System.Net.Http.Headers;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Short-cached (5 min) parallel GitHub reader for every registered UNITE consumer repo's
/// <c>agents/registry.json</c>, <c>unite/deployed.json</c>, and <c>contracts.lock.json</c>, so
/// UNITE Home and the Export modal show true deployed / up-to-date status on both localhost and Azure.
/// </summary>
public sealed class GitHubDeployedAssetsCache(
    IHttpClientFactory httpFactory,
    IConfiguration config,
    IWebHostEnvironment env,
    TimeProvider clock,
    ILogger<GitHubDeployedAssetsCache> logger) : IDisposable
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PerRepoBudget = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;
    private IReadOnlyList<RemoteRepoSnapshot> _cached = [];

    public sealed record RemoteRepoSnapshot(
        string Repo,
        string? ContractsLockJson,
        string? RegistryJson,
        string? DeployedJson);

    public void Dispose() => _gate.Dispose();

    /// <summary>Clears the cache so the next inventory read sees a push immediately.</summary>
    public void Invalidate() => _cachedAt = DateTimeOffset.MinValue;

    /// <summary>Applies all cached remote repo files onto <paramref name="deployed"/>.</summary>
    public static void ApplyTo(DeployedUniteAssets deployed, IReadOnlyList<RemoteRepoSnapshot>? repos)
    {
        if (repos is null)
            return;
        foreach (var r in repos)
            deployed.MergeRemoteAppFiles(r.Repo, r.ContractsLockJson, r.RegistryJson, r.DeployedJson);
    }

    public async Task<IReadOnlyList<RemoteRepoSnapshot>> GetAsync(CancellationToken ct)
    {
        if (env.IsEnvironment("Testing") || !config.GetValue("Diag:ProbeServices", true))
            return [];

        var now = clock.GetUtcNow();
        if (_cachedAt != DateTimeOffset.MinValue && now - _cachedAt < CacheTtl)
            return _cached;

        if (!await _gate.WaitAsync(0, ct))
            return _cached;

        try
        {
            now = clock.GetUtcNow();
            if (_cachedAt != DateTimeOffset.MinValue && now - _cachedAt < CacheTtl)
                return _cached;

            var owner = config["AppScan:Owner"] is { Length: > 0 } o ? o : "punkouter27";
            var targets = BrainExportTargets.All;
            var client = httpFactory.CreateClient("github");

            var snapshots = await Task.WhenAll(targets.Select(t => FetchRepoAsync(client, owner, t.Repo, ct)));
            _cached = snapshots;
            _cachedAt = clock.GetUtcNow();
            return _cached;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not refresh GitHub deployed-asset metadata");
            return _cached;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<RemoteRepoSnapshot> FetchRepoAsync(HttpClient client, string owner, string repo, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(PerRepoBudget);

        var lockTask = FetchRawAsync(client, owner, repo, "contracts.lock.json", budget.Token);
        var regTask = FetchRawAsync(client, owner, repo, "agents/registry.json", budget.Token);
        var depTask = FetchRawAsync(client, owner, repo, "unite/deployed.json", budget.Token);
        await Task.WhenAll(lockTask, regTask, depTask);

        return new RemoteRepoSnapshot(repo, lockTask.Result, regTask.Result, depTask.Result);
    }

    private static async Task<string?> FetchRawAsync(HttpClient client, string owner, string repo, string path, CancellationToken ct)
    {
        var url = $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/contents/{path}";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github.raw+json"));
            using var resp = await client.SendAsync(req, ct);
            if (resp.StatusCode == HttpStatusCode.NotFound || !resp.IsSuccessStatusCode)
                return null;
            return await resp.Content.ReadAsStringAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return null;
        }
    }
}
