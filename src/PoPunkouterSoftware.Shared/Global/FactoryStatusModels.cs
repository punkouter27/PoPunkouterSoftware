namespace PoPunkouterSoftware.Shared;

/// <summary>
/// <c>GET /api/global/factory</c> (owner 2026-12-14): what the UNITE training factory is doing, read from
/// <c>scripts/global/.local/unite_factory/status.json</c> (contract version 1; every field may be missing).
/// When the file is missing or unreadable <see cref="HasRun"/> is false and <see cref="Message"/> says why.
/// </summary>
public sealed class FactoryStatusDto
{
    /// <summary>False when the factory has not written a status file yet (or it could not be read).</summary>
    public bool HasRun { get; set; }

    /// <summary>A plain sentence for the empty state ("The factory has not run yet.") or the read error; null when fine.</summary>
    public string? Message { get; set; }

    public DateTimeOffset? GeneratedAt { get; set; }
    public FactoryInfoDto Factory { get; set; } = new();
    public FactoryBudgetDto Budget { get; set; } = new();
    public List<FactoryTrainingDto> Training { get; set; } = [];
    public List<FactoryQueueDto> Queue { get; set; } = [];
    public List<FactoryResultDto> Results { get; set; } = [];
    public List<FactoryEventDto> Recent { get; set; } = [];
    public List<FactoryProposalDto> Proposals { get; set; } = [];

    /// <summary>Things the factory needs a human to supply.</summary>
    public List<FactoryRequestDto> Requests { get; set; } = [];

    /// <summary>The owner's saved order, or null when none is saved.</summary>
    public FactoryPrioritiesDto? Priorities { get; set; }

    /// <summary>Live compute backends ordered fastest-first (Laptop NVIDIA GPU, Colab GPU, GCP GPU, GCP CPU, Laptop CPU).</summary>
    public List<ComputeBackendStatusDto> ComputeBackends { get; set; } = [];

    /// <summary>Live Google Colab Pro+/Ultra compute-unit balance and burn rate (when running locally with google-colab-cli).</summary>
    public ColabUsageDto? ColabUsage { get; set; }

    /// <summary>Snapshot of Google Cloud billing credits, monthly spend, and Google AI Ultra plan details.</summary>
    public CloudCreditsDto? CloudCredits { get; set; }
}

/// <summary>Google Cloud billing credit pool and Google AI Ultra / Colab snapshot (<c>App_Data/global/cloud_credits.json</c>).</summary>
public sealed class CloudCreditsDto
{
    public DateTimeOffset? FetchedAt { get; set; }
    public string? Source { get; set; }
    public string? BillingAccountId { get; set; }
    public string? BigQueryDataset { get; set; }
    public string Currency { get; set; } = "USD";
    public string? PlanName { get; set; }
    public double? PlanMonthlyUsd { get; set; }
    public string? MonthLabel { get; set; }
    public double? MonthGrossUsd { get; set; }
    public double? MonthCreditsAppliedUsd { get; set; }
    public double? MonthNetUsd { get; set; }
    public string? PreviousMonthLabel { get; set; }
    public double? PreviousMonthInvoiceUsd { get; set; }
    public List<CloudCreditItemDto> Credits { get; set; } = [];
    public string? ColabPlan { get; set; }
    public double? ColabSnapshotBalanceCu { get; set; }
    public string? ColabExpiryNote { get; set; }

    public double TotalOriginalUsd => Credits.Sum(c => c.OriginalUsd);
    public double TotalRemainingUsd => Credits.Sum(c => c.RemainingUsd);
    public double TotalUsedUsd => Credits.Sum(c => c.UsedUsd);
}

/// <summary>One promotional or monthly credit grant on the Google Cloud billing account.</summary>
public sealed class CloudCreditItemDto
{
    public string Name { get; set; } = "";
    public double OriginalUsd { get; set; }
    public double RemainingUsd { get; set; }
    public double UsedUsd { get; set; }
    public string? ExpiresOn { get; set; }
    public string? Status { get; set; }
}

/// <summary>Something only the owner can provide. <see cref="Kind"/> is asset | decision | hardware | access; <see cref="Status"/> is open | done | dismissed.</summary>
public sealed class FactoryRequestDto
{
    public string? Id { get; set; }
    public string? Kind { get; set; }
    public string? Title { get; set; }
    public string? Detail { get; set; }
    public string? App { get; set; }
    public List<string> Blocks { get; set; } = [];
    public DateTimeOffset? CreatedAt { get; set; }
    public string? Status { get; set; }

    /// <summary>Plain-language requirements for the thing being asked for.</summary>
    public string? Spec { get; set; }

    /// <summary>The owner's answer, shown under a done decision.</summary>
    public string? Answer { get; set; }

    /// <summary>The model id an <c>asset</c> request expects ("kim"), when it asks for one named character.</summary>
    public string? Character { get; set; }

    /// <summary>The models made for this request on UNITE Home.</summary>
    public List<string> Characters { get; set; } = [];

    /// <summary>A standing request (the shared character library): it stays open after a model is made for it.</summary>
    public bool KeepOpen { get; set; }

    public bool IsOpen => !string.Equals(Status, "done", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(Status, "dismissed", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The factory's own state: <c>training | idle | paused | over_budget | off</c>.</summary>
public sealed class FactoryInfoDto
{
    public bool? Enabled { get; set; }
    public string? Mode { get; set; }
    public string? Note { get; set; }
    public string? Schedule { get; set; }

    /// <summary>Hostname of the machine that produced the latest synced status snapshot.</summary>
    public string? Host { get; set; }

    public DateTimeOffset? LastCycleAt { get; set; }
    public DateTimeOffset? NextCycleAt { get; set; }

    /// <summary>Paused on the website: the factory starts nothing new (runs already training finish).</summary>
    public bool Paused { get; set; }

    /// <summary>When true, the factory may automatically create new models and add planned trainings to the queue.</summary>
    public bool AutoCreate { get; set; } = true;

    /// <summary>Model currently focused under the 1:10 model-to-behavior loop, or null when idle/disabled.</summary>
    public string? FocusModel { get; set; }
    public int FocusComplete { get; set; }
    public int FocusTarget { get; set; }

    /// <summary>A factory check is running right now.</summary>
    public bool CycleRunning { get; set; }

    /// <summary>The two places training runs (Google Colab, Google Cloud), and until when each is busy.</summary>
    public List<FactoryLaneDto> Lanes { get; set; } = [];

    /// <summary>Nothing new starts before this: the factory waits 15 min after a run started by hand ends.</summary>
    public DateTimeOffset? CoolDownUntil { get; set; }

    /// <summary>Why the last check started nothing, in the factory's words (null when it started something or both lanes were busy).</summary>
    public string? WhyNot { get; set; }
}

/// <summary>One place training runs. <see cref="Id"/> is <c>colab_gpu</c> or <c>cloud</c>.</summary>
public sealed class FactoryLaneDto
{
    public string? Id { get; set; }
    public string? Label { get; set; }

    /// <summary>Switched on and reachable, so the factory may start work there.</summary>
    public bool On { get; set; }

    /// <summary>The estimated end of the run there now; null when free.</summary>
    public DateTimeOffset? BusyUntil { get; set; }
    public string? Creature { get; set; }
    public string? Skill { get; set; }

    /// <summary>The run there was started by hand, not by the factory.</summary>
    public bool Manual { get; set; }
}

/// <summary>Body of <c>POST /api/global/factory/pause</c> (updates Process queue and/or Auto create switches).</summary>
public sealed class FactoryPauseRequest
{
    public bool? Paused { get; set; }
    public bool? AutoCreate { get; set; }
}

/// <summary>Body of <c>POST /api/global/factory/requests/{id}/answer</c>.</summary>
public sealed class FactoryAnswerRequest
{
    public string? Answer { get; set; }
}

/// <summary>Body of <c>POST /api/global/factory/requests</c>: adds a centralized request to <c>unite_factory.json</c>.</summary>
public sealed class FactoryAddRequestDto
{
    /// <summary><c>asset</c> (a mesh is needed) or <c>decision</c> (question).</summary>
    public string? Kind { get; set; }
    public string? Title { get; set; }
    public string? Detail { get; set; }
    public string? App { get; set; }
    public string? Character { get; set; }
}

public sealed class FactoryBudgetDto
{
    public double? DayUsd { get; set; }
    public double? DayCapUsd { get; set; }
    public double? MonthUsd { get; set; }
    public double? MonthCapUsd { get; set; }
    public double? CpuUsdPerHour { get; set; }
    public double? GpuUsdPerHour { get; set; }
}

/// <summary>One run training right now.</summary>
public sealed class FactoryTrainingDto
{
    public string? RunId { get; set; }
    public string? Behaviour { get; set; }
    public string? Skill { get; set; }
    public string? Creature { get; set; }
    public string? Owner { get; set; }
    public string? Device { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public double? ElapsedS { get; set; }
    public double? HoursBudget { get; set; }
    public long? Iter { get; set; }
    public long? Iters { get; set; }
    public string? LastLine { get; set; }

    /// <summary>Base behaviour/skill names this run was warm-started from (empty when trained from scratch).</summary>
    public List<string> BaseBehaviours { get; set; } = [];
}

/// <summary>One item of the factory's work list (the contract's <c>queue</c>), already in the factory's order.</summary>
public sealed class FactoryQueueDto
{
    /// <summary><c>kind:name</c>, e.g. <c>behaviour:unitree_r1_a5_walk_slow</c>; what the owner's order refers to.</summary>
    public string? Id { get; set; }
    public string? Title { get; set; }

    /// <summary>behaviour | proposal | audience.</summary>
    public string? Kind { get; set; }
    public string? Behaviour { get; set; }
    public string? Skill { get; set; }
    public string? Creature { get; set; }
    public double? Score { get; set; }

    /// <summary>The owner's saved rank (1 = first), when set.</summary>
    public int? OwnerRank { get; set; }
    public double? Importance { get; set; }
    public int? Attempts { get; set; }
    public int? MaxAttempts { get; set; }

    /// <summary>queued | training | blocked | gave_up; null reads as queued.</summary>
    public string? Status { get; set; }
    public string? Reason { get; set; }

    /// <summary>The estimated start (queued items only), at a factory check.</summary>
    public DateTimeOffset? StartsAt { get; set; }

    /// <summary>Where it is expected to start: <c>colab_gpu</c> or <c>cloud</c>.</summary>
    public string? Lane { get; set; }

    /// <summary>The work id it waits for (a model's walk waits for its stand to pass).</summary>
    public string? WaitingFor { get; set; }

    /// <summary>Per-condition evaluation pass map (5 conditions for virtual models, 10 for Unitree R1) when available.</summary>
    public Dictionary<string, bool> Corners { get; set; } = [];

    /// <summary>Base behaviour/skill names this item trains from (empty when trained from scratch).</summary>
    public List<string> BaseBehaviours { get; set; } = [];

    /// <summary>
    /// In the Training page's queue, where the owner orders it: waiting, training now (its next try keeps the place),
    /// or waiting for another item. Blocked (needs new code) and given-up items are listed apart.
    /// </summary>
    public bool CanMove => Status is null or "" or "queued" or "training" || WaitingFor is not null;
}

/// <summary>The owner's saved order (<c>priorities.json</c>); the factory reads it on its next cycle.</summary>
public sealed class FactoryPrioritiesDto
{
    public List<string> Order { get; set; } = [];
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary><c>POST /api/global/factory/priorities</c> body; an empty order resets to the factory's own order.</summary>
public sealed class FactoryPrioritiesRequest
{
    public List<string> Order { get; set; } = [];
}

/// <summary>Body of <c>POST /api/global/factory/prepare-batch</c>: fills the paused queue to roughly <see cref="Hours"/> of training.</summary>
public sealed class FactoryBatchRequest
{
    public int Hours { get; set; } = 10;
}

/// <summary><c>POST /api/global/factory/restart</c> body: resets retry attempts, puts the behavior at #1, and triggers a factory check.</summary>
public sealed class FactoryRestartRequest
{
    public string BehaviourId { get; set; } = "";
    public bool LaunchNow { get; set; }
}

/// <summary>A finished run. <see cref="Verdict"/> is <c>promote | retry | give_up</c>.</summary>
public sealed class FactoryResultDto
{
    public string? RunId { get; set; }
    public string? Behaviour { get; set; }
    public string? Skill { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public int? CornersPassed { get; set; }
    public int? CornersTotal { get; set; }
    public List<string> Failing { get; set; } = [];
    public bool? Accepted { get; set; }

    /// <summary>Rehearsal stage name to its result text ("pass" or "fail: reason"), in file order.</summary>
    public List<FactoryStageDto> Rehearsal { get; set; } = [];

    public string? Verdict { get; set; }
    public string? Summary { get; set; }
}

public sealed class FactoryStageDto
{
    public string Stage { get; set; } = "";
    public string Result { get; set; } = "";
    public bool Passed => Result.Trim().Equals("pass", StringComparison.OrdinalIgnoreCase);
}

/// <summary>One activity line. <see cref="Kind"/> is launched | finished | accepted | rejected | proposed | scouted | skipped | error | info.</summary>
public sealed class FactoryEventDto
{
    public DateTimeOffset? At { get; set; }
    public string? Kind { get; set; }
    public string? Behaviour { get; set; }
    public string? RunId { get; set; }
    public bool? Ok { get; set; }
    public string? Summary { get; set; }
}

public sealed class FactoryProposalDto
{
    public string? Skill { get; set; }
    public string? Title { get; set; }
    public double? Score { get; set; }
    public string? Why { get; set; }
    public string? Status { get; set; }
}
