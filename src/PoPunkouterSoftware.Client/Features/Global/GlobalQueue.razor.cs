using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using PoPunkouterSoftware.Shared;
using Radzen;

namespace PoPunkouterSoftware.Client;

public partial class GlobalQueue
{

    private const string PlanKey = "po.global.queue";
    private const int PastRunCap = 10;

    private static readonly (string Key, string Label)[] Filters =
        [("all", "All"), ("ready", "Ready"), ("blocked", "Blocked"), ("gpu", "GPU"), ("cpu", "CPU")];

    /// <summary>?filter=ready|blocked|gpu|cpu opens the catalog already filtered (the tiles link here).</summary>
    [SupplyParameterFromQuery(Name = "filter")] public string? FilterQuery { get; set; }

    /// <summary>?found=1 opens "Found in the repos".</summary>
    [SupplyParameterFromQuery(Name = "found")] public string? FoundQuery { get; set; }

    private readonly Dictionary<string, double> _cloudHours = new(StringComparer.Ordinal);

    // Repo name → (remote, slug) from the fleet snapshot, for GitHub links; empty until it loads.
    private Dictionary<string, (string? Remote, string? Slug)> _gitHub = new(StringComparer.OrdinalIgnoreCase);
    private GlobalQueueDto? _queue;
    private GlobalQueuePlanDto _plan = new();
    private bool _loading = true;
    private string? _error;
    private string? _output;
    private string? _confirmCloud;
    private bool _confirmStopAll;
    private string? _confirmItem;
    private string _filter = "all";
    private bool _busy;
    private bool _confirmLaunch;
    private bool _allRuns;
    private bool _foundOpen;
    private string? _queueJson;
    private TrainingStatus? _trainingStatus;

    private IEnumerable<GlobalTrainJobDto> CatalogJobs => _queue!.Jobs.Where(j => _filter switch
    {
        "ready" => IsReady(j),
        "blocked" => IsBlocked(j),
        "gpu" => string.Equals(j.Device, "gpu", StringComparison.OrdinalIgnoreCase),
        "cpu" => string.Equals(j.Device, "cpu", StringComparison.OrdinalIgnoreCase),
        _ => true,
    });

    private int BlockedCount => _queue?.Jobs.Count(IsBlocked) ?? 0;

    private double TotalHours => _plan.Jobs.Sum(j => j.Hours) + _plan.Jobs.Count * _plan.GapMin / 60.0;

    private string RunCommand =>
        $@"powershell -ExecutionPolicy Bypass -File scripts\global\run_gpu_queue.ps1 -QueueFile scripts\global\.local\queues\{SafeName(_plan.Name)}.json";

    private static bool IsReady(GlobalTrainJobDto job) => job.Missing is { Count: 0 };

    private static bool IsBlocked(GlobalTrainJobDto job) => job.Missing is { Count: > 0 };

    private static StatusTone UrgencyTone(int urgency) => urgency >= 60 ? StatusTone.Bad : urgency >= 35 ? StatusTone.Warn : StatusTone.Good;

    private static string Hours(double hours) => hours.ToString("0.##", CultureInfo.InvariantCulture);

    private static string SafeName(string? name)
    {
        var clean = new string((name ?? "").Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray());
        return clean.Length == 0 ? "tonight" : clean[..Math.Min(40, clean.Length)];
    }

    /// <summary>A run folder's name (<c>yyyyMMdd_HHmmss</c>, PC local time) in the shared /global stamp format.</summary>
    private static string RunTime(string stamp) =>
        DateTime.TryParseExact(stamp, "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var when)
            ? GlobalFormat.Stamp(new DateTimeOffset(when))
            : stamp;

    /// <summary>A repo file on GitHub, from the repo's slug or remote in the fleet snapshot; null when unknown.</summary>
    private string? RepoFileUrl(string repo, string path) =>
        _gitHub.TryGetValue(repo, out var git) ? GlobalFormat.GitHubPath(git.Remote, git.Slug, path) : null;

    /// <summary>A workspace-relative job source (<c>PoBox/docs/train.md</c>) on GitHub.</summary>
    private string? SourceUrl(string source)
    {
        var path = source.Replace('\\', '/');
        return RepoFileUrl(GlobalFormat.RepoOf(path), path[(path.IndexOf('/') + 1)..]);
    }

    private GlobalTrainJobDto? Job(string id) => _queue?.Jobs.FirstOrDefault(j => j.Id == id);

    /// <summary>The repo's cloud job, preferring one that can launch now (CPU, or GPU once quota exists).</summary>
    private GlobalCloudJobDto? CloudJobFor(string repo) =>
        _queue?.CloudJobs
            .Where(j => string.Equals(j.Repo ?? j.Source, repo, StringComparison.OrdinalIgnoreCase))
            .OrderBy(j => IsCloudBlocked(j) ? 1 : 0)
            .FirstOrDefault();

    private bool CloudReady => _queue?.CloudTrainingMode is "gcp-api" or "gcloud-login";

    private bool GpuEnabled => _queue?.CloudSettings?.GpuEnabled ?? false;

    private string GpuOffNote => _queue?.CloudSettings?.GpuNote ?? "the Google Cloud project has no GPU quota; train GPU jobs on the PC.";

    private bool IsCloudBlocked(GlobalCloudJobDto job) => IsGpuJob(job) && !GpuEnabled;

    private static bool IsGpuJob(GlobalCloudJobDto job) => !string.Equals(job.Device, "cpu", StringComparison.OrdinalIgnoreCase);

    private static string DeviceLabel(GlobalCloudJobDto job) => IsGpuJob(job) ? "GPU" : "CPU";

    private GlobalCloudProfileDto? ProfileFor(GlobalCloudJobDto job) =>
        _queue?.CloudSettings?.Profiles.GetValueOrDefault(IsGpuJob(job) ? "gpu" : "cpu");

    private string ProfileText(GlobalCloudJobDto job) =>
        ProfileFor(job) is { } p
            ? $"Spot {string.Join(" / ", p.MachineTypes)} in {string.Join(", ", p.Zones)}{(p.ApproxUsdPerHour is { } usd ? $" · ~${usd.ToString("0.00", CultureInfo.InvariantCulture)}/h" : "")}"
            : $"Spot {DeviceLabel(job)} VM";

    private string CostText(GlobalCloudJobDto job, double hours) =>
        ProfileFor(job)?.ApproxUsdPerHour is { } usd ? $", ~${(usd * hours).ToString("0.00", CultureInfo.InvariantCulture)}" : "";

    private List<GlobalDiscoveredTrainerDto> NewTrainers =>
        _queue?.Discovered.Where(t => !t.InCatalog).ToList() ?? [];

    private double CloudHoursFor(GlobalCloudJobDto job) =>
        _cloudHours.TryGetValue(job.Id, out var hours) ? hours : job.Hours ?? 1;

    protected override void OnParametersSet()
    {
        if (FilterQuery is { } f && Filters.Any(x => x.Key == f))
            _filter = f;
        if (FoundQuery is { Length: > 0 })
            _foundOpen = true;
    }

    // ─── tonight's queue (kept in this browser) ───────────────────────────────

    private void Add(string id)
    {
        if (Job(id) is not { } job)
            return;

        _plan.Jobs.Add(new LocalHelperQueueItem { Id = id, Hours = job.DefaultHours ?? 1 });
        Changed();
    }

    private void SetHours(int index, double hours)
    {
        _plan.Jobs[index].Hours = Math.Clamp(hours, 0.1, 24);
        Changed();
    }

    private void MoveUp(int index)
    {
        if (index <= 0)
            return;

        (_plan.Jobs[index - 1], _plan.Jobs[index]) = (_plan.Jobs[index], _plan.Jobs[index - 1]);
        Changed();
    }

    private void Remove(int index)
    {
        _plan.Jobs.RemoveAt(index);
        Changed();
    }

    private void Changed()
    {
        _confirmLaunch = false;
        _queueJson = null;
        _ = SavePlanAsync();
    }

    private Task SavePlanAsync() =>
        Storage.SetJsonAsync(PlanKey, _plan, GlobalJsonContext.Default.GlobalQueuePlanDto);

    private async Task LoadPlanAsync()
    {
        var plan = await Storage.GetJsonAsync(PlanKey, GlobalJsonContext.Default.GlobalQueuePlanDto);
        if (plan is not null)
        {
            plan.Jobs ??= [];
            plan.Jobs.RemoveAll(j => string.IsNullOrEmpty(j.Id));
            plan.Name = SafeName(plan.Name);
            _plan = plan;
        }

        _queueJson = null;
    }

    /// <summary>The queue file, serialized once per plan change (not on every render).</summary>
    private string QueueJsonText => _queueJson ??= QueueJson();

    /// <summary>The queue file in the shape run_gpu_queue.ps1 reads (the same one the helper writes).</summary>
    private string QueueJson()
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("name", SafeName(_plan.Name));
            w.WriteString("created", DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
            w.WriteNumber("cool_temp", _plan.CoolTemp);
            w.WriteNumber("cool_max_wait_min", 20);
            w.WriteNumber("gap_min", _plan.GapMin);
            w.WriteBoolean("refresh_after", _plan.RefreshAfter);
            w.WriteStartArray("jobs");
            foreach (var item in _plan.Jobs)
            {
                if (Job(item.Id) is not { } job)
                    continue;

                w.WriteStartObject();
                w.WriteString("id", job.Id);
                w.WriteString("repo", job.Repo);
                w.WriteString("cwd", job.Cwd);
                w.WriteString("command", job.Command);
                w.WriteBoolean("self_limiting", job.SelfLimiting);
                if (job.StopFile is { Length: > 0 } stop)
                    w.WriteString("stop_file", stop);
                else
                    w.WriteNull("stop_file");
                w.WriteString("device", job.Device);
                w.WriteStartArray("requires");
                foreach (var path in job.Requires)
                    w.WriteStringValue(path);
                w.WriteEndArray();
                w.WriteNumber("hours", Math.Clamp(item.Hours, 0.1, 24));
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private async Task Download()
    {
        try
        {
            // A fresh file: its "created" stamp is now, not when the plan last changed.
            await SafeJsInterop.TryInvokeVoidAsync(JS, "downloadTextFile", $"{SafeName(_plan.Name)}.json", QueueJson(), "application/json");
            _output = $"Downloaded {SafeName(_plan.Name)}.json. Move it into scripts\\global\\.local\\queues\\ and run:\n{RunCommand}";
        }
        catch (JSException)
        {
            _output = "The browser blocked the download. Copy the JSON from \"Queue JSON\" below instead.";
        }
    }

    private async Task CopyRunCommand()
    {
        var copied = await Clipboard.CopyAsync(RunCommand);

        _output = copied ? "Run command copied." : $"Copy failed. The command:\n{RunCommand}";
    }

    // ─── Direct API training (local when running locally; cloud always available) ─

    private LocalTrainRequest BuildLocalRequest(bool saveOnly, bool dry) => new()
    {
        Name = SafeName(_plan.Name),
        CoolTemp = _plan.CoolTemp,
        GapMin = _plan.GapMin,
        RefreshAfter = _plan.RefreshAfter,
        SaveOnly = saveOnly,
        Dry = dry,
        Jobs = _plan.Jobs.Select(j => new LocalHelperQueueItem { Id = j.Id, Hours = Math.Clamp(j.Hours, 0.1, 24) }).ToList(),
    };

    private async Task RunActionAsync(Func<CancellationToken, Task<TrainActionResponse>> call, bool showProgress = false)
    {
        _busy = true;
        _output = "Working…";
        StateHasChanged();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var result = await call(cts.Token);
            _output = result.Output;
            if (result.Ok)
            {
                Notifications.Success("Training request", result.Output);
                if (showProgress && result.RunId is { Length: > 0 })
                    _trainingStatus?.OpenProgress(result.RunId);
            }
            else
                Notifications.Error("Training request failed", result.Output);
        }
        catch (Exception ex)
        {
            _output = FriendlyError.Describe(ex);
            Notifications.Error("Training request failed", _output);
        }
        finally
        {
            _busy = false;
        }
    }

    private Task Save() => RunActionAsync(ct => Api.TrainLocalAsync(BuildLocalRequest(saveOnly: true, dry: false), ct));

    private Task Launch(bool dry)
    {
        _confirmLaunch = false;
        return RunActionAsync(ct => Api.TrainLocalAsync(BuildLocalRequest(saveOnly: false, dry: dry), ct), showProgress: !dry);
    }

    private Task TrainOneLocal(GlobalTrainJobDto job, bool dry)
    {
        _confirmItem = null;
        var req = new LocalTrainRequest
        {
            Name = SafeName(job.Id),
            CoolTemp = _plan.CoolTemp,
            GapMin = _plan.GapMin,
            RefreshAfter = _plan.RefreshAfter,
            Dry = dry,
            Jobs = [new LocalHelperQueueItem { Id = job.Id ?? "", Hours = Math.Clamp(job.DefaultHours ?? 2, 0.1, 24) }],
        };
        return RunActionAsync(ct => Api.TrainLocalAsync(req, ct), showProgress: !dry);
    }

    private Task SendToCloud(GlobalCloudJobDto job, bool dry)
    {
        _confirmCloud = null;
        _confirmItem = null;
        var req = new CloudTrainRequest
        {
            Action = "run",
            JobId = job.Id,
            Hours = CloudHoursFor(job),
            Dry = dry,
        };
        return RunActionAsync(ct => Api.TrainCloudAsync(req, ct), showProgress: !dry);
    }

    private Task CloudVmAction(string action)
    {
        _confirmStopAll = false;
        return RunActionAsync(ct => Api.TrainCloudAsync(new CloudTrainRequest { Action = action }, ct));
    }

    protected override async Task OnInitializedAsync()
    {
        await LoadAsync();
    }

    /// <summary>Loads the page's data; the error banner's Retry calls it again.</summary>
    private async Task LoadAsync()
    {
        _loading = true;
        _error = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            _queue = await Api.GetGlobalQueueAsync(cts.Token);
            await LoadPlanAsync();
        }
        catch (Exception ex)
        {
            _error = FriendlyError.Describe(ex);
        }
        finally
        {
            _loading = false;
        }

        if (_queue is not null)
            await LoadGitHubAsync();
    }

    /// <summary>
    /// GitHub links come from each repo's own slug/remote in the fleet snapshot (shared, cached per
    /// session). Without it the paths are plain text; the page itself does not depend on it.
    /// </summary>
    private async Task LoadGitHubAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var fleet = await Api.GetGlobalFleetAsync(cts.Token);
            _gitHub = (fleet?.Repos ?? [])
                .Where(r => GlobalFormat.Slug(r.Git.Remote, r.Git.Slug) is not null)
                .GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => (g.First().Git.Remote, g.First().Git.Slug), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or NotSupportedException)
        {
            _gitHub = new(StringComparer.OrdinalIgnoreCase);
        }
    }
}
