using System.Globalization;
using System.Text.Json;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Reads the training factory's <c>status.json</c> (contract version 1) for <c>/global/factory</c>. Tolerant by design:
/// a missing file, bad JSON or a field of the wrong type never throws; the worst case is the empty state.
/// </summary>
public static class FactoryStatusReader
{
    /// <summary>The status file, relative to the repo root.</summary>
    public const string RelativePath = "scripts/global/.local/unite_factory/status.json";

    public const string NotRunMessage = "The factory has not run yet. This page fills in once its first cycle finishes.";

    /// <summary>The owner's own switches show at once, before the factory's next cycle rewrites status.json.</summary>
    private static void ApplyControls(FactoryStatusDto status, string repoRoot)
    {
        // The owner's saved order shows at once, sorted the way the factory will (their order first, then the rest).
        if (status.Priorities is { Order.Count: > 0 } saved)
        {
            var rank = saved.Order.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i, StringComparer.Ordinal);
            foreach (var q in status.Queue)
                q.OwnerRank = RankOf(q) is { } r ? r + 1 : null;
            status.Queue = [.. status.Queue
                .Select((q, i) => (q, i))
                .OrderBy(x => RankOf(x.q) ?? int.MaxValue)
                .ThenBy(x => x.i)
                .Select(x => x.q)];

            int? RankOf(FactoryQueueDto q) => q.Id is { } id && rank.TryGetValue(id, out var r) ? r : null;
        }
        else
        {
            foreach (var q in status.Queue)
                q.OwnerRank = null;
        }

        var controls = FactoryControls.Read(repoRoot);
        status.Factory.Paused = controls.Paused;
        if (controls.Paused && status.Factory.Mode is not ("training" or "off" or "over_budget"))
        {
            status.Factory.Mode = "paused";
            status.Factory.Note = "Paused on the website: nothing new starts until you press Resume";
        }
        else if (!controls.Paused && status.Factory.Mode == "paused" && status.Factory.Enabled is not false)
        {
            status.Factory.Mode = "idle";
            status.Factory.Note = "Resumed: the factory will check what to train on its next cycle";
        }
        status.Factory.CycleRunning = FactoryControls.IsCycleRunning(repoRoot, DateTimeOffset.UtcNow);
        FactoryCharter.OverlayPending(status, repoRoot);
        foreach (var r in status.Requests)
        {
            if (r.IsOpen && r.Id is { } id && controls.Answers.TryGetValue(id, out var answer))
            {
                r.Answer = answer;
                r.Status = "done";
            }
        }
    }

    public static FactoryStatusDto ReadFile(string? repoRoot)
    {
        if (repoRoot is null)
            return Empty(NotRunMessage);
        var path = Path.Combine(repoRoot, RelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path))
            return Empty(NotRunMessage);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var status = Parse(reader.ReadToEnd());
            status.Priorities = FactoryPriorities.Read(repoRoot);
            ApplyControls(status, repoRoot);
            return status;
        }
        catch (IOException ex)
        {
            return Empty("The factory status file could not be read right now (" + ex.Message + "). It will be tried again.");
        }
        catch (UnauthorizedAccessException ex)
        {
            return Empty("The factory status file could not be read right now (" + ex.Message + "). It will be tried again.");
        }
    }

    public static FactoryStatusDto Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Empty("The factory status file is not a JSON object, so it was ignored.");

            var factory = Obj(root, "factory");
            var budget = Obj(root, "budget");
            return new FactoryStatusDto
            {
                HasRun = true,
                GeneratedAt = Date(root, "generated_at"),
                Factory = new FactoryInfoDto
                {
                    Enabled = Bool(factory, "enabled"),
                    Mode = Str(factory, "mode"),
                    Note = Str(factory, "note"),
                    Schedule = Str(factory, "schedule"),
                    LastCycleAt = Date(factory, "last_cycle_at"),
                    NextCycleAt = Date(factory, "next_cycle_at"),
                },
                Budget = new FactoryBudgetDto
                {
                    DayUsd = Num(budget, "day_usd"),
                    DayCapUsd = Num(budget, "day_cap_usd"),
                    MonthUsd = Num(budget, "month_usd"),
                    MonthCapUsd = Num(budget, "month_cap_usd"),
                    CpuUsdPerHour = Num(budget, "cpu_usd_per_hour"),
                    GpuUsdPerHour = Num(budget, "gpu_usd_per_hour"),
                },
                Training = [.. Items(root, "training").Select(t => new FactoryTrainingDto
                {
                    RunId = Str(t, "run_id"), Behaviour = Str(t, "behaviour"), Skill = Str(t, "skill"), Creature = Str(t, "creature"),
                    Owner = Str(t, "owner"), Device = Str(t, "device"), StartedAt = Date(t, "started_at"), ElapsedS = Num(t, "elapsed_s"),
                    HoursBudget = Num(t, "hours_budget"), Iter = Long(t, "iter"), Iters = Long(t, "iters"), LastLine = Str(t, "last_line"),
                })],
                Queue = [.. Items(root, "queue").Select(q => new FactoryQueueDto
                {
                    Id = Str(q, "id") ?? (Str(q, "behaviour") is { } bid ? "behaviour:" + bid : null),
                    Title = Str(q, "title"), Kind = Str(q, "kind"), Behaviour = Str(q, "behaviour"), Skill = Str(q, "skill"),
                    Creature = Str(q, "creature"), Score = Num(q, "score"), OwnerRank = (int?)Long(q, "owner_rank"),
                    Importance = Num(q, "importance"), Attempts = (int?)Long(q, "attempts"), MaxAttempts = (int?)Long(q, "max_attempts"),
                    Status = Str(q, "status"), Reason = Str(q, "reason"),
                })],
                Results = [.. Items(root, "results").Select(r => new FactoryResultDto
                {
                    RunId = Str(r, "run_id"), Behaviour = Str(r, "behaviour"), Skill = Str(r, "skill"), FinishedAt = Date(r, "finished_at"),
                    CornersPassed = (int?)Long(r, "corners_passed"), CornersTotal = (int?)Long(r, "corners_total"),
                    Failing = [.. Strings(r, "failing")], Accepted = Bool(r, "accepted"), Rehearsal = Stages(r),
                    Verdict = Str(r, "verdict"), Summary = Str(r, "summary"),
                })],
                Recent = [.. Items(root, "recent").Select(e => new FactoryEventDto
                {
                    At = Date(e, "at"), Kind = Str(e, "kind"), Behaviour = Str(e, "behaviour"), RunId = Str(e, "run_id"),
                    Ok = Bool(e, "ok"), Summary = Str(e, "summary"),
                })],
                Proposals = [.. Items(root, "proposals").Select(p => new FactoryProposalDto
                {
                    Skill = Str(p, "skill"), Title = Str(p, "title"), Score = Num(p, "score"), Why = Str(p, "why"), Status = Str(p, "status"),
                })],
                Requests = [.. Items(root, "requests").Select(q => new FactoryRequestDto
                {
                    Id = Str(q, "id"), Kind = Str(q, "kind"), Title = Str(q, "title"), Detail = Str(q, "detail"), App = Str(q, "app"),
                    Blocks = [.. Strings(q, "blocks")], CreatedAt = Date(q, "created_at"), Status = Str(q, "status"),
                    Spec = Str(q, "spec"), Answer = Str(q, "answer"), Characters = [.. Strings(q, "characters")], Accept = [.. Strings(q, "accept")], Submitted = [.. Items(q, "submitted").Select(f => new FactoryFileDto
                    {
                        File = Str(f, "file") ?? "", Size = Long(f, "size"), At = Date(f, "at"),
                    })],
                })],
                Models = [.. Items(root, "models").Select(m => new FactoryModelDto
                {
                    Name = Str(m, "name"), Source = Str(m, "source"), Url = SafeUrl(Str(m, "url")), Status = Str(m, "status"),
                })],
            };
        }
        catch (JsonException ex)
        {
            return Empty("The factory status file is not valid JSON (" + ex.Message + "), so it was ignored.");
        }
    }

    private static FactoryStatusDto Empty(string message) => new() { HasRun = false, Message = message };

    private static string? SafeUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.AbsoluteUri : null;

    private static JsonElement Obj(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : default;

    private static IEnumerable<JsonElement> Items(JsonElement parent, string name)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in v.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                    yield return item;
            }
        }
    }

    private static IEnumerable<string> Strings(JsonElement parent, string name)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in v.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String))
                yield return item.GetString()!;
        }
    }

    private static List<FactoryStageDto> Stages(JsonElement parent)
    {
        var list = new List<FactoryStageDto>();
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty("rehearsal", out var v) && v.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in v.EnumerateObject())
                list.Add(new FactoryStageDto { Stage = p.Name, Result = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.ToString() });
        }
        return list;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool? Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    private static double? Num(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : null;

    private static long? Long(JsonElement e, string name) => Num(e, name) is { } d ? (long)Math.Round(d) : null;

    private static DateTimeOffset? Date(JsonElement e, string name) =>
        Str(e, name) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when) ? when : null;
}
