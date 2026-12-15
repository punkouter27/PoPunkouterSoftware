using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using PoPunkouterSoftware.Shared;
using Radzen;

namespace PoPunkouterSoftware.Client;

public partial class GlobalFactory
{
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(15);
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    private FactoryStatusDto? _data;
    private bool _loading = true;
    private string? _error;
    private PeriodicTimer? _timer;
    private CancellationTokenSource? _cts;

    protected override async Task OnInitializedAsync()
    {
        await LoadAsync();
        if (!OperatingSystem.IsBrowser())
            return;
        _cts = new CancellationTokenSource();
        _timer = new PeriodicTimer(RefreshEvery);
        _ = RefreshLoopAsync(_timer, _cts.Token);
    }

    private async Task RefreshLoopAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                await InvokeAsync(async () =>
                {
                    await LoadAsync();
                    StateHasChanged();
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Page left.
        }
        catch (ObjectDisposedException)
        {
            // Page left.
        }
    }

    private async Task LoadAsync()
    {
        _loading = true;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            _data = await Api.GetFactoryAsync(cts.Token);
            _error = null;
            // A refresh must not throw away an order the owner is still arranging.
            if (!_dirty)
                _order = _data is null ? [] : [.. _data.Queue];
        }
        catch (Exception ex)
        {
            // Keep showing the last good status on a refresh blip.
            _error = FriendlyError.Describe(ex);
        }
        finally
        {
            _loading = false;
        }
    }

    private static string Dash(string? text) => string.IsNullOrWhiteSpace(text) ? "—" : text;

    private static string Usd(double? value) => value is { } v ? v.ToString("C2", Us) : "—";

    private static StatusTone? BudgetTone(double? used, double? cap) =>
        used is { } u && cap is > 0 and var c ? (u / c >= 1 ? StatusTone.Bad : u / c >= 0.8 ? StatusTone.Warn : StatusTone.Good) : null;

    private static bool NearCap(FactoryBudgetDto b) =>
        BudgetTone(b.DayUsd, b.DayCapUsd) is StatusTone.Warn or StatusTone.Bad || BudgetTone(b.MonthUsd, b.MonthCapUsd) is StatusTone.Warn or StatusTone.Bad;

    private static string BudgetText(FactoryBudgetDto b) =>
        $"{Usd(b.DayUsd)}/{Usd(b.DayCapUsd)} day · {Usd(b.MonthUsd)}/{Usd(b.MonthCapUsd)} month";

    private static string NextText(DateTimeOffset? next)
    {
        if (next is not { } when)
            return "not scheduled";
        var left = when - DateTimeOffset.UtcNow;
        return left <= TimeSpan.Zero ? "due now"
            : left.TotalMinutes < 1 ? "in under a minute"
            : $"in {GlobalFormat.Elapsed(left)}";
    }

    private static string ModeLabel(string? mode) => mode switch
    {
        "training" => "Training",
        "idle" => "Idle",
        "paused" => "Paused",
        "over_budget" => "Over budget",
        "off" => "Off",
        null or "" => "Unknown",
        _ => mode,
    };

    private static StatusTone ModeTone(string? mode) => mode switch
    {
        "training" => StatusTone.Info,
        "idle" => StatusTone.Good,
        "paused" => StatusTone.Warn,
        "over_budget" => StatusTone.Bad,
        _ => StatusTone.Muted,
    };

    private static StatusTone VerdictTone(string verdict) => verdict switch
    {
        "promote" => StatusTone.Good,
        "retry" => StatusTone.Warn,
        "give_up" => StatusTone.Bad,
        _ => StatusTone.Muted,
    };

    private static string VerdictLabel(string verdict) => verdict switch
    {
        "promote" => "Use it",
        "retry" => "Try again",
        "give_up" => "Give up",
        _ => verdict,
    };

    private List<FactoryQueueDto> _order = [];
    private bool _dirty;
    private bool _saving;

    private static string NameOf(FactoryQueueDto q) => q.Title ?? q.Behaviour ?? q.Skill ?? q.Id ?? "item";

    private bool CanMove(FactoryQueueDto q, int dir) => Neighbour(_order.IndexOf(q), dir) >= 0;

    /// <summary>The nearest row in that direction the owner may swap with (rows already training or given up stay put).</summary>
    private int Neighbour(int index, int dir)
    {
        for (var j = index + dir; j >= 0 && j < _order.Count; j += dir)
        {
            if (_order[j].CanMove)
                return j;
        }
        return -1;
    }

    private void Move(FactoryQueueDto q, int dir)
    {
        var i = _order.IndexOf(q);
        var j = Neighbour(i, dir);
        if (i < 0 || j < 0)
            return;
        var copy = new List<FactoryQueueDto>(_order);
        (copy[i], copy[j]) = (copy[j], copy[i]);
        _order = copy;
        _dirty = true;
    }

    private async Task SaveOrderAsync() => await PostOrderAsync([.. _order.Where(q => q.CanMove && q.Id is not null).Select(q => q.Id!)], "Order saved",
        "The factory will use your order on its next check (within 15 min, or press Check).");

    private async Task ResetOrderAsync() => await PostOrderAsync([], "Order reset", "The factory goes back to its own order from its next cycle.");

    private async Task PostOrderAsync(List<string> ids, string title, string detail)
    {
        _saving = true;
        try
        {
            if (await Api.SaveFactoryPrioritiesAsync(ids, _cts?.Token ?? default) is { } problem)
            {
                Notifications.Notify(NotificationSeverity.Error, "Could not save the order", problem, 8000);
                return;
            }
            _dirty = false;
            Notifications.Notify(NotificationSeverity.Success, title, detail, 6000);
            await LoadAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            Notifications.Notify(NotificationSeverity.Error, "Could not save the order", ex.Message, 8000);
        }
        finally
        {
            _saving = false;
        }
    }

    private static string ProposalLabel(string? status) => status switch
    {
        "added" => "On site",
        "suggested" => "Suggested",
        _ => Dash(status),
    };

    private static StatusTone ProposalTone(string? status) => status switch
    {
        "added" => StatusTone.Good,
        "suggested" => StatusTone.Info,
        _ => StatusTone.Muted,
    };

    private static string QueueLabel(FactoryQueueDto q) => q.Status switch
    {
        "training" => "Training",
        "blocked" => "Blocked",
        "gave_up" => "Gave up",
        _ => "Waiting",
    };

    private static StatusTone QueueTone(FactoryQueueDto q) => q.Status switch
    {
        "training" => StatusTone.Info,
        "blocked" => StatusTone.Warn,
        "gave_up" => StatusTone.Bad,
        _ => StatusTone.Muted,
    };

    private string? _uploading;
    private readonly Dictionary<string, List<FactoryFileDto>> _received = [];

    /// <summary>The files the factory already has for a request: what status.json lists plus what this page just sent.</summary>
    private List<FactoryFileDto> ReceivedFor(FactoryRequestDto r)
    {
        var all = r.Submitted.ToList();
        if (r.Id is { } id && _received.TryGetValue(id, out var fresh))
            all.AddRange(fresh.Where(f => all.All(a => a.File != f.File)));
        return all;
    }

    private async Task UploadAsync(string id, InputFileChangeEventArgs e)
    {
        var files = e.GetMultipleFiles(20);
        if (files.Count == 0)
            return;
        _uploading = id;
        var streams = new List<(Stream, string)>();
        try
        {
            foreach (var f in files)
                streams.Add((f.OpenReadStream(FactoryUploads.MaxFileBytes), f.Name));
            var (result, problem) = await Api.UploadFactoryFilesAsync(id, streams, _cts?.Token ?? default);
            if (result is null)
            {
                Notifications.Notify(NotificationSeverity.Error, "Upload failed", problem ?? "The files could not be sent.", 8000);
                return;
            }
            _received[id] = result.Files;
            Notifications.Notify(NotificationSeverity.Success, "Files received",
                $"{result.Saved.Count} file{(result.Saved.Count == 1 ? "" : "s")} saved. The factory will pick {(result.Saved.Count == 1 ? "it" : "them")} up on its next check.", 6000);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidOperationException or OperationCanceledException)
        {
            Notifications.Notify(NotificationSeverity.Error, "Upload failed", ex.Message, 8000);
        }
        finally
        {
            foreach (var (s, _) in streams)
                await s.DisposeAsync();
            _uploading = null;
        }
    }

    private bool _acting;
    private readonly Dictionary<string, string> _answers = new(StringComparer.Ordinal);

    private sealed record KindOption(string Value, string Label);
    private static readonly KindOption[] RequestKinds =
    [
        new("asset", "Mesh upload"),
        new("decision", "Decision"),
    ];

    private bool _addingRequest;
    private string _newReqKind = "asset";
    private string _newReqTitle = "";
    private string _newReqApp = "";
    private string _newReqDetail = "";

    private bool _addingIdea;
    private string _newIdeaTitle = "";
    private string _newIdeaWhy = "";

    private async Task AddRequestAsync()
    {
        var req = new FactoryAddRequestDto
        {
            Kind = _newReqKind,
            Title = _newReqTitle.Trim(),
            App = _newReqApp.Trim(),
            Detail = _newReqDetail.Trim(),
        };
        if (await ActAsync(ct => Api.AddFactoryRequestAsync(req, ct), "Request added",
                "Saved to PoPunkouterSoftware's factory charter."))
        {
            _newReqTitle = _newReqApp = _newReqDetail = "";
            _addingRequest = false;
        }
    }

    private async Task AddIdeaAsync()
    {
        var idea = new FactoryAddIdeaDto
        {
            Title = _newIdeaTitle.Trim(),
            Why = _newIdeaWhy.Trim(),
            Score = 6.5,
        };
        if (await ActAsync(ct => Api.AddFactoryIdeaAsync(idea, ct), "Idea added",
                "Saved to PoPunkouterSoftware's factory charter; it enters the queue on the next check."))
        {
            _newIdeaTitle = _newIdeaWhy = "";
            _addingIdea = false;
        }
    }

    private string AnswerOf(string id)
    {
        if (!_answers.TryGetValue(id, out var text))
            _answers[id] = text = "";
        return text;
    }

    private Task CheckNowAsync() => ActAsync(ct => Api.CheckFactoryNowAsync(ct), "Check started",
        "The factory is checking now. This page updates when it finishes (usually under a minute).");

    private Task SetPausedAsync(bool paused) => ActAsync(ct => Api.SetFactoryPausedAsync(paused, ct), paused ? "Paused" : "Resumed",
        paused ? "The factory starts no new training until you press Resume." : "The factory may start training again from its next check.");

    private Task SendAnswerAsync(string id) => ActAsync(ct => Api.AnswerFactoryRequestAsync(id, AnswerOf(id).Trim(), ct), "Answer sent",
        "The factory uses it from its next check.");

    private async Task<bool> ActAsync(Func<CancellationToken, Task<(FactoryStatusDto? Status, string? Problem)>> call, string title, string detail)
    {
        _acting = true;
        try
        {
            var (status, problem) = await call(_cts?.Token ?? default);
            if (status is null)
            {
                Notifications.Notify(NotificationSeverity.Error, "That did not work", problem ?? "Try again.", 8000);
                return false;
            }
            _data = status;
            if (!_dirty)
                _order = [.. status.Queue];
            Notifications.Notify(NotificationSeverity.Success, title, detail, 6000);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            Notifications.Notify(NotificationSeverity.Error, "That did not work", ex.Message, 8000);
            return false;
        }
        finally
        {
            _acting = false;
        }
    }

    private static string Megabytes(long? bytes) => bytes is { } b ? (b / 1048576d).ToString("0.#", CultureInfo.InvariantCulture) + " MB" : "";

    private static string KindLabel(string? kind) => kind switch
    {
        "asset" => "Needs a file",
        "decision" => "Needs a decision",
        "hardware" => "Needs hardware",
        "access" => "Needs access",
        _ => "Needs you",
    };

    /// <summary>A request's title without the repeated "Human skinned mesh:" lead-in.</summary>
    private static string ShortTitle(FactoryRequestDto r)
    {
        var t = Dash(r.Title);
        const string lead = "Human skinned mesh: ";
        if (t.StartsWith(lead, StringComparison.OrdinalIgnoreCase))
            t = t[lead.Length..];
        return t.Length > 0 ? char.ToUpperInvariant(t[0]) + t[1..] : t;
    }

    /// <summary>"stand on R1" rather than "unitree_r1_a5_stand".</summary>
    private static string RunName(string? skill, string? creature, string? fallback)
    {
        if (skill is not { Length: > 0 })
            return Dash(fallback);
        var who = creature switch
        {
            null or "" => null,
            _ when creature.StartsWith("unitree_r1", StringComparison.Ordinal) => "R1",
            _ => creature.Replace('_', ' '),
        };
        return who is null ? skill.Replace('_', ' ') : $"{skill.Replace('_', ' ')} on {who}";
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _timer?.Dispose();
        _cts?.Dispose();
        GC.SuppressFinalize(this);
    }
}
