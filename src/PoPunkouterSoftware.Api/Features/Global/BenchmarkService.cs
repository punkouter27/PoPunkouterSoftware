using System.Runtime.InteropServices;
using System.Text.Json;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Probes live availability of all 5 UNITE compute backends (fastest-first) for both the Dark Software Factory
/// (<c>/global/factory</c>) and the Benchmarks page (<c>/global/benchmarks</c>), runs short throughput probes
/// via <c>scripts/global/unite_benchmark.py</c>, and persists benchmark history to <c>unite/benchmarks/history.json</c>.
/// </summary>
public sealed class BenchmarkService(
    LocalTrainingService local,
    BehaviourLaptopTrainer laptop,
    TimeProvider clock,
    ILogger<BenchmarkService> logger,
    UniteFactoryCloudStore? factoryCloud = null)
{
    private const string HistoryRelativePath = "unite/benchmarks/history.json";
    private const string JsonPrefix = "BENCHMARK_JSON:";
    private static readonly JsonSerializerOptions FileJson = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

    private readonly object _gate = new();
    private DateTimeOffset? _lastProbeAt;
    private List<ComputeBackendStatusDto>? _cachedBackends;
    private DateTimeOffset? _lastColabProbeAt;
    private ColabUsageDto? _cachedColabUsage;
    private bool _running;
    private string? _activeSummary;

    /// <summary>Live Google Colab Pro+/Ultra compute-unit balance and burn rate from <c>scripts/gcp/colab_cli_bridge.py usage --json</c>.</summary>
    public ColabUsageDto GetColabUsage(bool forceRefresh = false)
    {
        lock (_gate)
        {
            if (!forceRefresh && _cachedColabUsage is not null && _lastColabProbeAt is { } at && clock.GetUtcNow() - at < TimeSpan.FromSeconds(60))
                return CloneColab(_cachedColabUsage);
        }

        var fresh = ProbeColabUsage();
        lock (_gate)
        {
            _cachedColabUsage = CloneColab(fresh);
            _lastColabProbeAt = clock.GetUtcNow();
        }
        return fresh;
    }

    /// <summary>Live compute backends ordered fastest-first, overlaid with the owner's Dark Software Factory switches.</summary>
    public List<ComputeBackendStatusDto> GetComputeBackends(bool forceRefresh = false, IReadOnlyList<string>? enabledDevicesOverride = null)
    {
        List<ComputeBackendStatusDto> raw;
        lock (_gate)
        {
            if (!forceRefresh && _cachedBackends is not null && _lastProbeAt is { } at && clock.GetUtcNow() - at < TimeSpan.FromSeconds(15))
            {
                raw = Clone(_cachedBackends);
            }
            else
            {
                raw = ProbeRawBackends(forceRefresh);
                _cachedBackends = Clone(raw);
                _lastProbeAt = clock.GetUtcNow();
            }
        }

        // Overlay owner's enabled devices from cloud override or local controls.json (default: all 5 enabled) and mark the fastest available.
        HashSet<string>? enabledSet = null;
        if (enabledDevicesOverride is not null)
        {
            enabledSet = new HashSet<string>(enabledDevicesOverride, StringComparer.OrdinalIgnoreCase);
        }
        else if (local.RepoRoot is { } root)
        {
            var saved = FactoryControls.Read(root).Devices;
            if (saved is not null)
                enabledSet = new HashSet<string>(saved, StringComparer.OrdinalIgnoreCase);
        }

        var sandboxed = UniteSandbox.IsEnabled;
        var selectedAssigned = false;
        foreach (var b in raw)
        {
            if (sandboxed
                && !string.Equals(b.Id, ComputeBackendIds.LaptopGpu, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(b.Id, ComputeBackendIds.LaptopCpu, StringComparison.OrdinalIgnoreCase))
            {
                b.Available = false;
                b.Enabled = false;
                b.Selected = false;
                b.Reason = "Disabled in hermetic local sandbox (UNITE_SANDBOX=1)";
                continue;
            }

            b.Enabled = enabledSet is null || enabledSet.Contains(b.Id);
            if (!selectedAssigned && b.Enabled && b.Available)
            {
                b.Selected = true;
                selectedAssigned = true;
            }
            else
            {
                b.Selected = false;
            }
        }

        return raw;
    }

    public BenchmarkSuiteDto GetSuite(bool forceProbe = false)
    {
        var backends = GetComputeBackends(forceProbe);
        var colabUsage = GetColabUsage(forceProbe);
        bool running;
        string? summary;
        DateTimeOffset? probedAt;
        lock (_gate)
        {
            running = _running;
            summary = _activeSummary;
            probedAt = _lastProbeAt;
        }

        return new BenchmarkSuiteDto
        {
            LocalAvailable = local.IsAvailable,
            CloudQueueAvailable = factoryCloud is { IsEnabled: true },
            Running = running,
            ActiveSummary = summary,
            ProbedAt = probedAt,
            ColabUsage = colabUsage,
            Backends = backends,
            History = ReadHistory(),
        };
    }

    public async Task<BenchmarkSuiteDto> GetSuiteAsync(bool forceProbe = false, CancellationToken ct = default)
    {
        var backends = GetComputeBackends(forceProbe);
        var colabUsage = GetColabUsage(forceProbe);
        bool running;
        string? summary;
        DateTimeOffset? probedAt;
        lock (_gate)
        {
            running = _running;
            summary = _activeSummary;
            probedAt = _lastProbeAt;
        }

        var cloudQueueAvailable = factoryCloud is { IsEnabled: true };
        var queuedForPc = false;
        List<BenchmarkResultDto> history;

        if (local.IsAvailable)
        {
            history = ReadHistory();
            if (history.Count == 0 && cloudQueueAvailable)
                history = await factoryCloud!.ReadBenchmarkHistoryAsync(ct, forceProbe) ?? [];
        }
        else if (cloudQueueAvailable)
        {
            history = await factoryCloud!.ReadBenchmarkHistoryAsync(ct, forceProbe) ?? [];
            var pendingRaw = await factoryCloud.ReadBenchmarkRequestAsync(ct, forceProbe);
            if (TryDescribePendingRequest(pendingRaw, clock.GetUtcNow()) is { } pendingSummary)
            {
                queuedForPc = true;
                summary = pendingSummary;
            }
        }
        else
        {
            history = [];
        }

        return new BenchmarkSuiteDto
        {
            LocalAvailable = local.IsAvailable,
            CloudQueueAvailable = cloudQueueAvailable,
            QueuedForPc = queuedForPc,
            Running = running,
            ActiveSummary = summary,
            ProbedAt = probedAt,
            ColabUsage = colabUsage,
            Backends = backends,
            History = history,
        };
    }

    public (BenchmarkSuiteDto? Suite, string? Problem) StartRun(BenchmarkRunRequest request)
    {
        var (modelId, skill, methods, seconds, validationProblem) = ValidateRunRequest(request);
        if (validationProblem is not null)
            return (null, validationProblem);
        if (!local.IsAvailable || local.RepoRoot is not { } root)
            return (null, "Benchmarks can only be launched when the site runs locally on your PC (http://localhost:8000).");

        var problem = LaunchLocalSuite(root, request, modelId, skill, methods, seconds);
        return problem is null ? (GetSuite(), null) : (null, problem);
    }

    public async Task<(BenchmarkSuiteDto? Suite, string? Problem)> StartRunAsync(BenchmarkRunRequest request, CancellationToken ct = default)
    {
        var (modelId, skill, methods, seconds, validationProblem) = ValidateRunRequest(request);
        if (validationProblem is not null)
            return (null, validationProblem);

        if (local.IsAvailable && local.RepoRoot is { } root)
        {
            var problem = LaunchLocalSuite(root, request, modelId, skill, methods, seconds);
            return problem is null ? (await GetSuiteAsync(forceProbe: false, ct), null) : (null, problem);
        }

        if (factoryCloud is { IsEnabled: true })
        {
            var modelName = modelId;
            var behaviourId = string.IsNullOrWhiteSpace(request.BehaviourId) ? $"{modelId}_{skill}" : request.BehaviourId.Trim();
            var behaviourTitle = string.IsNullOrWhiteSpace(request.BehaviourTitle) ? skill : request.BehaviourTitle.Trim();
            var now = clock.GetUtcNow();
            var payload = new
            {
                id = Guid.NewGuid().ToString("N")[..12],
                requested_at = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
                model_id = modelId,
                model_name = modelName,
                behaviour_id = behaviourId,
                behaviour_title = behaviourTitle,
                skill,
                methods,
                duration_seconds = seconds,
            };
            var (ok, error) = await factoryCloud.SaveBenchmarkRequestAsync(JsonSerializer.Serialize(payload, FileJson), ct);
            if (!ok)
                return (null, error ?? "Could not queue benchmark in Azure Blob Storage.");

            _ = await factoryCloud.RequestCheckAsync(now, ct);
            return (await GetSuiteAsync(forceProbe: true, ct), null);
        }

        return (null, "Benchmarks require either the local app on your PC or Azure Blob Storage configured.");
    }

    private static (string ModelId, string Skill, List<string> Methods, int Seconds, string? Problem) ValidateRunRequest(BenchmarkRunRequest request)
    {
        var modelId = request.ModelId?.Trim() ?? "";
        var skill = request.Skill?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(modelId))
            return ("", "", [], 0, "Choose a model before running a benchmark.");
        if (string.IsNullOrWhiteSpace(skill))
            return ("", "", [], 0, "Choose a behavior or skill before running a benchmark.");

        var methods = (request.Methods ?? [])
            .Where(m => ComputeBackendIds.Ordered.Contains(m, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(m => Array.IndexOf(ComputeBackendIds.Ordered, m.ToLowerInvariant()))
            .ToList();
        if (methods.Count == 0)
            return ("", "", [], 0, "Select at least one compute method to benchmark.");

        var seconds = Math.Clamp(request.DurationSeconds <= 0 ? 60 : request.DurationSeconds, 10, 300);
        return (modelId, skill, methods, seconds, null);
    }

    private string? LaunchLocalSuite(string root, BenchmarkRunRequest request, string modelId, string skill, List<string> methods, int seconds)
    {
        var scriptPath = Path.Combine(root, "scripts", "global", "unite_benchmark.py");
        if (!File.Exists(scriptPath))
            return "Benchmark runner script (scripts/global/unite_benchmark.py) was not found.";

        lock (_gate)
        {
            if (_running)
                return "A benchmark run is already in progress. Wait for it to finish before starting another.";
            _running = true;
            _activeSummary = $"Preparing {methods.Count} method(s) for {modelId} · {skill} ({seconds}s each)...";
        }

        var modelName = string.IsNullOrWhiteSpace(modelId) ? "Model" : modelId;
        var behaviourId = string.IsNullOrWhiteSpace(request.BehaviourId) ? $"{modelId}_{skill}" : request.BehaviourId.Trim();
        var behaviourTitle = string.IsNullOrWhiteSpace(request.BehaviourTitle) ? skill : request.BehaviourTitle.Trim();

        _ = Task.Run(() => ExecuteSuiteAsync(root, scriptPath, modelId, modelName, behaviourId, behaviourTitle, skill, methods, seconds));
        return null;
    }

    public bool DeleteResult(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;
        lock (_gate)
        {
            var items = ReadHistoryUnlocked();
            var removed = items.RemoveAll(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed)
                SaveHistoryUnlocked(items);
            return removed;
        }
    }

    public async Task<bool> DeleteResultAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;
        if (local.IsAvailable)
        {
            List<BenchmarkResultDto>? updated = null;
            lock (_gate)
            {
                var items = ReadHistoryUnlocked();
                if (items.RemoveAll(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)) > 0)
                {
                    SaveHistoryUnlocked(items);
                    updated = items;
                }
            }
            if (updated is not null)
            {
                if (factoryCloud is { IsEnabled: true })
                    _ = await factoryCloud.SaveBenchmarkHistoryAsync(updated, ct);
                return true;
            }
            return false;
        }

        if (factoryCloud is { IsEnabled: true })
        {
            var items = await factoryCloud.ReadBenchmarkHistoryAsync(ct, force: true) ?? [];
            if (items.RemoveAll(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)) == 0)
                return false;
            return await factoryCloud.SaveBenchmarkHistoryAsync(items, ct);
        }
        return false;
    }

    public void ClearHistory()
    {
        lock (_gate)
            SaveHistoryUnlocked([]);
    }

    public async Task ClearHistoryAsync(CancellationToken ct = default)
    {
        if (local.IsAvailable)
        {
            ClearHistory();
            if (factoryCloud is { IsEnabled: true })
                _ = await factoryCloud.SaveBenchmarkHistoryAsync([], ct);
        }
        else if (factoryCloud is { IsEnabled: true })
        {
            _ = await factoryCloud.SaveBenchmarkHistoryAsync([], ct);
        }
    }

    private static string? TryDescribePendingRequest(string? raw, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var r = doc.RootElement;
            if (Str(r, "requested_at") is not { } reqAtRaw
                || !DateTimeOffset.TryParse(reqAtRaw, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var reqAt)
                || now - reqAt > TimeSpan.FromHours(4))
            {
                return null;
            }
            var modelId = Str(r, "model_id") ?? "model";
            var behaviourTitle = Str(r, "behaviour_title") ?? Str(r, "skill") ?? "behavior";
            var seconds = Lng(r, "duration_seconds") ?? 60;
            var methodCount = r.TryGetProperty("methods", out var m) && m.ValueKind == JsonValueKind.Array ? m.GetArrayLength() : 0;
            if (methodCount == 0)
                return null;
            return $"Queued for PC: {methodCount} method(s) on {modelId} · {behaviourTitle} ({seconds}s each) — runs on next Software Factory cycle.";
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// If an active headless Google Colab GPU training run matches <paramref name="behaviourOrRunId"/>,
    /// immediately tears down the remote Colab VM via <c>scripts/gcp/colab_cli_bridge.py stop</c>.
    /// Returns null when no active Colab run matches.
    /// </summary>
    public TrainActionResponse? TryStopColabRun(string behaviourOrRunId) =>
        TryStopColabRunAsync(behaviourOrRunId).GetAwaiter().GetResult();

    /// <summary>Async variant of <see cref="TryStopColabRun"/> so callers can stop runs concurrently without blocking threads.</summary>
    public async Task<TrainActionResponse?> TryStopColabRunAsync(string behaviourOrRunId, CancellationToken ct = default)
    {
        if (!local.IsAvailable || local.RepoRoot is not { } root || string.IsNullOrWhiteSpace(behaviourOrRunId))
            return null;

        var runsRoot = Path.Combine(root, "unite", "cloud_runs");
        if (!Directory.Exists(runsRoot))
            return null;

        string? matchedRunId = null;
        string? matchedSession = null;
        foreach (var statusFile in Directory.EnumerateFiles(runsRoot, "colab_status.json", SearchOption.AllDirectories))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(statusFile));
                var r = doc.RootElement;
                if (!string.Equals(Str(r, "status"), "running", StringComparison.OrdinalIgnoreCase))
                    continue;
                var runId = Str(r, "run_id");
                var beh = Str(r, "behaviour");
                if (string.Equals(beh, behaviourOrRunId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(runId, behaviourOrRunId, StringComparison.OrdinalIgnoreCase))
                {
                    matchedRunId = runId;
                    matchedSession = Str(r, "session");
                    break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Ignore transient writes while supervisor flushes colab_status.json.
            }
        }

        if (string.IsNullOrWhiteSpace(matchedRunId))
            return null;

        return await StopColabRunByIdAsync(root, matchedRunId, matchedSession, ct);
    }

    /// <summary>
    /// Stops every active headless Google Colab GPU run belonging to <paramref name="creatureId"/> or any of its
    /// <paramref name="behaviourIds"/>. Returns one <see cref="TrainActionResponse"/> per matched active run.
    /// </summary>
    public List<TrainActionResponse> StopColabRunsForModel(string creatureId, IEnumerable<string>? behaviourIds = null) =>
        StopColabRunsForModelAsync(creatureId, behaviourIds).GetAwaiter().GetResult();

    /// <summary>
    /// Async variant of <see cref="StopColabRunsForModel"/> that stops all matched Colab runs concurrently.
    /// </summary>
    public async Task<List<TrainActionResponse>> StopColabRunsForModelAsync(
        string creatureId, IEnumerable<string>? behaviourIds = null, CancellationToken ct = default)
    {
        if (!local.IsAvailable || local.RepoRoot is not { } root || string.IsNullOrWhiteSpace(creatureId))
            return [];

        var runsRoot = Path.Combine(root, "unite", "cloud_runs");
        if (!Directory.Exists(runsRoot))
            return [];

        var behSet = behaviourIds is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(behaviourIds.Where(b => !string.IsNullOrWhiteSpace(b)), StringComparer.OrdinalIgnoreCase);
        var modelPrefix = creatureId + "_";
        var innerToken = "_" + creatureId + "_";
        var seenRuns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matched = new List<(string RunId, string? Session)>();

        foreach (var statusFile in Directory.EnumerateFiles(runsRoot, "colab_status.json", SearchOption.AllDirectories))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(statusFile));
                var r = doc.RootElement;
                if (!string.Equals(Str(r, "status"), "running", StringComparison.OrdinalIgnoreCase))
                    continue;
                var runId = Str(r, "run_id");
                if (string.IsNullOrWhiteSpace(runId) || !seenRuns.Add(runId))
                    continue;
                var creature = Str(r, "creature");
                var beh = Str(r, "behaviour");
                var matches = string.Equals(creature, creatureId, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(beh) && (behSet.Contains(beh)
                        || string.Equals(beh, creatureId, StringComparison.OrdinalIgnoreCase)
                        || beh.StartsWith(modelPrefix, StringComparison.OrdinalIgnoreCase)))
                    || runId.StartsWith(modelPrefix, StringComparison.OrdinalIgnoreCase)
                    || runId.Contains(innerToken, StringComparison.OrdinalIgnoreCase);
                if (!matches)
                    continue;

                matched.Add((runId, Str(r, "session")));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Ignore transient writes while supervisor flushes colab_status.json.
            }
        }

        if (matched.Count == 0)
            return [];

        var results = await Task.WhenAll(matched.Select(m => StopColabRunByIdAsync(root, m.RunId, m.Session, ct)));
        return [.. results];
    }

    private async Task<TrainActionResponse> StopColabRunByIdAsync(
        string root, string matchedRunId, string? matchedSession, CancellationToken ct)
    {
        var bridge = Path.Combine(root, "scripts", "gcp", "colab_cli_bridge.py");
        if (!File.Exists(bridge))
            return new TrainActionResponse { Ok = false, RunId = matchedRunId, Output = "scripts/gcp/colab_cli_bridge.py not found." };

        try
        {
            var python = FactoryControls.PythonPath(root) ?? "python";
            var result = await ProcessRunner.RunAsync(
                python,
                [bridge, "stop", "--run-id", matchedRunId],
                workingDirectory: root,
                timeout: TimeSpan.FromSeconds(35),
                closeStdin: true,
                ct: ct);
            if (!result.Started)
                return new TrainActionResponse { Ok = false, RunId = matchedRunId, Output = "Could not start Colab stop helper." };

            lock (_gate)
            {
                _cachedColabUsage = null;
                _lastColabProbeAt = null;
            }

            var ok = result.Succeeded;
            var msg = ok
                ? $"Stopped Colab GPU run {matchedRunId} and released session {matchedSession ?? "(ephemeral)"}."
                : result.TimedOut
                    ? $"Timed out stopping Colab GPU run {matchedRunId}."
                    : $"Could not stop Colab GPU run {matchedRunId}: {(string.IsNullOrWhiteSpace(result.Stderr) ? result.Stdout : result.Stderr).Trim()}";
            return new TrainActionResponse { Ok = ok, RunId = matchedRunId, Output = msg };
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            return new TrainActionResponse { Ok = false, RunId = matchedRunId, Output = ex.Message };
        }
    }

    private async Task ExecuteSuiteAsync(
        string root, string scriptPath, string modelId, string modelName,
        string behaviourId, string behaviourTitle, string skill,
        List<string> methods, int seconds)
    {
        try
        {
            var python = FactoryControls.PythonPath(root) ?? "python";
            for (var i = 0; i < methods.Count; i++)
            {
                var method = methods[i];
                lock (_gate)
                    _activeSummary = $"Running {i + 1}/{methods.Count}: {ComputeBackendIds.Label(method)} on {modelName} · {behaviourTitle} ({seconds}s probe)...";

                var result = await RunSingleMethodAsync(root, python, scriptPath, modelId, modelName, behaviourId, behaviourTitle, skill, method, seconds);
                List<BenchmarkResultDto> snapshot;
                lock (_gate)
                {
                    var history = ReadHistoryUnlocked();
                    history.Insert(0, result);
                    if (history.Count > 200)
                        history.RemoveRange(200, history.Count - 200);
                    SaveHistoryUnlocked(history);
                    snapshot = [.. history];
                }
                if (factoryCloud is { IsEnabled: true })
                    _ = factoryCloud.SaveBenchmarkHistoryAsync(snapshot, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Benchmark suite failed unexpectedly");
        }
        finally
        {
            lock (_gate)
            {
                _running = false;
                _activeSummary = null;
            }
        }
    }

    private async Task<BenchmarkResultDto> RunSingleMethodAsync(
        string root, string python, string scriptPath, string modelId, string modelName,
        string behaviourId, string behaviourTitle, string skill, string method, int seconds)
    {
        var baseResult = new BenchmarkResultDto
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            RecordedAt = clock.GetUtcNow(),
            ModelId = modelId,
            ModelName = modelName,
            BehaviourId = behaviourId,
            BehaviourTitle = behaviourTitle,
            Skill = skill,
            MethodId = method,
            MethodLabel = ComputeBackendIds.Label(method),
            CostPerHourUsd = ComputeBackendIds.DefaultCostPerHourUsd(method),
            ProjectedFullSteps = 10_000_000,
        };

        try
        {
            var result = await ProcessRunner.RunAsync(
                python,
                [
                    scriptPath, "--run", "--model", modelId, "--skill", skill,
                    "--method", method, "--seconds", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ],
                workingDirectory: root,
                timeout: TimeSpan.FromSeconds(seconds + 180));
            if (!result.Started)
            {
                baseResult.Status = "failed";
                baseResult.Note = "Could not start Python benchmark process.";
                return baseResult;
            }
            if (result.TimedOut)
            {
                baseResult.Status = "failed";
                baseResult.Note = $"Benchmark timed out after {seconds + 180}s.";
                return baseResult;
            }

            var stdout = result.Stdout;
            var stderr = result.Stderr;
            var jsonLine = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .LastOrDefault(l => l.StartsWith(JsonPrefix, StringComparison.Ordinal));

            if (jsonLine is null)
            {
                baseResult.Status = "failed";
                baseResult.Note = string.IsNullOrWhiteSpace(stderr)
                    ? $"Runner exited {result.ExitCode} without JSON output."
                    : stderr.Trim()[^Math.Min(260, stderr.Trim().Length)..];
                return baseResult;
            }

            using var doc = JsonDocument.Parse(jsonLine[JsonPrefix.Length..]);
            var r = doc.RootElement;
            baseResult.Status = Str(r, "status") ?? "failed";
            baseResult.Hardware = Str(r, "hardware") ?? "";
            baseResult.DurationSeconds = Dbl(r, "duration_seconds") ?? 0;
            baseResult.StepsCompleted = Lng(r, "steps_completed") ?? 0;
            baseResult.StepsPerSecond = Dbl(r, "steps_per_second") ?? 0;
            baseResult.IterationsCompleted = (int)(Lng(r, "iterations_completed") ?? 0);
            baseResult.ProjectedFullSteps = Lng(r, "projected_full_steps") ?? 10_000_000;
            baseResult.ProjectedFullMinutes = Dbl(r, "projected_full_minutes");
            baseResult.CostPerHourUsd = Dbl(r, "cost_per_hour_usd") ?? baseResult.CostPerHourUsd;
            baseResult.ProjectedFullCostUsd = Dbl(r, "projected_full_cost_usd");
            baseResult.Note = Str(r, "note");
            return baseResult;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or JsonException)
        {
            baseResult.Status = "failed";
            baseResult.Note = ex.Message;
            return baseResult;
        }
    }

    private List<ComputeBackendStatusDto> ProbeRawBackends(bool forceRefresh = false)
    {
        var isLocal = local.IsAvailable;
        var hasGpu = laptop.HasGpu;
        var arch = RuntimeInformation.OSArchitecture.ToString();
        var cores = Environment.ProcessorCount;

        var colab = GetColabUsage(forceRefresh);
        var colabReady = isLocal && colab.Authenticated && (colab.BalanceCu is null || colab.BalanceCu >= 10.0);
        var colabReason = !isLocal
            ? "Requires running locally on your PC with google-colab-cli authenticated."
            : colabReady
                ? colab.BalanceCu is { } bal
                    ? colab.RateCuPerHr is { } rate and > 0.05
                        ? $"Headless Colab CLI ready ({bal:F2} CU · ~{bal / rate:F1}h left at {rate:F2} CU/hr · {colab.ActiveAssignments ?? 0} active)."
                        : $"Headless Colab CLI ready ({bal:F2} CU · ~{bal / 11.77:F1}h A100 / ~{bal / 4.82:F1}h L4 left · {colab.ActiveAssignments ?? 0} active)."
                    : "Headless Colab CLI authenticated (A100 / L4 GPU · $0 extra)."
                : colab.Authenticated && colab.BalanceCu is { } lowBal
                    ? $"Colab balance below 10 CU safety floor ({lowBal:F2} CU remaining)."
                    : colab.Error ?? "Sign in once with google-colab-cli (ADC or OAuth2) to enable unattended Colab GPU runs.";

        // Check GCP config (cloud_jobs.json) and gcloud presence
        var gcpGpuEnabled = false;
        var gcpProject = "po-rl-training-7106";
        var cpuVm = "po-rl-cpu";
        if (local.RepoRoot is { } root)
        {
            var jobsPath = Path.Combine(root, "scripts", "gcp", "cloud_jobs.json");
            if (File.Exists(jobsPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(jobsPath));
                    if (doc.RootElement.TryGetProperty("defaults", out var d))
                    {
                        gcpGpuEnabled = d.TryGetProperty("gpu_enabled", out var g) && g.ValueKind == JsonValueKind.True;
                        if (d.TryGetProperty("project", out var p) && p.ValueKind == JsonValueKind.String)
                            gcpProject = p.GetString() ?? gcpProject;
                        if (d.TryGetProperty("cpu_vm", out var c) && c.ValueKind == JsonValueKind.String)
                            cpuVm = c.GetString() ?? cpuVm;
                    }
                }
                catch (Exception ex) when (ex is IOException or JsonException) { /* ignore */ }
            }
        }

        var gcloudAvailable = isLocal && FindGcloud() is not null;

        return
        [
            new ComputeBackendStatusDto
            {
                Id = ComputeBackendIds.ColabGpu,
                Label = ComputeBackendIds.Label(ComputeBackendIds.ColabGpu),
                ShortLabel = ComputeBackendIds.ShortLabel(ComputeBackendIds.ColabGpu),
                SpeedRank = 1,
                Available = colabReady,
                Hardware = "Google Colab Ultra GPU (A100 / L4)",
                Reason = colabReason,
                CostPerHourUsd = 0.0,
            },
            new ComputeBackendStatusDto
            {
                Id = ComputeBackendIds.LaptopGpu,
                Label = ComputeBackendIds.Label(ComputeBackendIds.LaptopGpu),
                ShortLabel = ComputeBackendIds.ShortLabel(ComputeBackendIds.LaptopGpu),
                SpeedRank = 2,
                Available = hasGpu,
                Hardware = hasGpu ? "Local NVIDIA GPU (MuJoCo Warp)" : $"{arch} · no NVIDIA GPU",
                Reason = hasGpu
                    ? "NVIDIA GPU detected — fastest local backend (MuJoCo Warp, $0/hr)."
                    : isLocal
                        ? $"Not available on this {arch} laptop (no NVIDIA GPU detected)."
                        : "Requires running locally on a PC with an NVIDIA GPU.",
                CostPerHourUsd = 0.0,
            },
            new ComputeBackendStatusDto
            {
                Id = ComputeBackendIds.GcpGpu,
                Label = ComputeBackendIds.Label(ComputeBackendIds.GcpGpu),
                ShortLabel = ComputeBackendIds.ShortLabel(ComputeBackendIds.GcpGpu),
                SpeedRank = 3,
                Available = gcloudAvailable && gcpGpuEnabled,
                Hardware = "Google Cloud Spot GPU (L4 / T4 / A100)",
                Reason = !gcloudAvailable
                    ? "Requires local gcloud CLI authentication."
                    : gcpGpuEnabled
                        ? $"GCP GPU enabled on {gcpProject}."
                        : $"GCP GPU quota is 0 on {gcpProject} (NOT_ENOUGH_USAGE_HISTORY).",
                CostPerHourUsd = ComputeBackendIds.DefaultCostPerHourUsd(ComputeBackendIds.GcpGpu),
            },
            new ComputeBackendStatusDto
            {
                Id = ComputeBackendIds.GcpCpu,
                Label = ComputeBackendIds.Label(ComputeBackendIds.GcpCpu),
                ShortLabel = ComputeBackendIds.ShortLabel(ComputeBackendIds.GcpCpu),
                SpeedRank = 4,
                Available = gcloudAvailable,
                Hardware = $"GCP Spot CPU ({cpuVm})",
                Reason = gcloudAvailable
                    ? $"Ready via gcloud on {gcpProject} ({cpuVm} · ~$0.08/hr)."
                    : "Requires local gcloud CLI authentication.",
                CostPerHourUsd = ComputeBackendIds.DefaultCostPerHourUsd(ComputeBackendIds.GcpCpu),
            },
            new ComputeBackendStatusDto
            {
                Id = ComputeBackendIds.LaptopCpu,
                Label = ComputeBackendIds.Label(ComputeBackendIds.LaptopCpu),
                ShortLabel = ComputeBackendIds.ShortLabel(ComputeBackendIds.LaptopCpu),
                SpeedRank = 5,
                Available = isLocal,
                Hardware = $"{arch} · {cores} logical cores",
                Reason = isLocal
                    ? (laptop.IsArm64
                        ? $"Available locally ({arch} emulated x64 CPU · $0/hr; slower than cloud CPU)."
                        : $"Available locally ({cores} CPU cores · $0/hr).")
                    : "Requires running the app locally on your PC.",
                CostPerHourUsd = 0.0,
            },
        ];
    }

    private static string? FindGcloud()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var defaultPath = Path.Combine(localAppData, "Google", "Cloud SDK", "google-cloud-sdk", "bin", "gcloud.cmd");
        if (File.Exists(defaultPath))
            return defaultPath;
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in new[] { "gcloud.cmd", "gcloud" })
            {
                var full = Path.Combine(dir.Trim(), name);
                if (File.Exists(full))
                    return full;
            }
        }
        return null;
    }

    private string? HistoryPath => local.RepoRoot is { } root
        ? Path.Combine(root, HistoryRelativePath.Replace('/', Path.DirectorySeparatorChar))
        : null;

    private List<BenchmarkResultDto> ReadHistory()
    {
        lock (_gate)
            return ReadHistoryUnlocked();
    }

    private List<BenchmarkResultDto> ReadHistoryUnlocked()
    {
        var path = HistoryPath;
        if (path is null || !File.Exists(path))
            return [];
        try
        {
            var items = JsonSerializer.Deserialize<List<BenchmarkResultDto>>(File.ReadAllText(path), FileJson);
            return items?.OrderByDescending(r => r.RecordedAt).ToList() ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private void SaveHistoryUnlocked(List<BenchmarkResultDto> items)
    {
        var path = HistoryPath;
        if (path is null)
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(items, FileJson));
        File.Move(temp, path, overwrite: true);
    }

    private ColabUsageDto ProbeColabUsage()
    {
        if (!local.IsAvailable || local.RepoRoot is not { } root)
            return new ColabUsageDto { Installed = false, Authenticated = false, Error = "Live Colab balance is only queried when running locally." };

        var bridge = Path.Combine(root, "scripts", "gcp", "colab_cli_bridge.py");
        if (!File.Exists(bridge))
            return new ColabUsageDto { Installed = false, Authenticated = false, Error = "scripts/gcp/colab_cli_bridge.py not found." };

        try
        {
            var python = FactoryControls.PythonPath(root) ?? "python";
            var result = ProcessRunner.RunAsync(
                python,
                [bridge, "usage", "--json"],
                workingDirectory: root,
                timeout: TimeSpan.FromSeconds(15),
                closeStdin: true).GetAwaiter().GetResult();
            if (!result.Started)
                return new ColabUsageDto { Installed = false, Authenticated = false, Error = "Could not start Colab CLI probe." };
            if (result.TimedOut)
                return new ColabUsageDto { Installed = true, Authenticated = false, Error = "Timed out querying Colab usage." };

            var line = result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).LastOrDefault(l => l.StartsWith('{'));
            if (line is null)
                return new ColabUsageDto { Installed = true, Authenticated = false, Error = "Colab usage probe returned no JSON." };

            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            DateTimeOffset? probedAt = null;
            if (Str(r, "probed_at") is { } s && DateTimeOffset.TryParse(s, out var dto))
                probedAt = dto;
            return new ColabUsageDto
            {
                Installed = r.TryGetProperty("installed", out var inst) && inst.ValueKind == JsonValueKind.True,
                Authenticated = r.TryGetProperty("authenticated", out var auth) && auth.ValueKind == JsonValueKind.True,
                AuthMode = Str(r, "auth_mode"),
                BalanceCu = Dbl(r, "balance_cu"),
                RateCuPerHr = Dbl(r, "rate_cu_per_hr"),
                ActiveAssignments = Lng(r, "active_assignments") is { } n ? (int)n : null,
                ProbedAt = probedAt,
                LoginCommand = Str(r, "login_command"),
                Error = Str(r, "error"),
            };
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or JsonException)
        {
            return new ColabUsageDto { Installed = false, Authenticated = false, Error = ex.Message };
        }
    }

    private static ColabUsageDto CloneColab(ColabUsageDto c) => new()
    {
        Installed = c.Installed,
        Authenticated = c.Authenticated,
        AuthMode = c.AuthMode,
        BalanceCu = c.BalanceCu,
        RateCuPerHr = c.RateCuPerHr,
        ActiveAssignments = c.ActiveAssignments,
        ProbedAt = c.ProbedAt,
        LoginCommand = c.LoginCommand,
        Error = c.Error,
    };

    private static List<ComputeBackendStatusDto> Clone(List<ComputeBackendStatusDto> list) =>
        list.Select(b => new ComputeBackendStatusDto
        {
            Id = b.Id,
            Label = b.Label,
            ShortLabel = b.ShortLabel,
            SpeedRank = b.SpeedRank,
            Available = b.Available,
            Enabled = b.Enabled,
            Selected = b.Selected,
            Reason = b.Reason,
            Hardware = b.Hardware,
            CostPerHourUsd = b.CostPerHourUsd,
        }).ToList();

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? Dbl(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : null;

    private static long? Lng(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;
}
