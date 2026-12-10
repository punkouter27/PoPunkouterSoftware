using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>One line of the autopilot's progress: the stage, where it stands and what happened.</summary>
public sealed record AutopilotStep(string Label, string State, string Tone, string Detail);

/// <summary>
/// Autopilot (owner, 2026-12-10): train one behaviour, and when the run finishes test it, mark it Complete (which also
/// puts it in The Playground) and, when asked, copy it to one app. One per browser tab, registered scoped.
/// </summary>
/// <remarks>
/// It was a loop inside the inspector component that read the SELECTED row's behaviour on every poll: clicking another
/// row mid-run made it publish that other behaviour, and closing the inspector left it running with nothing on screen.
/// It now keeps the behaviour it was started for, lives outside any component, and UNITE Home shows it while it runs.
/// It still runs in the browser: closing or reloading the tab ends the autopilot (the training itself goes on).
/// </remarks>
public sealed class UniteAutopilot(PortfolioApiClient api) : IDisposable
{
    public const string TrainLabel = "Train";
    public const string TestLabel = "Test";
    public const string CompleteLabel = "Mark Complete";
    public const string CopyLabel = "Copy to app";

    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(10);

    /// <summary>Polls a finished run waits for its brain to be listed before giving up (ingest runs on the next read).</summary>
    private const int MaxMissingBrainPolls = 3;

    private readonly List<AutopilotStep> _steps = [];
    private CancellationTokenSource? _cts;

    /// <summary>Raised when a step moved: redraw.</summary>
    public event Action? Changed;

    /// <summary>Raised when the server's lists moved (a run started, a brain was published or copied): reload.</summary>
    public event Action? InventoryChanged;

    public bool Running { get; private set; }

    /// <summary>The behaviour the autopilot was started for; it never changes while it runs.</summary>
    public string BehaviourId { get; private set; } = "";

    public string BehaviourTitle { get; private set; } = "";

    public IReadOnlyList<AutopilotStep> Steps => _steps;

    /// <summary>The first test condition the brain failed, when the autopilot paused there: the one to watch in 3D.</summary>
    public string? FailedCondition { get; private set; }

    /// <summary>True when there is something to show: running, or the result of the last run not yet dismissed.</summary>
    public bool HasState => _steps.Count > 0;

    public bool IsFor(string behaviourId) =>
        HasState && string.Equals(BehaviourId, behaviourId, StringComparison.Ordinal);

    /// <summary>Stops watching. The training run it started keeps going; Stop on the run ends that.</summary>
    public void Stop()
    {
        _cts?.Cancel();
    }

    /// <summary>Clears the finished run's steps.</summary>
    public void Dismiss()
    {
        if (Running)
            return;
        _steps.Clear();
        BehaviourId = "";
        BehaviourTitle = "";
        FailedCondition = null;
        Changed?.Invoke();
    }

    /// <summary>
    /// Starts the run with <paramref name="request"/> and follows it to the end. Returns the server's answer to the
    /// start, so the caller reports a refusal exactly like a plain Start.
    /// </summary>
    public async Task<TrainActionResponse> StartAsync(string behaviourId, string title, BehaviourTrainRequest request, string? copyToRepo)
    {
        if (Running)
        {
            return new TrainActionResponse
            {
                Ok = false,
                Output = $"The autopilot is already running for {BehaviourTitle}. Stop it first, or start this run without it.",
            };
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        Running = true;
        BehaviourId = behaviourId;
        BehaviourTitle = title;
        FailedCondition = null;
        _steps.Clear();
        _steps.Add(new(TrainLabel, "Starting", "info", $"Starting on {TrainingTargets.Label(request.Target)}…"));
        _steps.Add(new(TestLabel, "Waiting", "muted", "The 10 test conditions run when training ends"));
        _steps.Add(new(CompleteLabel, "Waiting", "muted", "Only when every test passes; also adds it to The Playground"));
        if (!string.IsNullOrWhiteSpace(copyToRepo))
            _steps.Add(new(CopyLabel, "Waiting", "muted", $"To {copyToRepo}"));
        Changed?.Invoke();

        TrainActionResponse start;
        try
        {
            start = await api.TrainBehaviourAsync(behaviourId, request, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            start = new TrainActionResponse { Ok = false, Output = FriendlyError.Describe(ex) };
        }
        catch (OperationCanceledException)
        {
            start = new TrainActionResponse { Ok = false, Output = "Stopped before the run started." };
        }

        if (!start.Ok)
        {
            Set(TrainLabel, "Not started", "bad", FirstLine(start.Output));
            Running = false;
            Changed?.Invoke();
            return start;
        }

        Set(TrainLabel, "Running", "info", $"Run {start.RunId}");
        InventoryChanged?.Invoke();
        Changed?.Invoke();
        _ = FollowAsync(behaviourId, start.RunId, copyToRepo, ct);
        return start;
    }

    private async Task FollowAsync(string behaviourId, string? runId, string? copyToRepo, CancellationToken ct)
    {
        try
        {
            var missing = 0;
            var gone = 0;
            while (true)
            {
                await Task.Delay(Poll, ct);
                var detail = await api.GetBehaviourAsync(behaviourId, ct);
                // The behaviour was deleted under it: nothing is left to follow.
                if (detail is null && ++gone >= MaxMissingBrainPolls)
                {
                    Set(TrainLabel, "Stopped", "warn", "The behaviour is no longer there.");
                    return;
                }
                // The run this autopilot started; a "Train until it passes" run keeps its id over every round.
                var session = detail?.Sessions.FirstOrDefault(s => s.RunId == runId);
                if (detail is null || session is null || session.State == SessionStates.Running)
                    continue;
                if (session.State != SessionStates.Finished)
                {
                    Set(TrainLabel, SessionStates.Label(session.State), "warn", session.Note ?? "It stopped before finishing.");
                    return;
                }

                Set(TrainLabel, "Done", "good", $"Run {session.RunId} finished");
                var brain = detail.Candidates.FirstOrDefault(c => c.RunId == session.RunId);
                if (brain is null)
                {
                    if (++missing <= MaxMissingBrainPolls)
                    {
                        Set(TestLabel, "Reading", "info", "Reading the run's results…");
                        Changed?.Invoke();
                        continue;
                    }
                    Set(TestLabel, "No brain", "warn", "The run finished without a brain to test.");
                    return;
                }

                var passed = brain.Corners.Count(kv => kv.Value);
                var total = brain.Corners.Count;
                if (!brain.MeetsContract || (total > 0 && passed < total))
                {
                    FailedCondition = brain.Corners.FirstOrDefault(kv => !kv.Value).Key;
                    Set(TestLabel, total > 0 ? $"{passed}/{total}" : "Failed", "bad",
                        "Paused: watch the failing test in 3D, then fix and re-train.");
                    InventoryChanged?.Invoke();
                    return;
                }

                Set(TestLabel, total > 0 ? $"{passed}/{total}" : "Passed", "good", "Every test condition passed");
                Set(CompleteLabel, "Working", "info", "Saving the brain to the brain store…");
                Changed?.Invoke();

                var done = await api.CompleteBehaviourAsync(behaviourId, brain.PolicySha256, allowDraft: false, ct);
                if (!done.Ok)
                {
                    Set(CompleteLabel, "Failed", "bad", FirstLine(done.Output));
                    return;
                }
                Set(CompleteLabel, "Done", "good", done.InPlayground
                    ? $"{done.BrainName} is Complete and in The Playground"
                    : $"{done.BrainName} is Complete (not in The Playground yet: add it on the Ship tab)");
                InventoryChanged?.Invoke();

                if (!string.IsNullOrWhiteSpace(copyToRepo) && !string.IsNullOrWhiteSpace(done.BrainName))
                {
                    Set(CopyLabel, "Working", "info", $"Copying to {copyToRepo}…");
                    Changed?.Invoke();
                    var copy = await api.ExportBrainToRepoAsync(done.BrainName, copyToRepo, adoptCreature: true, runAccept: true,
                        includeUe5Presets: copyToRepo.EndsWith("Unreal", StringComparison.Ordinal), ct);
                    Set(CopyLabel, copy.Ok ? "Done" : "Failed", copy.Ok ? "good" : "bad",
                        copy.Ok ? $"Copied to {copyToRepo} and checked there" : FirstLine(copy.Output));
                    InventoryChanged?.Invoke();
                }
                return;
            }
        }
        catch (OperationCanceledException)
        {
            _steps.Add(new("Autopilot", "Stopped", "warn", "No longer watching. A run that is training keeps going."));
        }
        catch (Exception ex)
        {
            _steps.Add(new("Autopilot", "Stopped", "bad", FriendlyError.Describe(ex)));
        }
        finally
        {
            Running = false;
            Changed?.Invoke();
        }
    }

    private void Set(string label, string state, string tone, string detail)
    {
        var i = _steps.FindIndex(s => s.Label == label);
        if (i >= 0)
            _steps[i] = new(label, state, tone, detail);
    }

    /// <summary>The first line with text: a server answer leads with its verdict and follows with the log.</summary>
    public static string FirstLine(string? text) =>
        (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
    }
}
