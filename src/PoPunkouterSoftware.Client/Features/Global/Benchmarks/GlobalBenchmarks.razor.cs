using System.Globalization;
using Microsoft.JSInterop;
using PoPunkouterSoftware.Shared;
using Radzen;

namespace PoPunkouterSoftware.Client;

public partial class GlobalBenchmarks
{
    private sealed record ModelOption(string Id, string Label);
    private sealed record BehaviourOption(string Key, string BehaviourId, string Title, string Skill, string Label);
    private sealed record DurationOption(int Seconds, string Label);
    private sealed record ChartRow(BenchmarkResultDto Result, bool IsFastest, string? SpeedupText);
    private sealed record CompareGroupOption(string Key, string Label, int MethodCount);
    private sealed record ComparisonChart(string ActiveKey, string ScopeLabel, double MaxSps, List<ChartRow> Rows, List<CompareGroupOption> Groups);

    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");
    private static readonly DurationOption[] DurationOptions =
    [
        new(30, "30 sec (fast)"),
        new(60, "60 sec (default)"),
        new(120, "120 sec (steady)"),
    ];
    private static readonly (string Skill, string Title)[] DefaultSkills =
    [
        ("stand", "Stand"),
        ("walk", "Walk"),
        ("walk_slow", "Walk slowly"),
        ("hold_centre", "Stay balanced when pushed"),
        ("arm_wave", "Arm wave"),
        ("footwork", "Footwork"),
        ("crawl_patrol", "Crawl patrol"),
    ];

    private BenchmarkSuiteDto? _suite;
    private UniteInventoryDto? _inventory;
    private bool _loading = true;
    private bool _submitting;
    private string? _error;

    private List<ModelOption> _modelOptions = [];
    private List<BehaviourOption> _behaviourOptions = [];
    private string _selectedModelId = "unitree_r1_a5";
    private string _selectedBehaviourKey = "";
    private string? _selectedCompareKey;
    private int _durationSeconds = 60;
    private readonly HashSet<string> _selectedMethods = new(StringComparer.OrdinalIgnoreCase);
    private bool _methodsInitialized;

    private PeriodicTimer? _timer;
    private CancellationTokenSource? _cts;

    protected override async Task OnInitializedAsync()
    {
        await LoadAsync(forceProbe: false);
        if (!OperatingSystem.IsBrowser())
            return;
        _cts = new CancellationTokenSource();
        _timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        _ = PollWhileRunningAsync(_timer, _cts.Token);
    }

    private async Task PollWhileRunningAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (_suite?.Running != true)
                    continue;
                await InvokeAsync(async () =>
                {
                    await RefreshSuiteOnlyAsync(ct);
                    StateHasChanged();
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task RefreshSuiteOnlyAsync(CancellationToken ct)
    {
        try
        {
            var fresh = await Api.GetBenchmarksAsync(refresh: false, ct);
            if (fresh is not null)
                _suite = fresh;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { }
    }

    private async Task LoadAsync(bool forceProbe)
    {
        _loading = true;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var (suite, err) = await LoadBenchmarksQuietlyAsync(forceProbe, cts.Token);
            if (suite is not null)
            {
                _suite = suite;
                _error = null;
                if (!_methodsInitialized)
                {
                    _methodsInitialized = true;
                    foreach (var b in suite.Backends.Where(x => x.Available))
                        _selectedMethods.Add(b.Id);
                    if (_selectedMethods.Count == 0 && suite.Backends.Count > 0)
                        _selectedMethods.Add(suite.Backends[0].Id);
                }
            }
            else
            {
                _error = err;
            }
            RebuildOptions();
        }
        finally
        {
            _loading = false;
        }

        StateHasChanged();
        _ = LoadInventoryBackgroundAsync();
    }

    private async Task LoadInventoryBackgroundAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var inv = await LoadInventoryQuietlyAsync(cts.Token);
            if (inv is not null)
            {
                _inventory = inv;
                RebuildOptions();
                await InvokeAsync(StateHasChanged);
            }
        }
        catch (Exception) { }
    }

    private async Task<(BenchmarkSuiteDto? Suite, string? Error)> LoadBenchmarksQuietlyAsync(bool forceProbe, CancellationToken ct)
    {
        try
        {
            return (await Api.GetBenchmarksAsync(forceProbe, ct), null);
        }
        catch (Exception ex)
        {
            return (null, FriendlyError.Describe(ex));
        }
    }

    private async Task<UniteInventoryDto?> LoadInventoryQuietlyAsync(CancellationToken ct)
    {
        try
        {
            return await Api.GetGlobalInventoryAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return _inventory;
        }
    }

    private void RebuildOptions()
    {
        var models = new List<ModelOption>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (_inventory is not null)
        {
            foreach (var item in _inventory.Items.Where(i => i.Category == UniteInventoryCategories.Model))
            {
                var id = item.ModelId ?? item.Id;
                if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
                    continue;
                models.Add(new ModelOption(id, $"{item.Name} ({id})"));
            }
        }

        if (models.Count == 0)
            models.Add(new ModelOption("unitree_r1_a5", "Unitree R1 (unitree_r1_a5)"));

        _modelOptions = models;
        if (!_modelOptions.Any(m => string.Equals(m.Id, _selectedModelId, StringComparison.OrdinalIgnoreCase)))
            _selectedModelId = _modelOptions[0].Id;

        RebuildBehavioursForSelectedModel();
    }

    private void OnModelChanged(object? value)
    {
        if (value is string id && !string.IsNullOrWhiteSpace(id))
            _selectedModelId = id;
        RebuildBehavioursForSelectedModel();
    }

    private void RebuildBehavioursForSelectedModel()
    {
        var list = new List<BehaviourOption>();
        var seenSkills = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (_inventory is not null)
        {
            foreach (var beh in _inventory.Items.Where(i =>
                i.Category == UniteInventoryCategories.Behaviour
                && string.Equals(i.ModelId, _selectedModelId, StringComparison.OrdinalIgnoreCase)))
            {
                var skill = ExtractSkill(beh.Details) ?? beh.Name.ToLowerInvariant().Replace(' ', '_');
                var bid = beh.BehaviourId ?? beh.Id;
                var key = $"beh:{bid}";
                list.Add(new BehaviourOption(key, bid, beh.Name, skill, $"{beh.Name} ({skill})"));
                seenSkills.Add(skill);
            }
        }

        foreach (var (skill, title) in DefaultSkills)
        {
            if (seenSkills.Contains(skill))
                continue;
            list.Add(new BehaviourOption($"skill:{skill}", $"{_selectedModelId}_{skill}", title, skill, $"{title} ({skill})"));
        }

        _behaviourOptions = list;
        if (!_behaviourOptions.Any(b => string.Equals(b.Key, _selectedBehaviourKey, StringComparison.Ordinal)))
            _selectedBehaviourKey = _behaviourOptions.FirstOrDefault()?.Key ?? "";
    }

    private static string? ExtractSkill(string? details)
    {
        if (string.IsNullOrWhiteSpace(details))
            return null;
        var token = details.Split(['·', ' ', ','], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return string.IsNullOrWhiteSpace(token) ? null : token.Trim();
    }

    private void ToggleMethod(string id, bool selected)
    {
        if (selected)
            _selectedMethods.Add(id);
        else
            _selectedMethods.Remove(id);
    }

    private async Task RunBenchmarkAsync()
    {
        var chosen = _behaviourOptions.FirstOrDefault(b => string.Equals(b.Key, _selectedBehaviourKey, StringComparison.Ordinal));
        if (chosen is null || _selectedMethods.Count == 0)
            return;

        _submitting = true;
        try
        {
            var req = new BenchmarkRunRequest
            {
                ModelId = _selectedModelId,
                BehaviourId = chosen.BehaviourId,
                BehaviourTitle = chosen.Title,
                Skill = chosen.Skill,
                Methods = [.. _selectedMethods],
                DurationSeconds = _durationSeconds,
            };
            var (suite, problem) = await Api.RunBenchmarksAsync(req, _cts?.Token ?? default);
            if (suite is null)
            {
                Notifications.Notify(NotificationSeverity.Error, "Benchmark could not start", problem ?? "Try again.", 8000);
                return;
            }
            _suite = suite;
            Notifications.Notify(NotificationSeverity.Info, "Benchmark started",
                $"Probing {req.Methods.Count} method(s) on {req.ModelId} · {req.BehaviourTitle} ({req.DurationSeconds}s each).", 6000);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            Notifications.Notify(NotificationSeverity.Error, "Benchmark could not start", ex.Message, 8000);
        }
        finally
        {
            _submitting = false;
        }
    }

    private async Task CopyColabCellAsync()
    {
        var chosen = _behaviourOptions.FirstOrDefault(b => string.Equals(b.Key, _selectedBehaviourKey, StringComparison.Ordinal));
        var skill = chosen?.Skill ?? "stand";
        var snippet = $$"""
            # UNITE Colab GPU throughput benchmark ({{_selectedModelId}} · {{skill}}, {{_durationSeconds}}s probe · proven uv+Warp A100 recipe)
            import csv, json, shutil, subprocess, time
            from pathlib import Path
            gpu = subprocess.check_output(["nvidia-smi", "--query-gpu=name,memory.total", "--format=csv,noheader"], text=True).strip().splitlines()[0]
            print("GPU:", gpu, flush=True)
            repo = Path("/content/PoPunkouterSoftware")
            if not repo.exists(): subprocess.check_call(["git", "clone", "--depth", "1", "https://github.com/punkouter27/PoPunkouterSoftware.git", str(repo)])
            else: subprocess.check_call(["git", "-C", str(repo), "pull", "--ff-only"])
            if not shutil.which("uv"): subprocess.check_call(["pip", "-q", "install", "uv"])
            out = Path("/content/unite_bench_{{skill}}"); shutil.rmtree(out, ignore_errors=True); out.mkdir(parents=True)
            cmd = ["uv", "run", "--no-project", "--python", "3.12", "--with", "mujoco==4.1.0", "--with", "mujoco-warp==4.1.0", "--with", "warp-lang==1.19.0", "--with", "numpy==2.5.5", "--with", "onnx==1.23.2", "--with", "onnxruntime==1.32.0", "--with", "torch==2.14.1+cu130", "--extra-index-url", "https://download.pytorch.org/whl/cu130", "--index-strategy", "unsafe-best-match", "python", "-u", str(repo/"unite/tools/unite_train.py"), "--backend", "warp", "--creature", "{{_selectedModelId}}", "--skill", "{{skill}}", "--iters", "99999", "--num-envs", "4096", "--steps", "24", "--ckpt-every", "99999", "--out", str(out)]
            t0, started, csvp = time.monotonic(), None, out/"train_log.csv"
            with (out/"bench.log").open("w") as lf:
                p = subprocess.Popen(cmd, cwd=str(repo/"unite/tools"), stdout=lf, stderr=subprocess.STDOUT)
                while p.poll() is None:
                    now = time.monotonic()
                    if started is None and csvp.is_file() and csvp.stat().st_size > 40: started = now
                    if (started and now - started >= {{_durationSeconds}}) or (now - t0 >= 300): (out/"STOP").write_text("done\n"); break
                    time.sleep(1.0)
                p.wait(timeout=30)
            iters, steps, wall = 0, 0, 0.0
            for r in csv.DictReader(csvp.open()): iters, steps, wall = max(iters, int(float(r["iter"]))), max(steps, int(float(r["env_steps"]))), max(wall, float(r["wall_s"]))
            sps = round(steps / max(wall, 0.1), 1)
            print("BENCHMARK_JSON:" + json.dumps({"gpu": gpu, "steps_per_second": sps, "projected_full_minutes": round((10_000_000/sps)/60, 2), "duration_seconds": round(wall, 1), "iterations_completed": iters}))
            """;
        try
        {
            await JS.InvokeVoidAsync("navigator.clipboard.writeText", snippet);
            Notifications.Notify(NotificationSeverity.Success, "Colab cell copied",
                $"Paste into Google Colab (GPU runtime) to measure {_selectedModelId} · {skill} throughput.", 6000);
        }
        catch (JSException ex)
        {
            Notifications.Notify(NotificationSeverity.Warning, "Could not copy automatically", ex.Message, 6000);
        }
    }

    private async Task DeleteResultAsync(string id)
    {
        _submitting = true;
        try
        {
            var (suite, problem) = await Api.DeleteBenchmarkAsync(id, _cts?.Token ?? default);
            if (suite is not null)
                _suite = suite;
            else
                Notifications.Notify(NotificationSeverity.Error, "Could not delete result", problem ?? "Try again.", 6000);
        }
        finally
        {
            _submitting = false;
        }
    }

    private async Task ClearHistoryAsync()
    {
        _submitting = true;
        try
        {
            var (suite, problem) = await Api.ClearBenchmarksAsync(_cts?.Token ?? default);
            if (suite is not null)
            {
                _suite = suite;
                Notifications.Notify(NotificationSeverity.Success, "Benchmark history cleared", "All saved probe results were removed.", 5000);
            }
            else
            {
                Notifications.Notify(NotificationSeverity.Error, "Could not clear history", problem ?? "Try again.", 6000);
            }
        }
        finally
        {
            _submitting = false;
        }
    }

    private void SelectCompareGroup(string key) => _selectedCompareKey = key;

    private ComparisonChart BuildComparisonChart()
    {
        var ok = (_suite?.History ?? []).Where(r => string.Equals(r.Status, "ok", StringComparison.OrdinalIgnoreCase) && r.StepsPerSecond > 0).ToList();
        if (ok.Count == 0)
            return new ComparisonChart("", "", 0, [], []);

        var grouped = ok
            .GroupBy(r => $"{r.ModelId}|{r.Skill}", StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var latest = g.OrderByDescending(r => r.RecordedAt).First();
                var methods = g.Select(r => r.MethodId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                var label = $"{latest.ModelName} · {latest.BehaviourTitle}";
                return (Key: g.Key, Label: label, MethodCount: methods, LatestAt: latest.RecordedAt, Items: g.ToList());
            })
            .OrderByDescending(g => g.MethodCount)
            .ThenByDescending(g => g.LatestAt)
            .ToList();

        var groupOptions = grouped.Select(g => new CompareGroupOption(g.Key, g.Label, g.MethodCount)).ToList();

        var chosen = _behaviourOptions.FirstOrDefault(b => string.Equals(b.Key, _selectedBehaviourKey, StringComparison.Ordinal));
        var runnerKey = chosen is null ? null : $"{_selectedModelId}|{chosen.Skill}";

        var active = grouped.FirstOrDefault(g => string.Equals(g.Key, _selectedCompareKey, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(active.Key) && runnerKey is not null)
            active = grouped.FirstOrDefault(g => string.Equals(g.Key, runnerKey, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(active.Key))
            active = grouped[0];

        var perMethod = active.Items
            .GroupBy(r => r.MethodId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(r => r.RecordedAt).First())
            .OrderByDescending(r => r.StepsPerSecond)
            .ToList();

        var maxSps = perMethod.Max(r => r.StepsPerSecond);
        var minSps = perMethod.Min(r => r.StepsPerSecond);
        var rows = perMethod.Select((r, i) =>
        {
            string? mult = perMethod.Count > 1 && minSps > 0 && r.StepsPerSecond > minSps * 1.05
                ? $"{r.StepsPerSecond / minSps:0.0}x faster than slowest"
                : null;
            return new ChartRow(r, i == 0, mult);
        }).ToList();

        return new ComparisonChart(active.Key, active.Label, maxSps, rows, groupOptions);
    }

    private static string Usd(double value) => value.ToString("C2", Us);
    private static string FormatCost(double? usd) => usd is { } v ? v.ToString("C2", Us) : "—";

    private static string FormatCostWithCu(BenchmarkResultDto r)
    {
        var baseCost = FormatCost(r.ProjectedFullCostUsd);
        if (!string.Equals(r.MethodId, ComputeBackendIds.ColabGpu, StringComparison.OrdinalIgnoreCase)
            || r.ProjectedFullMinutes is not > 0)
            return baseCost;
        var hw = r.Hardware ?? "";
        var cuPerHour = hw.Contains("H100", StringComparison.OrdinalIgnoreCase) ? 13.5
            : hw.Contains("L4", StringComparison.OrdinalIgnoreCase) ? 1.7
            : hw.Contains("T4", StringComparison.OrdinalIgnoreCase) ? 1.2
            : 9.7;
        // Include ~2.5 min one-time JIT/setup overhead when estimating a single-run Colab CU burn.
        var estCu = Math.Max(0.1, ((r.ProjectedFullMinutes.Value + 2.5) / 60.0) * cuPerHour);
        return $"{baseCost} (~{estCu:0.0} CU)";
    }
    private static string FormatSps(double sps) => sps >= 10_000 ? $"{sps / 1000.0:0.0}k steps/s" : $"{sps:N0} steps/s";

    private static string FormatDuration(double? minutes) => minutes switch
    {
        null or <= 0 => "—",
        < 1 => $"{minutes.Value * 60:0} sec",
        < 90 => $"{minutes.Value:0.0} min",
        _ => $"{minutes.Value / 60.0:0.0} h",
    };

    private static string StatusLabel(string status) => status switch
    {
        "ok" => "Measured",
        "unavailable" => "Unavailable",
        "failed" => "Failed",
        _ => status,
    };

    private static StatusTone StatusToneFor(string status) => status switch
    {
        "ok" => StatusTone.Good,
        "unavailable" => StatusTone.Warn,
        "failed" => StatusTone.Bad,
        _ => StatusTone.Muted,
    };

    private static StatusTone ColabBalanceTone(double balanceCu) =>
        balanceCu >= 100 ? StatusTone.Good : balanceCu >= 10 ? StatusTone.Warn : StatusTone.Bad;

    private async Task CopyColabLoginAsync(string? command)
    {
        var cmd = string.IsNullOrWhiteSpace(command)
            ? "gcloud auth application-default login --scopes=openid,https://www.googleapis.com/auth/cloud-platform,https://www.googleapis.com/auth/userinfo.email,https://www.googleapis.com/auth/colaboratory"
            : command;
        try
        {
            await JS.InvokeVoidAsync("navigator.clipboard.writeText", cmd);
            Notifications.Notify(NotificationSeverity.Success, "Colab login command copied", "Run it once in PowerShell to unlock headless Colab GPU probes and live CU balance.", 7000);
        }
        catch (Exception)
        {
            Notifications.Notify(NotificationSeverity.Info, "Run once in PowerShell", cmd, 9000);
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _timer?.Dispose();
        _cts?.Dispose();
        GC.SuppressFinalize(this);
    }
}
