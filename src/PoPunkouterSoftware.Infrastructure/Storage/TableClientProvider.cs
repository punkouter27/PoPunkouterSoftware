using Azure;
using Azure.Core;
using Azure.Data.Tables;
using Azure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// The app's Table Storage client: cloud Azure Table Storage connection string or endpoint + managed identity
/// (local Development and Azure alike; local emulators/Azurite are unconditionally refused), cached through
/// <see cref="CachedStorageClient{T}"/>, with recovery when the table has been deleted underneath a running app.
/// Used by <see cref="AzureReportStore"/>, <see cref="UptimeSampleStore"/>, <see cref="UniteBehaviourStore"/>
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
    private readonly CachedStorageClient<TableClient> _client;

    /// <summary>
    /// Ceiling on the one-time CreateIfNotExists probe, shared by every storage bootstrap here.
    /// </summary>
    public static readonly TimeSpan BootstrapTimeout = TimeSpan.FromSeconds(10);

    /// <param name="owner">Names the caller in log messages ("uptime samples").</param>
    /// <param name="credential">The app's shared credential; a fresh DefaultAzureCredential when omitted.</param>
    /// <param name="tableName">A table of its own (same account); null uses <c>AzureTableStorage:TableName</c>.</param>
    /// <param name="endpointOverride">Optional cloud Table Storage endpoint URI overriding <c>AzureTableStorage</c>.</param>
    public TableClientProvider(
        IConfiguration config,
        ILogger logger,
        string owner,
        TokenCredential? credential = null,
        string? tableName = null,
        string? endpointOverride = null)
    {
        _config = config;
        _logger = logger;
        _owner = owner;
        _credential = credential;
        _tableName = tableName;
        _endpointOverride = endpointOverride;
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

        if (!string.IsNullOrWhiteSpace(_endpointOverride))
        {
            if (IsLocalEmulator(_endpointOverride))
            {
                _logger.LogError(
                    "Refusing local emulator endpoint '{Endpoint}' for {Owner}: cloud Azure Table Storage is required.",
                    _endpointOverride, _owner);
                return null;
            }
            serviceClient = new TableServiceClient(new Uri(_endpointOverride), _credential ?? new DefaultAzureCredential());
        }
        else
        {
            var connectionString = _config["AzureTableStorage:ConnectionString"];
            var endpoint = _config["AzureTableStorage:Endpoint"];

            if (IsLocalEmulator(connectionString))
            {
                _logger.LogError(
                    "Refusing local emulator connection string for {Owner}: configure cloud Azure Table Storage.",
                    _owner);
                return null;
            }

            if (IsLocalEmulator(endpoint))
            {
                _logger.LogError(
                    "Refusing local emulator endpoint '{Endpoint}' for {Owner}: cloud Azure Table Storage is required.",
                    endpoint, _owner);
                return null;
            }

            if (!string.IsNullOrWhiteSpace(connectionString))
                serviceClient = new TableServiceClient(connectionString);
            else if (!string.IsNullOrWhiteSpace(endpoint))
                serviceClient = new TableServiceClient(new Uri(endpoint), _credential ?? new DefaultAzureCredential());
            else
                return null;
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
