using PoPunkouterSoftware.Shared;
using Microsoft.AspNetCore.Components;

namespace PoPunkouterSoftware.Client;

public partial class BehaviourTrainingPanel
{
    [Parameter, EditorRequired] public string BehaviourId { get; set; } = "";

    /// <summary>Raised after a start or stop, so the page can reload its list (the status may have moved).</summary>
    [Parameter] public EventCallback OnChanged { get; set; }

    /// <summary>Watch one Complete version in 3D (its policy hash).</summary>
    [Parameter] public EventCallback<string> OnWatch { get; set; }

    /// <summary>Open the 3D view on this behaviour's newest brain, in one test condition when given.</summary>
    [Parameter] public EventCallback<string?> OnOpenTest { get; set; }

    private sealed record PanelResult(string Kind, bool Ok, string Summary, string? Details, bool OpenDetails = false);

    private const string ScratchWarning =
        "From scratch: a short run will not learn. The R1 stand from scratch on 10M steps (102 GPU iterations, 2026-12-03) passed 6 of 10 test conditions and fell 31 times a minute.";

    private PanelResult? _result;
    private bool _targetChosen;
    private UniteBehaviourDetailDto? _detail;
    private BehaviourTrainRequest _request = new() { Pipeline = true };
    private GlobalSpeedDto? _speed;
    private readonly CancellationTokenSource _dispose = new();
    private Task? _livePoll;
    private BehaviourRunProgressDto? _liveProgress;
    private bool _loading = true;
    private double? _loadProgress;
    private string _loadDetail = "Loading behaviour & sessions…";
    private bool _busy;
    private string? _error;
    private string? _improve;

    public static string FirstLine(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? "Done."
            : text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "Done.";

    private string StartSummary => _request.Target == TrainingTargets.Cloud
        ? UniteTrainingDefaults.Describe(TrainingTargets.Cloud, _request.Hours)
        : UniteTrainingDefaults.Describe(TrainingTargets.Laptop, _request.Hours) + (Estimate is { } e ? $", about {SpeedFormat.Duration(e.Hours)}" : "");

    private string? Model => _detail?.Behaviour.Creature is { Length: > 0 } c ? c : _detail is null ? null : GlobalBrainStore.DefaultCreature;

    private int ScheduleIterations => TrainingSchedule.PlannedIterations(OnGpu, _request.Quick, _detail?.Behaviour.Skill, _detail?.Behaviour.MinTrainingHours);

    private long ScheduleSteps => ScheduleIterations * TrainingSchedule.StepsPerIteration(OnGpu);

    private BehaviourSeedDto? Seed => _detail?.StartFrom.FirstOrDefault(f => f.Target == _request.Target);

    private bool OnGpu => _request.Target == TrainingTargets.Laptop && _detail is { LaptopGpu: true };

    private bool TargetUnavailable =>
        (_request.Target == TrainingTargets.Laptop && _detail is not { LaptopAvailable: true })
        || (_request.Target == TrainingTargets.Cloud && _detail?.CloudMode == "unconfigured");

    private string ScheduleText
    {
        get
        {
            if (OnGpu)
            {
                if (_request.Quick)
                    return TrainingSchedule.GpuQuickSummary;
                return ScheduleIterations == TrainingSchedule.GpuIterations
                    ? TrainingSchedule.GpuSummary
                    : $"{ScheduleIterations:N0} iterations × {TrainingSchedule.GpuNumEnvs} worlds × {TrainingSchedule.GpuStepsPerEnv} steps = {SpeedFormat.Steps(ScheduleSteps)} steps on the laptop GPU (release tier)";
            }
            if (_request.Quick)
                return TrainingSchedule.QuickSummary;
            return ScheduleIterations == TrainingSchedule.Iterations
                ? TrainingSchedule.Summary
                : $"{ScheduleIterations:N0} iterations × {TrainingSchedule.NumEnvs} envs × {TrainingSchedule.StepsPerEnv} steps = {SpeedFormat.Steps(ScheduleSteps)} steps (release tier)";
        }
    }

    private GlobalSpeedPlaceDto? CloudPlace => Best(p => p.Kind == "cloud" && p.Backend == "cpu");

    private List<(string Label, GlobalSpeedPlaceDto Place, string? Target)> SpeedRows
    {
        get
        {
            var rows = new List<(string, GlobalSpeedPlaceDto, string?)>();
            if (CloudPlace is { } cloud) rows.Add(("Google Cloud", cloud, TrainingTargets.Cloud));
            var laptopGpu = _detail is { LaptopGpu: true };
            if (Best(p => p.Kind is "laptop" or "pc" && p.Backend == "cpu") is { } laptop) rows.Add(("Laptop CPU", laptop, laptopGpu ? null : TrainingTargets.Laptop));
            if (Best(p => p.Backend == "warp") is { } gpu) rows.Add(("Laptop GPU", gpu, laptopGpu ? TrainingTargets.Laptop : null));
            return rows;
        }
    }

    private (double Hours, string Basis)? Estimate
    {
        get
        {
            if (_speed is null || _detail is null)
                return null;
            var backend = OnGpu ? "warp" : "cpu";
            bool KindMatches(string? kind) => _request.Target == TrainingTargets.Cloud ? kind == "cloud" : kind is "laptop" or "pc";
            var kinds = _speed.Places.GroupBy(p => p.Name).ToDictionary(g => g.Key, g => g.First().Kind);
            var own = _speed.Runs
                .Where(r => r.Creature == Model && r.Backend == backend && r.StepsPerS > 0 && KindMatches(kinds.GetValueOrDefault(r.Place)))
                .Select(r => r.StepsPerS)
                .Order()
                .ToList();
            if (own.Count > 0)
            {
                var median = own[own.Count / 2];
                return (ScheduleSteps / median / 3600, $"this model's recorded speed ({SpeedFormat.Rate(median)}, {own.Count} run{(own.Count == 1 ? "" : "s")})");
            }

            return SpeedRows.FirstOrDefault(r => r.Target == _request.Target) is { Place: { MedianStepsPerS: > 0 } place }
                ? (ScheduleSteps / place.MedianStepsPerS / 3600, $"{place.Name}'s median speed (all models)")
                : null;
        }
    }

    private GlobalSpeedPlaceDto? Best(Func<GlobalSpeedPlaceDto, bool> match) =>
        _speed?.Places.Where(p => p.MedianStepsPerS > 0 && match(p)).MaxBy(p => p.MedianStepsPerS);

    private static string SeedText(BehaviourSeedDto seed) =>
        (seed.Kind switch
        {
            "version" => $"v{seed.Version} (run {seed.RunId}), the Complete version this improves",
            "own" => $"{seed.RunId}, this behaviour's best brain",
            "archetype" => $"{seed.RunId}, cross-model transfer from {UniteStepper.ModelName(seed.Creature ?? "")} ({seed.BehaviourTitle}, skill {seed.Skill})",
            _ => $"{seed.RunId}, the best brain of the same model ({seed.BehaviourTitle}, skill {seed.Skill})",
        }) + (seed.CornersHeld is { } held && seed.Corners is { } of ? $", {held}/{of} test conditions passed" : "");

    protected override async Task OnParametersSetAsync() => await LoadAsync();

    private async Task RefreshNowAsync()
    {
        await LoadAsync();
        await RefreshLiveAsync();
    }

    private async Task LoadAsync()
    {
        _loading = true;
        _loadProgress = null;
        _loadDetail = "Loading behaviour & sessions…";
        _error = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var detail = await Api.GetBehaviourAsync(BehaviourId, cts.Token);
            _loadProgress = 45;
            _loadDetail = "Loading speed estimates…";
            if (_detail is null)
                await InvokeAsync(StateHasChanged);
            if (detail is { } d && !_targetChosen)
            {
                _request.Target = UniteTrainingDefaults.Target(d);
                _targetChosen = true;
            }
            else if (detail is { LaptopAvailable: false })
            {
                _request.Target = TrainingTargets.Cloud;
            }
            try
            {
                _speed = await Api.GetGlobalSpeedAsync(cts.Token);
            }
            catch (Exception) when (!cts.IsCancellationRequested)
            {
                _speed = null;
            }
            if (detail?.Sessions.Any(s => s.State == SessionStates.Running) == true)
            {
                _loadProgress = 75;
                _loadDetail = "Fetching live progress…";
                if (_detail is null)
                    await InvokeAsync(StateHasChanged);
                _detail = detail;
                await RefreshLiveAsync();
                _livePoll ??= PollLiveAsync();
            }
            else
            {
                _detail = detail;
                _liveProgress = null;
            }
            _loadProgress = 100;
        }
        catch (Exception ex)
        {
            _error = FriendlyError.Describe(ex);
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task PollLiveAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            while (await timer.WaitForNextTickAsync(_dispose.Token))
            {
                if (_detail?.Sessions.Any(s => s.State == SessionStates.Running) != true)
                    continue;
                await InvokeAsync(async () =>
                {
                    await RefreshLiveAsync();
                    StateHasChanged();
                });
            }
        }
        catch (OperationCanceledException) when (_dispose.IsCancellationRequested) { }
    }

    private async Task RefreshLiveAsync()
    {
        var running = _detail?.Sessions.FirstOrDefault(s => s.State == SessionStates.Running);
        if (running is null)
            return;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_dispose.Token);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            var progress = await Api.GetTrainingProgressAsync(cts.Token);
            _liveProgress = progress?.Runs.FirstOrDefault(r => r.RunId == running.RunId);
        }
        catch (Exception) when (!_dispose.IsCancellationRequested)
        {
            // Keep last known live numbers on transient polling errors.
        }
    }

    public async ValueTask DisposeAsync()
    {
        _dispose.Cancel();
        if (_livePoll is not null)
            await _livePoll;
        _dispose.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task TrainAsync(bool continueRun, bool dry, bool scratch = false)
    {
        if (_busy)
            return;
        _busy = true;
        _result = null;
        try
        {
            var request = new BehaviourTrainRequest
            {
                Target = _request.Target,
                Hours = _request.Hours,
                Continue = continueRun,
                Dry = dry,
                Quick = _request.Quick && !continueRun,
                Scratch = scratch && !continueRun,
                Pipeline = _request.Pipeline && _request.Target == TrainingTargets.Laptop && !continueRun && !_request.Quick,
            };
            var result = await Api.TrainBehaviourAsync(BehaviourId, request);
            _result = dry
                ? new("run", result.Ok, result.Ok ? "Preview only: nothing was started." : FirstLine(result.Output), result.Output, OpenDetails: true)
                : new("run", result.Ok,
                    result.Ok
                        ? result.Mode == "queued"
                            ? "Queued #1 for Google Cloud — starts automatically when the active run finishes."
                            : $"Training started on {TrainingTargets.Label(request.Target)}{(result.RunId is { Length: > 0 } run ? $" (run {run})" : "")}."
                        : FirstLine(result.Output),
                    result.Output);
            if (result.Ok && !dry)
            {
                await LoadAsync();
                await OnChanged.InvokeAsync();
            }
        }
        catch (Exception ex)
        {
            _result = new("run", false, FriendlyError.Describe(ex), null);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task StopAsync()
    {
        if (_busy)
            return;
        _busy = true;
        try
        {
            var result = await Api.StopBehaviourAsync(BehaviourId);
            _result = new("run", result.Ok, FirstLine(result.Output), result.Output);
            await LoadAsync();
            await OnChanged.InvokeAsync();
        }
        catch (Exception ex)
        {
            _result = new("run", false, FriendlyError.Describe(ex), null);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task OnSkillCodeSavedAsync(GeneratedSkillSummaryDto _)
    {
        await LoadAsync();
        await OnChanged.InvokeAsync();
    }

    private async Task ExportAsync()
    {
        if (_busy)
            return;
        _busy = true;
        try
        {
            var result = await Api.ExportBehaviourAsync(BehaviourId);
            _result = new("make", result.Ok, FirstLine(result.Output), result.Output);
            await LoadAsync();
            await OnChanged.InvokeAsync();
        }
        catch (Exception ex)
        {
            _result = new("make", false, FriendlyError.Describe(ex), null);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task ImproveAsync()
    {
        if (_busy || string.IsNullOrWhiteSpace(_improve))
            return;
        _busy = true;
        try
        {
            var result = await Api.ImproveBehaviourAsync(BehaviourId, _improve);
            _result = new("improve", result.Ok, FirstLine(result.Output), result.Output);
            if (result.Ok)
                _improve = null;
            await LoadAsync();
            await OnChanged.InvokeAsync();
        }
        catch (Exception ex)
        {
            _result = new("improve", false, FriendlyError.Describe(ex), null);
        }
        finally
        {
            _busy = false;
        }
    }
}
