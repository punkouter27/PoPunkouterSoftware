using Microsoft.Extensions.Logging;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// One storage client (a table or a blob container), created lazily and then cached: a single-flight
/// lock so a cold start makes one client, and a 30 s failure cooldown so a storage outage costs one
/// retry walk per window instead of every request paying a full connect timeout.
///
/// <para>Until 2026-11-28 this logic was written out three times (TableClientProvider,
/// AzureReportStore and AppScreenshotStore); all three now hold one of these.</para>
/// </summary>
public sealed class CachedStorageClient<T>(Func<CancellationToken, Task<T?>> create, ILogger logger, string what)
    : IDisposable where T : class
{
    private static readonly TimeSpan RetryCooldown = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private T? _client;
    private DateTimeOffset _lastFailureAt = DateTimeOffset.MinValue;

    public void Dispose() => _lock.Dispose();

    /// <summary>The client, or null when storage is unavailable or unconfigured.</summary>
    public async Task<T?> GetAsync(CancellationToken ct)
    {
        if (_client is not null)
            return _client;
        if (InCooldown)
            return null;

        await _lock.WaitAsync(ct);
        try
        {
            if (_client is not null)
                return _client;
            if (InCooldown)
                return null;

            _client = await create(ct);
            if (_client is null)
                _lastFailureAt = DateTimeOffset.UtcNow;
            return _client;
        }
        catch (Exception ex)
        {
            _lastFailureAt = DateTimeOffset.UtcNow;
            logger.LogWarning("Storage unavailable for {What}. Reason: {Reason}", what, ex.Message);
            return null;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Drops the cached client and creates it again (the table was deleted underneath the app).</summary>
    public async Task RecreateAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            _client = await create(ct);
        }
        catch (Exception ex)
        {
            _client = null;
            _lastFailureAt = DateTimeOffset.UtcNow;
            logger.LogWarning(ex, "Could not recreate storage for {What}", what);
        }
        finally
        {
            _lock.Release();
        }
    }

    private bool InCooldown => DateTimeOffset.UtcNow - _lastFailureAt < RetryCooldown;
}
