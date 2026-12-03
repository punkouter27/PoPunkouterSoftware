using Azure;
using Azure.Core;
using Azure.Data.Tables;
using Azure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// The app's Table Storage client: connection string (Azurite, tests) or endpoint + managed identity
/// (Azure), cached through <see cref="CachedStorageClient{T}"/>, with recovery when the table has been
/// deleted underneath a running app. Used by <see cref="AzureReportStore"/>, <see cref="UptimeSampleStore"/>
/// and the Table Storage health check.
///
/// <para>Register as a singleton per logical owner — the cooldown and cached client are
/// per-instance state.</para>
/// </summary>
public sealed class TableClientProvider : IDisposable
{
    private const string DefaultTableName = "PoPunkouterSoftwareReport";

    private readonly IConfiguration _config;
    private readonly ILogger _logger;
    private readonly string _owner;
    private readonly TokenCredential? _credential;
    private readonly string? _tableName;
    private readonly string? _endpointOverride;
    private readonly bool _forbidLocalEmulator;
    private readonly CachedStorageClient<TableClient> _client;

    /// <summary>
    /// Ceiling on the one-time CreateIfNotExists probe, shared by every storage bootstrap here.
    /// Unbounded, the SDK's own retries against a refused port (local Azurite not running)
    /// took ~14s per table and ~37s per blob container, and /api/portfolio took 70-90s to fall
    /// back — past the client's 30s budget, so "degradation" rendered as a load failure.
    /// </summary>
    public static readonly TimeSpan BootstrapTimeout = TimeSpan.FromSeconds(10);

    /// <param name="owner">Names the caller in log messages ("uptime samples").</param>
    /// <param name="credential">The app's shared credential; a fresh DefaultAzureCredential when omitted.</param>
    /// <param name="tableName">A table of its own (same account); null uses <c>AzureTableStorage:TableName</c>.</param>
    /// <param name="endpointOverride">Optional cloud Table Storage endpoint URI overriding <c>AzureTableStorage</c>.</param>
    /// <param name="forbidLocalEmulator">When true (UNITE training), refuses Azurite / localhost / UseDevelopmentStorage=true.</param>
    public TableClientProvider(
        IConfiguration config,
        ILogger logger,
        string owner,
        TokenCredential? credential = null,
        string? tableName = null,
        string? endpointOverride = null,
        bool forbidLocalEmulator = false)
    {
        _config = config;
        _logger = logger;
        _owner = owner;
        _credential = credential;
        _tableName = tableName;
        _endpointOverride = endpointOverride;
        _forbidLocalEmulator = forbidLocalEmulator;
        _client = new CachedStorageClient<TableClient>(CreateAsync, logger, owner);
    }

    /// <summary>True when a connection string or URI targets Azurite / local emulator.</summary>
    public static bool IsLocalEmulator(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        return value.Contains("UseDevelopmentStorage=true", StringComparison.OrdinalIgnoreCase)
            || value.Contains("devstoreaccount1", StringComparison.OrdinalIgnoreCase)
            || value.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || value.Contains("localhost", StringComparison.OrdinalIgnoreCase)
            || value.Contains("[::1]", StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose() => _client.Dispose();

    /// <summary>The table client, or null when storage is unavailable or unconfigured.</summary>
    public Task<TableClient?> GetAsync(CancellationToken ct) => _client.GetAsync(ct);

    /// <summary>
    /// Recreates the table after a TableNotFound. Callers treat the triggering operation as
    /// failed-but-retryable rather than surfacing a 500.
    /// </summary>
    public Task RecoverMissingTableAsync(CancellationToken ct)
    {
        _logger.LogInformation(
            "Table was missing. Recreating it so {Owner} reads/writes can continue.", _owner);
        return _client.RecreateAsync(ct);
    }

    private async Task<TableClient?> CreateAsync(CancellationToken ct)
    {
        var tableName = _tableName ?? _config["AzureTableStorage:TableName"] ?? DefaultTableName;
        TableServiceClient serviceClient;

        if (_forbidLocalEmulator)
        {
            var endpoint = !string.IsNullOrWhiteSpace(_endpointOverride)
                ? _endpointOverride
                : _config["AzureTableStorage:Endpoint"];

            if (IsLocalEmulator(endpoint))
            {
                _logger.LogError(
                    "Refusing local Azurite/emulator endpoint '{Endpoint}' for {Owner}: cloud Azure Table Storage is required.",
                    endpoint, _owner);
                return null;
            }

            if (string.IsNullOrWhiteSpace(endpoint))
            {
                var conn = _config["AzureTableStorage:ConnectionString"];
                if (IsLocalEmulator(conn))
                {
                    _logger.LogError(
                        "Refusing local Azurite connection string for {Owner}: configure a cloud Table Storage endpoint.",
                        _owner);
                    return null;
                }
                if (string.IsNullOrWhiteSpace(conn))
                    return null;
                serviceClient = new TableServiceClient(conn);
            }
            else
            {
                serviceClient = new TableServiceClient(new Uri(endpoint), _credential ?? new DefaultAzureCredential());
            }
        }
        else
        {
            var connectionString = _config["AzureTableStorage:ConnectionString"];
            if (!string.IsNullOrWhiteSpace(connectionString))
            {
                serviceClient = new TableServiceClient(connectionString);
            }
            else
            {
                var endpoint = _config["AzureTableStorage:Endpoint"];
                if (string.IsNullOrWhiteSpace(endpoint))
                    return null;

                serviceClient = new TableServiceClient(new Uri(endpoint), _credential ?? new DefaultAzureCredential());
            }
        }

        var tableClient = serviceClient.GetTableClient(tableName);
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probe.CancelAfter(BootstrapTimeout);
        await tableClient.CreateIfNotExistsAsync(probe.Token);
        return tableClient;
    }

    /// <summary>True when the failure is specifically "the table no longer exists".</summary>
    public static bool IsTableMissing(RequestFailedException ex) =>
        ex.Status == 404 && string.Equals(ex.ErrorCode, "TableNotFound", StringComparison.OrdinalIgnoreCase);
}
